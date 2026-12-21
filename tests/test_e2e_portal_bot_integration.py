import glob
import http.client
import json
import os
import shutil
import socket
import subprocess
import tempfile
import time
import unittest
from types import SimpleNamespace
from unittest.mock import patch

import disnake
from disnake.ext import commands

from cogs.member import Member
from cogs.portal_sync import PortalSync
from util.msg_manage_store import set_msg_manage_store
from util.welcome_store import WelcomeStore, set_welcome_store
from tests.test_portal_welcome import FakeBot, FakeGuild, FakeTextChannel


def _find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def _find_portal_dll(repo_root: str) -> str:
    """
    Locates compiled SuDoBot.Web.dll cross-platform, preferring Release output (used in CI)
    and falling back to Debug output for local iterative runs.
    """
    bin_root = os.path.join(repo_root, "web", "SuDoBot.Web", "bin")
    for config in ("Release", "Debug"):
        pattern = os.path.join(bin_root, config, "*", "SuDoBot.Web.dll")
        candidates = [
            p for p in glob.glob(pattern)
            if os.path.isfile(p) and f"{os.sep}ref{os.sep}" not in p
        ]
        if candidates:
            candidates.sort(key=lambda p: os.path.getmtime(p), reverse=True)
            return os.path.abspath(candidates[0])
    return ""


class CrossProcessPortalAndCogTests(unittest.IsolatedAsyncioTestCase):
    def test_disnake_bot_minimal_startup_and_all_cogs_load(self):
        """
        Verifies Disnake Bot instantiation and loading all Cogs without connecting with real BOT_TOKEN
        and without modifying any production json/ files.
        """
        repo_root = os.path.abspath(os.getcwd())
        cogs_dir = os.path.join(repo_root, "cogs")

        with tempfile.TemporaryDirectory() as tmp_dir:
            tmp_json_dir = os.path.join(tmp_dir, "json")
            os.makedirs(tmp_json_dir, exist_ok=True)

            # Create isolated synthetic JSON fixtures so no Cog touches real json/*.json
            fixtures = {
                "bank.json": {},
                "item.json": {},
                "member_welcome.json": {},
                "msg_manage_setting.json": {},
                "reminder.json": [],
                "role_msg.json": {},
                "setting.json": {},
            }
            for fname, content in fixtures.items():
                with open(os.path.join(tmp_json_dir, fname), "w", encoding="utf-8") as f:
                    json.dump(content, f)

            temp_welcome_path = os.path.join(tmp_json_dir, "member_welcome.json")
            temp_msg_path = os.path.join(tmp_json_dir, "msg_manage_setting.json")
            prev_env = os.environ.get("WELCOME_CONFIG_PATH")
            prev_msg_env = os.environ.get("MSG_MANAGE_CONFIG_PATH")
            os.environ["WELCOME_CONFIG_PATH"] = temp_welcome_path
            os.environ["MSG_MANAGE_CONFIG_PATH"] = temp_msg_path
            set_welcome_store(None)
            set_msg_manage_store(None)
            try:
                os.chdir(tmp_dir)
                intents = disnake.Intents.all()
                bot = commands.Bot(command_prefix="sudo! ", intents=intents, owner_id=123456789012345678)

                loaded_cogs = []
                with patch("atexit.register"):
                    for filename in sorted(os.listdir(cogs_dir)):
                        if filename.endswith(".py"):
                            ext_name = f"cogs.{filename[:-3]}"
                            bot.load_extension(ext_name)
                            loaded_cogs.append(ext_name)

                # Cancel any background loops started during Cog __init__ (e.g. MsgManage)
                msg_cog = bot.get_cog("MsgManage")
                if msg_cog is not None and hasattr(msg_cog, "clean_audit_variable"):
                    msg_cog.clean_audit_variable.cancel()

                self.assertIn("cogs.member", loaded_cogs)
                self.assertIn("cogs.msg_manage", loaded_cogs)
                self.assertIn("cogs.portal_sync", loaded_cogs)
                self.assertIsNotNone(bot.get_cog("Member"))
                self.assertIsNotNone(bot.get_cog("MsgManage"))
                self.assertIsNotNone(bot.get_cog("PortalSync"))

                slash_names = {cmd.name for cmd in bot.slash_commands}
                self.assertTrue(
                    {
                        "avatar",
                        "set_join_ch",
                        "set_remove_ch",
                        "set_msg_edit_ch",
                        "set_msg_delete_ch",
                        "set_non_listening_msg_ch",
                        "remove_non_listening_msg_ch",
                        "list_msg_manage_setting",
                    }.issubset(slash_names)
                )
            finally:
                os.chdir(repo_root)
                set_welcome_store(None)
                set_msg_manage_store(None)
                if prev_env is None:
                    os.environ.pop("WELCOME_CONFIG_PATH", None)
                else:
                    os.environ["WELCOME_CONFIG_PATH"] = prev_env
                if prev_msg_env is None:
                    os.environ.pop("MSG_MANAGE_CONFIG_PATH", None)
                else:
                    os.environ["MSG_MANAGE_CONFIG_PATH"] = prev_msg_env

    async def test_live_csharp_portal_and_python_bot_end_to_end_sync(self):
        """
        Starts the compiled C# SuDoBot.Web.dll cross-platform via `dotnet` on an ephemeral port
        and verifies live HTTP synchronization, versioned apply confirmation, and failure rollback.
        """
        repo_root = os.path.abspath(os.getcwd())
        dll_path = _find_portal_dll(repo_root)
        self.assertTrue(
            dll_path and os.path.exists(dll_path),
            "Compiled SuDoBot.Web.dll not found under web/SuDoBot.Web/bin/(Release|Debug).",
        )
        dotnet_bin = shutil.which("dotnet") or "dotnet"

        with tempfile.TemporaryDirectory() as tmp_dir:
            portal_state_path = os.path.join(tmp_dir, "portal-state.json")
            welcome_json_path = os.path.join(tmp_dir, "member_welcome.json")

            initial_welcome = {
                "1001": {"member_join_channel": "1101", "member_remove_channel": ""},
                "2002": {"member_join_channel": "2201", "member_remove_channel": ""},
            }
            with open(welcome_json_path, "w", encoding="utf-8") as f:
                json.dump(initial_welcome, f)

            port = _find_free_port()
            base_url = f"http://127.0.0.1:{port}"
            test_sync_key = "aaaaaaaaaaaa"

            env = os.environ.copy()
            env["ASPNETCORE_URLS"] = base_url
            env["Portal__SharedSecret"] = test_sync_key
            env["Portal__StateFilePath"] = portal_state_path
            env["Discord__OwnerId"] = "900000000000000001"
            env["Discord__ClientId"] = "000000000000"
            env["Discord__ClientSecret"] = "bbbbbbbbbbbb"
            env["Discord__BotToken"] = ""
            env["Logging__LogLevel__Default"] = "Warning"

            proc = subprocess.Popen(
                [dotnet_bin, dll_path],
                cwd=os.path.join(repo_root, "web", "SuDoBot.Web"),
                env=env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            try:
                # Wait for Kestrel to start listening on 127.0.0.1:port
                deadline = time.time() + 12.0
                ready = False
                while time.time() < deadline:
                    conn = None
                    try:
                        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1.0)
                        conn.request("GET", "/")
                        resp = conn.getresponse()
                        resp.read()
                        if resp.status == 200:
                            ready = True
                            break
                    except Exception:
                        time.sleep(0.2)
                    finally:
                        if conn is not None:
                            conn.close()
                self.assertTrue(ready, "C# SuDoBot.Web server did not become ready in time")

                store = WelcomeStore(welcome_json_path)
                ch_a1 = FakeTextChannel(1101, "alpha-old", can_send=True)
                ch_a2 = FakeTextChannel(1102, "alpha-new", can_send=True)
                guild_a = FakeGuild(1001, "Alpha", [ch_a1, ch_a2])

                ch_b1 = FakeTextChannel(2201, "beta-main", can_send=True)
                guild_b = FakeGuild(2002, "Beta", [ch_b1])

                bot = FakeBot([guild_a, guild_b])
                member_cog = Member(bot, store=store)
                sync_cog = PortalSync(bot, store=store, portal_api_url=base_url, shared_secret=test_sync_key)
                try:
                    # 1. First sync seeds existing member_welcome.json into C# portal state
                    first_acks = await sync_cog.sync_once()
                    self.assertEqual(first_acks, [])
                    self.assertTrue(os.path.exists(portal_state_path))

                    with open(portal_state_path, "r", encoding="utf-8") as pf:
                        pstate = json.load(pf)
                    self.assertTrue(pstate["botIsConnected"])
                    self.assertEqual(pstate["welcomeStates"]["1001"]["appliedConfig"]["channelId"], "1101")

                    # 2. Inject a Pending v2 directive into portal-state.json (simulating validated admin save)
                    pstate["welcomeStates"]["1001"]["nextVersion"] = 3
                    pstate["welcomeStates"]["1001"]["latestAttempt"] = {
                        "version": 2,
                        "enabled": True,
                        "channelId": "1102",
                        "welcomeMessage": "E2E 歡迎 {user} 來到 {server}！",
                        "status": "Pending",
                        "failureReason": None,
                        "updatedAtUtc": "2026-12-05T14:00:00+00:00",
                        "updatedByUserId": "400001",
                    }
                    with open(portal_state_path, "w", encoding="utf-8") as pf:
                        json.dump(pstate, pf)

                    # 3. Python Bot sync pulls Pending v2, applies locally, and sends ACK to C# portal
                    second_acks = await sync_cog.sync_once()
                    self.assertEqual(len(second_acks), 1)
                    self.assertTrue(second_acks[0]["success"])
                    self.assertEqual(second_acks[0]["version"], 2)

                    with open(portal_state_path, "r", encoding="utf-8") as pf:
                        pstate_after = json.load(pf)
                    self.assertEqual(pstate_after["welcomeStates"]["1001"]["latestAttempt"]["status"], "Applied")
                    self.assertEqual(pstate_after["welcomeStates"]["1001"]["appliedConfig"]["version"], 2)
                    self.assertEqual(pstate_after["welcomeStates"]["1001"]["appliedConfig"]["channelId"], "1102")

                    # Verify member join on Guild A uses v2 while Guild B remains unchanged
                    await member_cog.on_member_join(SimpleNamespace(id=555, guild=guild_a))
                    await member_cog.on_member_join(SimpleNamespace(id=666, guild=guild_b))
                    self.assertEqual(ch_a2.sent_messages, ["E2E 歡迎 <@555> 來到 Alpha！"])
                    self.assertEqual(ch_b1.sent_messages, ["Welcome <@666>!"])

                    # 4. Inject a Pending v3 directive for a deleted channel (9999) -> Bot fails & C# logs failure + keeps v2!
                    pstate_after["welcomeStates"]["1001"]["nextVersion"] = 4
                    pstate_after["welcomeStates"]["1001"]["latestAttempt"] = {
                        "version": 3,
                        "enabled": True,
                        "channelId": "9999",
                        "welcomeMessage": "Broken v3",
                        "status": "Pending",
                        "failureReason": None,
                        "updatedAtUtc": "2026-12-05T14:01:00+00:00",
                        "updatedByUserId": "400001",
                    }
                    with open(portal_state_path, "w", encoding="utf-8") as pf:
                        json.dump(pstate_after, pf)

                    third_acks = await sync_cog.sync_once()
                    self.assertEqual(len(third_acks), 1)
                    self.assertFalse(third_acks[0]["success"])

                    with open(portal_state_path, "r", encoding="utf-8") as pf:
                        pstate_failed = json.load(pf)
                    self.assertEqual(pstate_failed["welcomeStates"]["1001"]["latestAttempt"]["status"], "Failed")
                    self.assertEqual(pstate_failed["welcomeStates"]["1001"]["appliedConfig"]["version"], 2)
                    self.assertEqual(len(pstate_failed["recentFailures"]), 1)
                finally:
                    if sync_cog._session and not sync_cog._session.closed:
                        await sync_cog._session.close()
            finally:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()
