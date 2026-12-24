import aiohttp
import asyncio
import http.client
import json
import os
import shutil
import subprocess
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock

from cogs.member import Member
from cogs.msg_manage import MsgManage
from cogs.portal_sync import PortalSync
from scripts.import_welcome_to_supabase import main as run_import_cli
from tests.test_e2e_portal_bot_integration import _find_free_port, _find_portal_dll
from tests.test_portal_welcome import FakeBot, FakeGuild, FakeTextChannel
from tests.test_supabase_persistence_and_restart import _start_mock_supabase_server
from util.msg_manage_store import MsgManageStore
from util.supabase_welcome import SupabaseWelcomeClient
from util.welcome_store import WelcomeStore


class _FetchableTextChannel(FakeTextChannel):
    def __init__(self, channel_id: int, name: str, can_view: bool = True, can_send: bool = True):
        super().__init__(channel_id, name, can_view=can_view, can_send=can_send)
        self.live_messages: dict[int, SimpleNamespace] = {}

    async def fetch_message(self, message_id: int):
        return self.live_messages[message_id]


def _make_interaction(guild: FakeGuild, author_id: int = 777):
    done = False

    async def mark_done(*_args, **_kwargs):
        nonlocal done
        done = True

    send_message = AsyncMock(side_effect=mark_done)
    defer = AsyncMock(side_effect=mark_done)
    followup_send = AsyncMock()
    author = SimpleNamespace(
        id=author_id,
        name="AdminUser",
        display_avatar=SimpleNamespace(url="https://cdn.discordapp.com/embed/avatars/0.png"),
        avatar=None,
        __str__=lambda self: "AdminUser",
    )
    inter = SimpleNamespace(
        guild=guild,
        author=author,
        response=SimpleNamespace(
            is_done=lambda: done,
            defer=defer,
            send_message=send_message,
        ),
        original_response=AsyncMock(return_value=SimpleNamespace(id=501)),
        followup=SimpleNamespace(send=followup_send),
    )
    return inter, send_message, followup_send


class GuildSettingsExpansionTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.supabase_key = "sb_secret_dddddddddddd"
        self.server, self.db_state, self.supabase_url = _start_mock_supabase_server(self.supabase_key)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    async def test_shared_msg_manage_and_leave_commands_events_and_pending_protection(self):
        """
        Verifies:
        1) Discord slash commands `/set_msg_edit_ch`, `/set_msg_delete_ch`, `/set_non_listening_msg_ch`,
           `/remove_non_listening_msg_ch`, `/list_msg_manage_setting`, and `/set_remove_ch 0` share the
           same Supabase persistence source as the Web Portal.
        2) `on_raw_message_edit` and `on_raw_message_delete` log normal channels to configured destination
           channels and skip excluded (`non-listening_channel`) channels.
        3) Unsettled Web `Pending` leave or message-log directives are protected from slash overwrite.
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)

        with tempfile.TemporaryDirectory() as tmp_dir:
            welcome_path = os.path.join(tmp_dir, "member_welcome.json")
            msg_path = os.path.join(tmp_dir, "msg_manage_setting.json")

            w_store = WelcomeStore(welcome_path, supabase_client=sb_client)
            m_store = MsgManageStore(msg_path, supabase_client=sb_client)

            ch_chat = _FetchableTextChannel(1101, "chat", can_send=True)
            ch_ignored = _FetchableTextChannel(1102, "noisy-bot-commands", can_send=False)
            ch_edit_log = _FetchableTextChannel(1103, "edit-logs", can_send=True)
            ch_del_log = _FetchableTextChannel(1104, "delete-logs", can_send=True)
            ch_leave = _FetchableTextChannel(1105, "member-leave", can_send=True)

            guild_a = FakeGuild(1001, "Alpha", [ch_chat, ch_ignored, ch_edit_log, ch_del_log, ch_leave])
            bot = FakeBot([guild_a])
            member_cog = Member(bot, store=w_store)
            msg_cog = MsgManage(bot, store=m_store, start_background_tasks=False)

            # 1. Configure message log destinations & excluded channel via Discord slash commands
            inter1, _, fup1 = _make_interaction(guild_a)
            await msg_cog.set_msg_edit_ch.callback(msg_cog, inter1, channel_id=1103)
            fup1.assert_awaited_once_with("設置成功")

            inter2, _, fup2 = _make_interaction(guild_a)
            await msg_cog.set_msg_delete_ch.callback(msg_cog, inter2, channel_id=1104)
            fup2.assert_awaited_once_with("設置成功")

            inter3, send3, _ = _make_interaction(guild_a)
            await msg_cog.set_non_listening_msg_ch.callback(msg_cog, inter3, channel_id=1102)
            send3.assert_awaited_once_with("設置成功")

            # Verify `/list_msg_manage_setting` reflects exact configured channels (zh-TW default & en-US)
            inter_list, send_list, _ = _make_interaction(guild_a)
            await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list)
            embed = send_list.await_args.kwargs["embed"]
            fields = {f.name: f.value for f in embed.fields}
            self.assertEqual(fields["訊息編輯紀錄頻道"], "<#1103>")
            self.assertEqual(fields["訊息刪除紀錄頻道"], "<#1104>")
            self.assertIn("<#1102>", fields["不記錄訊息頻道"])

            inter_list_en, send_list_en, _ = _make_interaction(guild_a)
            inter_list_en.locale = "en-US"
            await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list_en)
            embed_en = send_list_en.await_args.kwargs["embed"]
            fields_en = {f.name: f.value for f in embed_en.fields}
            self.assertEqual(fields_en["Message edit channel"], "<#1103>")
            self.assertEqual(fields_en["Message delete channel"], "<#1104>")
            self.assertIn("<#1102>", fields_en["Non-listening channel"])

            # Verify Supabase row has exact same authoritative settings!
            db_msg = sb_client.fetch_message_log_row("1001")
            self.assertIsNotNone(db_msg)
            self.assertEqual(db_msg["applied_edit_channel_id"], "1103")
            self.assertEqual(db_msg["applied_delete_channel_id"], "1104")
            self.assertEqual(db_msg["applied_ignored_channel_ids"], ["1102"])

            # 2. Trigger message edit & delete in normal channel 1101 -> logs written!
            msg_author = SimpleNamespace(id=303, __str__=lambda self: "Alice")
            ch_chat.live_messages[9001] = SimpleNamespace(id=9001, author=msg_author, content="Edited text!")
            await msg_cog.msg_edit(
                SimpleNamespace(
                    guild_id=1001,
                    channel_id=1101,
                    message_id=9001,
                    cached_message=SimpleNamespace(author=msg_author, content="Original text"),
                )
            )
            self.assertEqual(len(ch_edit_log.sent_messages), 1)
            self.assertIn("Original text", ch_edit_log.sent_messages[0])
            self.assertIn("Edited text!", ch_edit_log.sent_messages[0])

            await msg_cog.msg_delete(
                SimpleNamespace(
                    guild_id=1001,
                    channel_id=1101,
                    message_id=9002,
                    cached_message=SimpleNamespace(author=msg_author, content="Secret deleted msg", attachments=[]),
                )
            )
            self.assertEqual(len(ch_del_log.sent_messages), 1)
            self.assertIn("Secret deleted msg", ch_del_log.sent_messages[0])

            # 3. Trigger message edit & delete in excluded channel 1102 -> ZERO logs written!
            ch_ignored.live_messages[9003] = SimpleNamespace(id=9003, author=msg_author, content="Ignored edit")
            await msg_cog.msg_edit(
                SimpleNamespace(
                    guild_id=1001,
                    channel_id=1102,
                    message_id=9003,
                    cached_message=SimpleNamespace(author=msg_author, content="Before ignored"),
                )
            )
            await msg_cog.msg_delete(
                SimpleNamespace(
                    guild_id=1001,
                    channel_id=1102,
                    message_id=9004,
                    cached_message=SimpleNamespace(author=msg_author, content="Ignored delete", attachments=[]),
                )
            )
            self.assertEqual(len(ch_edit_log.sent_messages), 1)
            self.assertEqual(len(ch_del_log.sent_messages), 1)

            # 4. Remove excluded channel via `/remove_non_listening_msg_ch` -> channel 1102 now logged!
            inter_rem_ign, send_rem_ign, _ = _make_interaction(guild_a)
            await msg_cog.remove_non_listening_msg_ch.callback(msg_cog, inter_rem_ign, channel_id=1102)
            send_rem_ign.assert_awaited_once_with("移除成功")
            self.assertEqual(sb_client.fetch_message_log_row("1001")["applied_ignored_channel_ids"], [])

            # 5. Leave notification set & disable via `/set_remove_ch` (including `0` to clear!)
            inter_lv1, _, fup_lv1 = _make_interaction(guild_a)
            await member_cog.set_remove_ch.callback(member_cog, inter_lv1, channel_id=1105)
            fup_lv1.assert_awaited_once_with("設置成功")
            await member_cog.on_member_remove(SimpleNamespace(id=808, guild=guild_a))
            self.assertEqual(ch_leave.sent_messages, ["Bye <@808>!"])

            inter_lv0, _, fup_lv0 = _make_interaction(guild_a)
            await member_cog.set_remove_ch.callback(member_cog, inter_lv0, channel_id=0)
            fup_lv0.assert_awaited_once_with("已清除設定")
            await member_cog.on_member_remove(SimpleNamespace(id=809, guild=guild_a))
            self.assertEqual(len(ch_leave.sent_messages), 1)  # Disabled -> no new leave message!

            # 6. Pending Web directive protection: save Pending message-log & Pending leave in Supabase,
            #    confirm slash mutations refuse to clobber Pending!
            sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_message_log_setting",
                body=json.dumps(
                    {
                        "p_guild_id": "1001",
                        "p_edit_channel_id": "1101",
                        "p_delete_channel_id": "1104",
                        "p_ignored_channel_ids": ["1102"],
                        "p_updated_by": "web-admin",
                    }
                ),
                extra_headers={"Content-Type": "application/json"},
            )
            inter_rej_msg, send_rej_msg, _ = _make_interaction(guild_a)
            await msg_cog.set_non_listening_msg_ch.callback(msg_cog, inter_rej_msg, channel_id=1101)
            self.assertIn("未套用", send_rej_msg.await_args.args[0])
            self.assertEqual(sb_client.fetch_message_log_row("1001")["latest_status"], "Pending")

            sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_leave_setting",
                body=json.dumps(
                    {
                        "p_guild_id": "1001",
                        "p_enabled": True,
                        "p_channel_id": "1105",
                        "p_updated_by": "web-admin",
                    }
                ),
                extra_headers={"Content-Type": "application/json"},
            )
            inter_rej_lv, _, fup_rej_lv = _make_interaction(guild_a)
            await member_cog.set_remove_ch.callback(member_cog, inter_rej_lv, channel_id=1101)
            self.assertIn("未套用", fup_rej_lv.await_args.args[0])
            self.assertEqual(sb_client.fetch_guild_row("1001")["leave_latest_status"], "Pending")

    async def test_dual_service_restart_retains_leave_and_message_log_settings_e2e(self):
        """
        End-to-end cross-process verification across TWO lifecycles of BOTH C# `SuDoBot.Web.dll`
        AND Python Bot (`PortalSync` + `Member` + `MsgManage`) backed by Supabase (`sb_secret_...`):
        1) Imports legacy `member_welcome.json` & `msg_manage_setting.json` via CLI.
        2) Saves new Leave channel & Message Log channels/exclusions in Supabase as Pending ->
           Python Bot syncs against live C# Portal, validates & applies locally, and ACKs Applied.
        3) Terminates C# Portal AND wipes Python Bot's local JSON cache files (ephemeral container restart).
        4) Starts fresh C# Portal + fresh Python Bot -> verifies Leave notifications, Message edit/delete logs,
           excluded channels, and Guild B isolation all survive and operate identically!
        """
        repo_root = os.path.abspath(os.getcwd())
        dll_path = _find_portal_dll(repo_root)
        self.assertTrue(dll_path and os.path.exists(dll_path), "Compiled SuDoBot.Web.dll not found.")
        dotnet_bin = shutil.which("dotnet") or "dotnet"
        shared_key = "aaaaaaaaaaaa"
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)

        with tempfile.TemporaryDirectory() as tmp_dir:
            legacy_welcome_file = os.path.join(tmp_dir, "legacy_welcome.json")
            legacy_msg_file = os.path.join(tmp_dir, "legacy_msg.json")
            with open(legacy_welcome_file, "w", encoding="utf-8") as f:
                json.dump({"1001": {"member_join_channel": "1101", "member_remove_channel": ""}, "2002": {"member_join_channel": "2201", "member_remove_channel": "2201"}}, f)
            with open(legacy_msg_file, "w", encoding="utf-8") as f:
                json.dump({"2002": {"msg_edit_channel_id": "2201", "msg_delete_channel_id": "", "non-listening_channel": []}}, f)

            prev_url = os.environ.get("SUPABASE_URL")
            prev_key = os.environ.get("SUPABASE_SERVICE_ROLE_KEY")
            os.environ["SUPABASE_URL"] = self.supabase_url
            os.environ["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            try:
                rc = run_import_cli(["--file", legacy_welcome_file, "--msg-file", legacy_msg_file])
                self.assertEqual(rc, 0)
            finally:
                if prev_url is None:
                    os.environ.pop("SUPABASE_URL", None)
                else:
                    os.environ["SUPABASE_URL"] = prev_url
                if prev_key is None:
                    os.environ.pop("SUPABASE_SERVICE_ROLE_KEY", None)
                else:
                    os.environ["SUPABASE_SERVICE_ROLE_KEY"] = prev_key

            # Queue Web Pending leave & Pending message-log changes on Guild A (1001)
            sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_leave_setting",
                body=json.dumps({"p_guild_id": "1001", "p_enabled": True, "p_channel_id": "1104", "p_updated_by": "adminA"}),
                extra_headers={"Content-Type": "application/json"},
            )
            sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_message_log_setting",
                body=json.dumps(
                    {
                        "p_guild_id": "1001",
                        "p_edit_channel_id": "1103",
                        "p_delete_channel_id": "1104",
                        "p_ignored_channel_ids": ["1102"],
                        "p_updated_by": "adminA",
                    }
                ),
                extra_headers={"Content-Type": "application/json"},
            )

            def start_portal(port_num: int, state_file: str) -> subprocess.Popen:
                env = os.environ.copy()
                env.pop("ASPNETCORE_URLS", None)
                env["PORT"] = str(port_num)
                env["SUPABASE_URL"] = self.supabase_url
                env["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
                env["PORTAL_SHARED_SECRET"] = shared_key
                env["PORTAL_STATE_FILE"] = state_file
                env["Discord__OwnerId"] = "900000000000000001"
                env["Discord__ClientId"] = "000000000000"
                env["Discord__ClientSecret"] = "bbbbbbbbbbbb"
                env["Discord__BotToken"] = ""
                env["Logging__LogLevel__Default"] = "Warning"
                p = subprocess.Popen(
                    [dotnet_bin, dll_path],
                    cwd=os.path.join(repo_root, "web", "SuDoBot.Web"),
                    env=env,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )
                deadline = time.time() + 12.0
                while time.time() < deadline:
                    conn = None
                    try:
                        conn = http.client.HTTPConnection("127.0.0.1", port_num, timeout=1.0)
                        conn.request("GET", "/")
                        r = conn.getresponse()
                        r.read()
                        if r.status == 200:
                            return p
                    except Exception:
                        time.sleep(0.2)
                    finally:
                        if conn is not None:
                            conn.close()
                p.kill()
                self.fail("C# Portal process did not start in time")

            # --- Lifecycle 1: Apply Pending leave & message-log directives via live C# Portal + Python Bot ---
            port1 = _find_free_port()
            proc1 = start_portal(port1, os.path.join(tmp_dir, "p1.json"))
            try:
                bot1_welcome_json = os.path.join(tmp_dir, "bot1_welcome.json")
                bot1_msg_json = os.path.join(tmp_dir, "bot1_msg.json")
                w_store1 = WelcomeStore(bot1_welcome_json, supabase_client=sb_client)
                m_store1 = MsgManageStore(bot1_msg_json, supabase_client=sb_client)

                guild_a1 = FakeGuild(
                    1001,
                    "Alpha",
                    [
                        _FetchableTextChannel(1101, "general"),
                        _FetchableTextChannel(1102, "ignored-room", can_send=False),
                        _FetchableTextChannel(1103, "edit-log"),
                        _FetchableTextChannel(1104, "del-and-leave-log"),
                    ],
                )
                guild_b1 = FakeGuild(2002, "Beta", [_FetchableTextChannel(2201, "beta-main")])
                bot1 = FakeBot([guild_a1, guild_b1])
                sync1 = PortalSync(
                    bot1,
                    store=w_store1,
                    msg_store=m_store1,
                    portal_api_url=f"http://127.0.0.1:{port1}",
                    shared_secret=shared_key,
                )
                try:
                    w_store1.hydrate_from_supabase()
                    m_store1.hydrate_from_supabase()
                    acks = await sync1.sync_once()
                    ack_kinds = {(a["kind"], a["success"]) for a in acks}
                    self.assertIn(("leave", True), ack_kinds)
                    self.assertIn(("message_logs", True), ack_kinds)
                finally:
                    if sync1._session and not sync1._session.closed:
                        await sync1._session.close()
            finally:
                proc1.terminate()
                proc1.wait(timeout=5)

            # Confirm Supabase marked both as Applied
            self.assertEqual(sb_client.fetch_guild_row("1001")["leave_latest_status"], "Applied")
            self.assertEqual(sb_client.fetch_guild_row("1001")["member_remove_channel"], "1104")
            self.assertEqual(sb_client.fetch_message_log_row("1001")["latest_status"], "Applied")
            self.assertEqual(sb_client.fetch_message_log_row("1001")["applied_edit_channel_id"], "1103")

            # --- Lifecycle 2: Brand-new C# Portal + brand-new Python Bot with EMPTY local JSON files ---
            port2 = _find_free_port()
            proc2 = start_portal(port2, os.path.join(tmp_dir, "p2.json"))
            try:
                bot2_welcome_json = os.path.join(tmp_dir, "bot2_clean_welcome.json")
                bot2_msg_json = os.path.join(tmp_dir, "bot2_clean_msg.json")
                w_store2 = WelcomeStore(bot2_welcome_json, supabase_client=sb_client)
                m_store2 = MsgManageStore(bot2_msg_json, supabase_client=sb_client)

                ch_gen2 = _FetchableTextChannel(1101, "general")
                ch_ign2 = _FetchableTextChannel(1102, "ignored-room", can_send=False)
                ch_edit2 = _FetchableTextChannel(1103, "edit-log")
                ch_del_leave2 = _FetchableTextChannel(1104, "del-and-leave-log")
                guild_a2 = FakeGuild(1001, "Alpha", [ch_gen2, ch_ign2, ch_edit2, ch_del_leave2])

                ch_beta2 = _FetchableTextChannel(2201, "beta-main")
                guild_b2 = FakeGuild(2002, "Beta", [ch_beta2])

                bot2 = FakeBot([guild_a2, guild_b2])
                member2 = Member(bot2, store=w_store2)
                msg2 = MsgManage(bot2, store=m_store2, start_background_tasks=False)
                sync2 = PortalSync(
                    bot2,
                    store=w_store2,
                    msg_store=m_store2,
                    portal_api_url=f"http://127.0.0.1:{port2}",
                    shared_secret=shared_key,
                )
                try:
                    w_store2.hydrate_from_supabase()
                    m_store2.hydrate_from_supabase()
                    acks2 = await sync2.sync_once()
                    self.assertEqual(acks2, [])

                    # Verify Leave event works after restart on BOTH Guild A (1104) and Guild B (2201)
                    await member2.on_member_remove(SimpleNamespace(id=501, guild=guild_a2))
                    await member2.on_member_remove(SimpleNamespace(id=502, guild=guild_b2))
                    self.assertIn("Bye <@501>!", ch_del_leave2.sent_messages)
                    self.assertIn("Bye <@502>!", ch_beta2.sent_messages)

                    # Verify Message Edit & Delete logs work after restart AND still ignore excluded channel 1102!
                    user_x = SimpleNamespace(id=601, __str__=lambda self: "Bob")
                    ch_gen2.live_messages[701] = SimpleNamespace(id=701, author=user_x, content="After restart edit")
                    await msg2.msg_edit(
                        SimpleNamespace(
                            guild_id=1001,
                            channel_id=1101,
                            message_id=701,
                            cached_message=SimpleNamespace(author=user_x, content="Before restart edit"),
                        )
                    )
                    self.assertEqual(len(ch_edit2.sent_messages), 1)

                    ch_ign2.live_messages[702] = SimpleNamespace(id=702, author=user_x, content="Ignored after restart")
                    await msg2.msg_edit(
                        SimpleNamespace(
                            guild_id=1001,
                            channel_id=1102,
                            message_id=702,
                            cached_message=SimpleNamespace(author=user_x, content="Before"),
                        )
                    )
                    self.assertEqual(len(ch_edit2.sent_messages), 1)  # Still 1 (channel 1102 excluded!)
                finally:
                    if sync2._session and not sync2._session.closed:
                        await sync2._session.close()
            finally:
                proc2.terminate()
                proc2.wait(timeout=5)

    async def test_leave_and_message_log_ack_ordering_and_next_round_convergence(self):
        """
        Regression test verifying Leave Notification & Message Logs apply-confirmation invariants
        against the live compiled C# `SuDoBot.Web.dll` + Supabase persistence + Python Bot event handlers:
        1) Before DB accepts confirmation (`/internal/bot/ack` in flight), `on_member_remove`,
           `on_raw_message_edit`, and `on_raw_message_delete` continue using the previously active channels.
        2) When confirmation fails (HTTP 503 before DB accepts), Bot keeps the previously active channels
           and converges cleanly on the next sync round.
        3) When confirmation commits in DB and the HTTP response is lost (`ClientConnectionError`),
           Bot converges to the DB's newly applied version on the next sync round.
        4) When a pending version is superseded before Bot's ACK reaches DB (`updated: false`), Bot
           never applies the superseded version — whether the superseding version subsequently fails
           validation (preserving prior active config) or succeeds (converging directly to the newest version),
           and even a stale/divergent local cache converges back to DB's actual active config (including empty).
        """
        repo_root = os.path.abspath(os.getcwd())
        dll_path = _find_portal_dll(repo_root)
        self.assertTrue(dll_path and os.path.exists(dll_path), "Compiled SuDoBot.Web.dll not found.")
        dotnet_bin = shutil.which("dotnet") or "dotnet"
        shared_key = "aaaaaaaaaaaa"
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)

        with tempfile.TemporaryDirectory() as tmp_dir:
            port = _find_free_port()
            env = os.environ.copy()
            env.pop("ASPNETCORE_URLS", None)
            env["PORT"] = str(port)
            env["SUPABASE_URL"] = self.supabase_url
            env["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            env["PORTAL_SHARED_SECRET"] = shared_key
            env["PORTAL_STATE_FILE"] = os.path.join(tmp_dir, "portal_ack_conv.json")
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
                deadline = time.time() + 12.0
                ready = False
                while time.time() < deadline:
                    conn = None
                    try:
                        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1.0)
                        conn.request("GET", "/")
                        r = conn.getresponse()
                        r.read()
                        if r.status == 200:
                            ready = True
                            break
                    except Exception:
                        time.sleep(0.2)
                    finally:
                        if conn is not None:
                            conn.close()
                self.assertTrue(ready, "C# Portal did not start in time")

                w_store = WelcomeStore(os.path.join(tmp_dir, "welcome.json"), supabase_client=sb_client)
                m_store = MsgManageStore(os.path.join(tmp_dir, "msg.json"), supabase_client=sb_client)

                ch_chat = _FetchableTextChannel(1101, "general", can_send=True)
                ch_locked = _FetchableTextChannel(1102, "locked-room", can_send=False)
                ch_v1_edit_leave = _FetchableTextChannel(1103, "dest-v1-a", can_send=True)
                ch_v1_del = _FetchableTextChannel(1104, "dest-v1-b", can_send=True)
                ch_v2_dest = _FetchableTextChannel(1105, "dest-v2-a", can_send=True)
                ch_v3_dest = _FetchableTextChannel(1106, "dest-v3-a", can_send=True)
                all_dests = [ch_v1_edit_leave, ch_v1_del, ch_v2_dest, ch_v3_dest]

                guild_a = FakeGuild(
                    1001,
                    "Alpha",
                    [ch_chat, ch_locked, ch_v1_edit_leave, ch_v1_del, ch_v2_dest, ch_v3_dest],
                )
                guild_empty = FakeGuild(3003, "GammaEmpty", [_FetchableTextChannel(3301, "gamma", can_send=True)])
                bot = FakeBot([guild_a, guild_empty])
                member_cog = Member(bot, store=w_store)
                msg_cog = MsgManage(bot, store=m_store, start_background_tasks=False)
                sync_cog = PortalSync(
                    bot,
                    store=w_store,
                    msg_store=m_store,
                    portal_api_url=f"http://127.0.0.1:{port}",
                    shared_secret=shared_key,
                )

                msg_seq = 10000
                user_x = SimpleNamespace(id=701, __str__=lambda self: "Tester")

                def save_pending_leave(enabled: bool, ch_id: str):
                    st, _ = sb_client._request(
                        "POST",
                        "/rest/v1/rpc/save_pending_leave_setting",
                        body=json.dumps(
                            {
                                "p_guild_id": "1001",
                                "p_enabled": enabled,
                                "p_channel_id": ch_id,
                                "p_updated_by": "adminA",
                            }
                        ),
                        extra_headers={"Content-Type": "application/json"},
                    )
                    self.assertEqual(st, 200)

                def save_pending_msglog(edit_ch: str, del_ch: str, ignored: list[str]):
                    st, _ = sb_client._request(
                        "POST",
                        "/rest/v1/rpc/save_pending_message_log_setting",
                        body=json.dumps(
                            {
                                "p_guild_id": "1001",
                                "p_edit_channel_id": edit_ch,
                                "p_delete_channel_id": del_ch,
                                "p_ignored_channel_ids": ignored,
                                "p_updated_by": "adminA",
                            }
                        ),
                        extra_headers={"Content-Type": "application/json"},
                    )
                    self.assertEqual(st, 200)

                def portal_displayed_destinations() -> tuple[str, str, str]:
                    """
                    Queries BOTH the live C# `SuDoBot.Web.dll` Portal HTTP API (`/internal/bot/sync`
                    authoritative projection from `PortalStateStore`) AND Supabase to verify the exact
                    active destination channels displayed by the Web Portal.
                    """
                    w_row = sb_client.fetch_guild_row("1001") or {}
                    m_row = sb_client.fetch_message_log_row("1001") or {}
                    db_leave = (
                        str(w_row.get("leave_applied_channel_id") or "").strip()
                        if w_row.get("leave_applied_version") is not None and w_row.get("leave_applied_enabled")
                        else ""
                    )
                    db_edit = (
                        str(m_row.get("applied_edit_channel_id") or "").strip()
                        if m_row.get("applied_version") is not None
                        else ""
                    )
                    db_del = (
                        str(m_row.get("applied_delete_channel_id") or "").strip()
                        if m_row.get("applied_version") is not None
                        else ""
                    )

                    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5.0)
                    try:
                        probe_body = json.dumps(
                            {
                                "isConnected": True,
                                "botTag": "SuDo_bot#0001",
                                "guilds": [
                                    {
                                        "id": "1001",
                                        "name": "Alpha",
                                        "memberCount": 15,
                                        "channels": [
                                            {"id": str(c.id), "name": c.name, "canSendWelcomeMessage": True}
                                            for c in all_dests
                                        ],
                                        "activeWelcome": None,
                                        "activeMessageLog": None,
                                    }
                                ],
                            }
                        )
                        conn.request(
                            "POST",
                            "/internal/bot/sync",
                            body=probe_body.encode("utf-8"),
                            headers={
                                "X-Bot-Shared-Secret": shared_key,
                                "Content-Type": "application/json",
                            },
                        )
                        resp = conn.getresponse()
                        raw = resp.read().decode("utf-8")
                        self.assertEqual(resp.status, 200)
                        portal_sync_view = json.loads(raw)
                    finally:
                        conn.close()

                    p_leave_items = [
                        x for x in (portal_sync_view.get("authoritativeLeave") or []) if x.get("guildId") == "1001"
                    ]
                    p_msg_items = [
                        x
                        for x in (portal_sync_view.get("authoritativeMessageLogs") or [])
                        if x.get("guildId") == "1001"
                    ]
                    self.assertEqual(len(p_leave_items), 1)
                    self.assertEqual(len(p_msg_items), 1)
                    portal_leave = (
                        str(p_leave_items[0].get("channelId") or "").strip()
                        if p_leave_items[0].get("hasAppliedConfig") and p_leave_items[0].get("enabled")
                        else ""
                    )
                    portal_edit = (
                        str(p_msg_items[0].get("editChannelId") or "").strip()
                        if p_msg_items[0].get("hasAppliedConfig")
                        else ""
                    )
                    portal_del = (
                        str(p_msg_items[0].get("deleteChannelId") or "").strip()
                        if p_msg_items[0].get("hasAppliedConfig")
                        else ""
                    )
                    self.assertEqual((portal_leave, portal_edit, portal_del), (db_leave, db_edit, db_del))
                    return portal_leave, portal_edit, portal_del

                async def fire_events_and_check_destinations(
                    expected_leave_ch: str,
                    expected_edit_ch: str,
                    expected_del_ch: str,
                ):
                    nonlocal msg_seq
                    portal_leave, portal_edit, portal_del = portal_displayed_destinations()
                    self.assertEqual(
                        (portal_leave, portal_edit, portal_del),
                        (expected_leave_ch, expected_edit_ch, expected_del_ch),
                        "Portal active destination channels must match expected authoritative state",
                    )

                    before_counts = {str(c.id): len(c.sent_messages) for c in all_dests}

                    # Fire leave event
                    await member_cog.on_member_remove(SimpleNamespace(id=900 + (msg_seq % 90), guild=guild_a))
                    for c in all_dests:
                        cid = str(c.id)
                        delta = len(c.sent_messages) - before_counts[cid]
                        if cid == expected_leave_ch:
                            self.assertEqual(delta, 1, f"Leave event must go to {expected_leave_ch}")
                        else:
                            self.assertEqual(delta, 0, f"Leave event must NOT go to {cid}")

                    # Fire edit event
                    before_counts = {str(c.id): len(c.sent_messages) for c in all_dests}
                    msg_seq += 1
                    edit_mid = msg_seq
                    ch_chat.live_messages[edit_mid] = SimpleNamespace(
                        id=edit_mid, author=user_x, content=f"after-{edit_mid}"
                    )
                    await msg_cog.msg_edit(
                        SimpleNamespace(
                            guild_id=1001,
                            channel_id=1101,
                            message_id=edit_mid,
                            cached_message=SimpleNamespace(author=user_x, content=f"before-{edit_mid}"),
                        )
                    )
                    for c in all_dests:
                        cid = str(c.id)
                        delta = len(c.sent_messages) - before_counts[cid]
                        if cid == expected_edit_ch:
                            self.assertEqual(delta, 1, f"Edit log must go to {expected_edit_ch}")
                        else:
                            self.assertEqual(delta, 0, f"Edit log must NOT go to {cid}")

                    # Fire delete event
                    before_counts = {str(c.id): len(c.sent_messages) for c in all_dests}
                    msg_seq += 1
                    del_mid = msg_seq
                    await msg_cog.msg_delete(
                        SimpleNamespace(
                            guild_id=1001,
                            channel_id=1101,
                            message_id=del_mid,
                            cached_message=SimpleNamespace(
                                author=user_x, content=f"deleted-{del_mid}", attachments=[]
                            ),
                        )
                    )
                    for c in all_dests:
                        cid = str(c.id)
                        delta = len(c.sent_messages) - before_counts[cid]
                        if cid == expected_del_ch:
                            self.assertEqual(delta, 1, f"Delete log must go to {expected_del_ch}")
                        else:
                            self.assertEqual(delta, 0, f"Delete log must NOT go to {cid}")

                try:
                    # 0. Establish initial Applied v1: Leave -> 1103, Edit -> 1103, Delete -> 1104
                    save_pending_leave(True, "1103")
                    save_pending_msglog("1103", "1104", ["1102"])
                    acks_v1 = await sync_cog.sync_once()
                    self.assertTrue(all(a["success"] and a["accepted"] for a in acks_v1))
                    await fire_events_and_check_destinations("1103", "1103", "1104")

                    session = await sync_cog._get_session()
                    real_post = session.post

                    # 1 & 2. Before DB accepts ACK + Confirmation failure (HTTP 503):
                    #        Queue Pending v2 (Leave -> 1105, Edit -> 1105, Delete -> 1106).
                    #        Intercept `/internal/bot/ack` BEFORE forwarding to DB: fire Bot events right inside
                    #        that pre-DB-confirmation window, then fail ACK with HTTP 503!
                    save_pending_leave(True, "1105")
                    save_pending_msglog("1105", "1106", [])

                    pre_ack_checked_kinds: list[str] = []

                    class _Fake503Resp:
                        status = 503

                        async def __aenter__(self):
                            return self

                        async def __aexit__(self, exc_type, exc, tb):
                            return False

                        async def json(self):
                            return {"error": "Simulated DB unavailable during ACK"}

                    def intercept_pre_ack_and_fail_503(url, *args, **kwargs):
                        if str(url).endswith("/internal/bot/ack"):
                            payload = kwargs.get("json") or {}
                            pre_ack_checked_kinds.append(str(payload.get("kind")))

                            class _PreAckCheck503(_Fake503Resp):
                                async def __aenter__(self_inner):
                                    # Right BEFORE DB receives/accepts ACK, Bot MUST still use v1 (1103 / 1103, 1104)!
                                    await fire_events_and_check_destinations("1103", "1103", "1104")
                                    return self_inner

                            return _PreAckCheck503()
                        return real_post(url, *args, **kwargs)

                    session.post = intercept_pre_ack_and_fail_503
                    try:
                        acks_v2_fail = await sync_cog.sync_once()
                    finally:
                        session.post = real_post

                    self.assertEqual(set(pre_ack_checked_kinds), {"leave", "message_logs"})
                    self.assertTrue(all(a["success"] and not a["accepted"] for a in acks_v2_fail))
                    # After ACK 503 failure, DB still has Applied v1 (v2 still Pending), and Bot STILL uses v1!
                    await fire_events_and_check_destinations("1103", "1103", "1104")

                    # Next sync round after DB recovers -> v2 is retried, DB accepts v2, both Portal and Bot move to v2!
                    acks_v2_ok = await sync_cog.sync_once()
                    self.assertTrue(all(a["success"] and a["accepted"] for a in acks_v2_ok))
                    await fire_events_and_check_destinations("1105", "1105", "1106")

                    # 3. Lost ACK HTTP response (`回應遺失`):
                    #    Queue Pending v3 (Leave -> 1106, Edit -> 1106, Delete -> 1105).
                    #    Forward `/internal/bot/ack` to C# Portal so DB actually commits v3 as Applied,
                    #    then drop the HTTP response with `aiohttp.ClientConnectionError`!
                    save_pending_leave(True, "1106")
                    save_pending_msglog("1106", "1105", ["1102"])

                    def intercept_commit_then_drop_response(url, *args, **kwargs):
                        if str(url).endswith("/internal/bot/ack"):

                            class _CommitThenDrop:
                                async def __aenter__(self_inner):
                                    async with real_post(url, *args, **kwargs) as real_r:
                                        body = await real_r.json()
                                        self.assertTrue(body.get("updated") is True)
                                    raise aiohttp.ClientConnectionError("Simulated lost ACK HTTP response")

                                async def __aexit__(self_inner, exc_type, exc, tb):
                                    return False

                            return _CommitThenDrop()
                        return real_post(url, *args, **kwargs)

                    session.post = intercept_commit_then_drop_response
                    try:
                        acks_v3_lost = await sync_cog.sync_once()
                    finally:
                        session.post = real_post

                    self.assertTrue(all(not a["accepted"] for a in acks_v3_lost))
                    # DB already committed v3 (1106 / 1106, 1105), while Bot did not get the ACK response yet (still v2: 1105)
                    self.assertEqual(portal_displayed_destinations(), ("1106", "1106", "1105"))
                    self.assertEqual(w_store.get_guild_config(1001).remove_channel_id, "1105")
                    self.assertEqual(m_store.get_guild_config(1001).edit_channel_id, "1105")

                    # Next sync round (`下一輪同步`) -> Bot converges to DB's authoritative Applied v3!
                    acks_v3_converge = await sync_cog.sync_once()
                    self.assertEqual(acks_v3_converge, [])
                    await fire_events_and_check_destinations("1106", "1106", "1105")

                    # 4A. Version Superseded (`版本已被取代`) where superseding v5 FAILS validation:
                    #     Queue Pending v4 (1103 / 1103, 1104). After Bot reads v4 from `/internal/bot/sync`
                    #     and BEFORE `ack(v4)` reaches Portal/DB, supersede in DB with Pending v5 pointing to
                    #     unsendable channel `1102` (fails Bot permission check)!
                    save_pending_leave(True, "1103")
                    save_pending_msglog("1103", "1104", [])

                    superseded_leave = False
                    superseded_msg = False

                    def intercept_supersede_with_failing_v5(url, *args, **kwargs):
                        nonlocal superseded_leave, superseded_msg
                        if str(url).endswith("/internal/bot/ack"):
                            payload = kwargs.get("json") or {}
                            if payload.get("kind") == "leave" and not superseded_leave:
                                superseded_leave = True
                                save_pending_leave(True, "1102")  # v5: unsendable channel -> will fail Bot check
                            elif payload.get("kind") == "message_logs" and not superseded_msg:
                                superseded_msg = True
                                save_pending_msglog("1102", "1102", [])  # v5: unsendable channels -> will fail
                        return real_post(url, *args, **kwargs)

                    session.post = intercept_supersede_with_failing_v5
                    try:
                        acks_v4_superseded = await sync_cog.sync_once()
                    finally:
                        session.post = real_post

                    # DB rejected `ack(v4)` (`updated: false`), so Bot NEVER applied v4 (1103/1104)!
                    self.assertTrue(all(a["success"] and not a["accepted"] for a in acks_v4_superseded))
                    await fire_events_and_check_destinations("1106", "1106", "1105")

                    # Next sync round: Bot validates v5 -> False -> sends `ack(v5, success=False)` ->
                    # DB marks v5 Failed and preserves Applied v3 (1106 / 1106, 1105). Both Portal & Bot match on v3!
                    acks_v5_failed = await sync_cog.sync_once()
                    self.assertTrue(all(not a["success"] and a["accepted"] for a in acks_v5_failed))
                    self.assertEqual(sb_client.fetch_guild_row("1001")["leave_latest_status"], "Failed")
                    self.assertEqual(sb_client.fetch_message_log_row("1001")["latest_status"], "Failed")
                    await fire_events_and_check_destinations("1106", "1106", "1105")

                    # Even if Bot's local cache were somehow poisoned with a stale higher version (e.g. v99 -> 1103)
                    # or on unconfigured Guild 3003, the next sync round converges Bot back to DB truth!
                    w_store.apply_portal_leave_directive("1001", 99, True, "1103")
                    m_store.apply_portal_directive("1001", 99, "1103", "1104", [])
                    w_store.apply_portal_leave_directive("3003", 99, True, "3301")
                    m_store.apply_portal_directive("3003", 99, "3301", "3301", [])

                    await sync_cog.sync_once()
                    await fire_events_and_check_destinations("1106", "1106", "1105")
                    self.assertEqual(w_store.get_guild_config(3003).remove_channel_id, "")
                    self.assertIsNone(w_store.get_guild_config(3003).leave_applied_version)
                    self.assertEqual(m_store.get_guild_config(3003).edit_channel_id, "")
                    self.assertIsNone(m_store.get_guild_config(3003).applied_version)

                    # 4B. Version Superseded (`版本已被取代`) where superseding v7 SUCCEEDS:
                    #     Queue Pending v6 (1103 / 1103, 1104). Before `ack(v6)` reaches DB, supersede with
                    #     valid Pending v7 (Leave -> 1104, Edit -> 1104, Delete -> 1103).
                    save_pending_leave(True, "1103")
                    save_pending_msglog("1103", "1104", [])

                    superseded_v6_leave = False
                    superseded_v6_msg = False

                    def intercept_supersede_with_valid_v7(url, *args, **kwargs):
                        nonlocal superseded_v6_leave, superseded_v6_msg
                        if str(url).endswith("/internal/bot/ack"):
                            payload = kwargs.get("json") or {}
                            if payload.get("kind") == "leave" and not superseded_v6_leave:
                                superseded_v6_leave = True
                                save_pending_leave(True, "1104")
                            elif payload.get("kind") == "message_logs" and not superseded_v6_msg:
                                superseded_v6_msg = True
                                save_pending_msglog("1104", "1103", [])
                        return real_post(url, *args, **kwargs)

                    session.post = intercept_supersede_with_valid_v7
                    try:
                        acks_v6 = await sync_cog.sync_once()
                    finally:
                        session.post = real_post

                    self.assertTrue(all(a["success"] and not a["accepted"] for a in acks_v6))
                    # During Round 1 (before v7 is confirmed), both Portal AppliedConfig and Bot remain at v3!
                    await fire_events_and_check_destinations("1106", "1106", "1105")

                    # Next sync round: Bot receives & confirms v7 -> both Portal and Bot converge to v7 (1104 / 1104, 1103)!
                    acks_v7 = await sync_cog.sync_once()
                    self.assertTrue(all(a["success"] and a["accepted"] for a in acks_v7))
                    await fire_events_and_check_destinations("1104", "1104", "1103")
                finally:
                    if sync_cog._session and not sync_cog._session.closed:
                        await sync_cog._session.close()
            finally:
                proc.terminate()
                proc.wait(timeout=5)

    async def test_delayed_set_remove_ch_pending_rejection_does_not_overwrite_confirmed_new_leave_version(self):
        """
        Regression test for delayed `/set_remove_ch` Pending-rejection response:
        1) Hold (`扣住`) the rejected `/set_remove_ch` response returned while a Web Leave version was `Pending`.
        2) Let the Web new version complete `/internal/bot/ack` against live C# `SuDoBot.Web.dll` and take
           effect on the Bot (verified via `on_member_remove`).
        3) Release (`放行`) the old rejected `/set_remove_ch` response.
        4) Confirm in-memory cache, on-disk JSON (`member_welcome.json`), and actual `on_member_remove`
           leave-notification destination channel ALL preserve the newly confirmed version (tested on both
           an already-versioned guild `v1 -> v2` AND a first-time unversioned guild `None -> v1`).
        """
        repo_root = os.path.abspath(os.getcwd())
        dll_path = _find_portal_dll(repo_root)
        self.assertTrue(dll_path and os.path.exists(dll_path), "Compiled SuDoBot.Web.dll not found.")
        dotnet_bin = shutil.which("dotnet") or "dotnet"
        shared_key = "aaaaaaaaaaaa"
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)

        with tempfile.TemporaryDirectory() as tmp_dir:
            port = _find_free_port()
            env = os.environ.copy()
            env.pop("ASPNETCORE_URLS", None)
            env["PORT"] = str(port)
            env["SUPABASE_URL"] = self.supabase_url
            env["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            env["PORTAL_SHARED_SECRET"] = shared_key
            env["PORTAL_STATE_FILE"] = os.path.join(tmp_dir, "portal_pending_rej_race.json")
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
                deadline = time.time() + 12.0
                ready = False
                while time.time() < deadline:
                    conn = None
                    try:
                        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1.0)
                        conn.request("GET", "/")
                        r = conn.getresponse()
                        r.read()
                        if r.status == 200:
                            ready = True
                            break
                    except Exception:
                        time.sleep(0.2)
                    finally:
                        if conn is not None:
                            conn.close()
                self.assertTrue(ready, "C# Portal did not start in time")

                welcome_json_path = os.path.join(tmp_dir, "member_welcome.json")
                msg_json_path = os.path.join(tmp_dir, "msg_manage_setting.json")
                w_store = WelcomeStore(welcome_json_path, supabase_client=sb_client)
                m_store = MsgManageStore(msg_json_path, supabase_client=sb_client)

                ch_old = _FetchableTextChannel(1101, "leave-v1-old", can_send=True)
                ch_web_new = _FetchableTextChannel(1105, "leave-v2-web", can_send=True)
                ch_slash_rejected = _FetchableTextChannel(1109, "leave-slash-attempt", can_send=True)
                guild_a = FakeGuild(1001, "Alpha", [ch_old, ch_web_new, ch_slash_rejected])

                ch_first_slash = _FetchableTextChannel(3301, "gamma-slash", can_send=True)
                ch_first_web = _FetchableTextChannel(3302, "gamma-web-v1", can_send=True)
                guild_c = FakeGuild(3003, "GammaFirstTime", [ch_first_slash, ch_first_web])

                bot = FakeBot([guild_a, guild_c])
                member_cog = Member(bot, store=w_store)
                sync_cog = PortalSync(
                    bot,
                    store=w_store,
                    msg_store=m_store,
                    portal_api_url=f"http://127.0.0.1:{port}",
                    shared_secret=shared_key,
                )

                try:
                    # 1. Establish initial active Leave v1 = 1101 on Guild A (1001), while Guild C (3003) has NO prior version
                    st0, _ = sb_client._request(
                        "POST",
                        "/rest/v1/rpc/save_pending_leave_setting",
                        body=json.dumps(
                            {
                                "p_guild_id": "1001",
                                "p_enabled": True,
                                "p_channel_id": "1101",
                                "p_updated_by": "adminA",
                            }
                        ),
                        extra_headers={"Content-Type": "application/json"},
                    )
                    self.assertEqual(st0, 200)
                    acks_init = await sync_cog.sync_once()
                    self.assertTrue(all(a["success"] and a["accepted"] for a in acks_init))
                    self.assertEqual(w_store.get_guild_config(1001).remove_channel_id, "1101")
                    self.assertEqual(w_store.get_guild_config(1001).leave_applied_version, 1)

                    # 2. Save Web Pending v2 = 1105 on Guild A (1001) AND first-time Web Pending v1 = 3302 on Guild C (3003)
                    for gid, new_ch in (("1001", "1105"), ("3003", "3302")):
                        st_p, _ = sb_client._request(
                            "POST",
                            "/rest/v1/rpc/save_pending_leave_setting",
                            body=json.dumps(
                                {
                                    "p_guild_id": gid,
                                    "p_enabled": True,
                                    "p_channel_id": new_ch,
                                    "p_updated_by": "adminA",
                                }
                            ),
                            extra_headers={"Content-Type": "application/json"},
                        )
                        self.assertEqual(st_p, 200)

                    # 3. Intercept `set_remove_channel_atomic` so the DB RPC executes NOW (receiving the Pending
                    #    rejection snapshot with old `1101`/v1 for 1001 and `""`/None for 3003), then HOLD (`扣住`)
                    #    both responses on a threading.Event before `try_set_remove_channel` merges them!
                    real_set_remove_atomic = sb_client.set_remove_channel_atomic
                    rej_ready_1001 = threading.Event()
                    rej_ready_3003 = threading.Event()
                    release_old_rejections = threading.Event()
                    captured_rej_rows: dict[str, dict] = {}

                    def gated_set_remove_atomic(guild_id: str, remove_channel_id: str):
                        row = real_set_remove_atomic(guild_id, remove_channel_id)
                        captured_rej_rows[str(guild_id)] = dict(row or {})
                        if str(guild_id) == "1001":
                            rej_ready_1001.set()
                        elif str(guild_id) == "3003":
                            rej_ready_3003.set()
                        self.assertTrue(
                            release_old_rejections.wait(timeout=10.0),
                            "Timed out waiting to release held Pending-rejection response",
                        )
                        return row

                    sb_client.set_remove_channel_atomic = gated_set_remove_atomic
                    try:
                        # Launch `/set_remove_ch` on both guilds (choose "Yes" via direct store/command flow;
                        # use `asyncio.to_thread(w_store.try_set_remove_channel, ...)` and `/set_remove_ch` on 3003)
                        slash_task_1001 = asyncio.create_task(
                            asyncio.to_thread(w_store.try_set_remove_channel, 1001, 1109)
                        )
                        inter_3003, _, fup_3003 = _make_interaction(guild_c)
                        slash_task_3003 = asyncio.create_task(
                            member_cog.set_remove_ch.callback(member_cog, inter_3003, channel_id=3301)
                        )

                        # Wait until BOTH RPCs have already queried Supabase and are holding their Pending-rejected rows
                        await asyncio.to_thread(lambda: self.assertTrue(rej_ready_1001.wait(timeout=5.0)))
                        await asyncio.to_thread(lambda: self.assertTrue(rej_ready_3003.wait(timeout=5.0)))

                        self.assertEqual(captured_rej_rows["1001"].get("leave_latest_status"), "Pending")
                        self.assertEqual(captured_rej_rows["1001"].get("member_remove_channel"), "1101")
                        self.assertEqual(captured_rej_rows["1001"].get("leave_applied_version"), 1)
                        self.assertEqual(captured_rej_rows["3003"].get("leave_latest_status"), "Pending")
                        self.assertEqual(captured_rej_rows["3003"].get("member_remove_channel"), "")
                        self.assertIsNone(captured_rej_rows["3003"].get("leave_applied_version"))

                        # 4. While the old rejected responses are STILL HELD, complete Web ACK for 1001 v2 (1105)
                        #    and 3003 v1 (3302) and verify Bot already sends leave notifications to the new channels!
                        acks_new = await sync_cog.sync_once()
                        self.assertEqual(len(acks_new), 2)
                        self.assertTrue(all(a["kind"] == "leave" and a["success"] and a["accepted"] for a in acks_new))

                        await member_cog.on_member_remove(SimpleNamespace(id=8101, guild=guild_a))
                        await member_cog.on_member_remove(SimpleNamespace(id=8301, guild=guild_c))
                        self.assertEqual(ch_web_new.sent_messages, ["Bye <@8101>!"])
                        self.assertEqual(ch_old.sent_messages, [])
                        self.assertEqual(ch_first_web.sent_messages, ["Bye <@8301>!"])
                        self.assertEqual(ch_first_slash.sent_messages, [])

                        # 5. NOW release (`放行`) the old held Pending-rejection responses!
                        release_old_rejections.set()
                        res_1001 = await slash_task_1001
                        await slash_task_3003
                    finally:
                        release_old_rejections.set()
                        sb_client.set_remove_channel_atomic = real_set_remove_atomic

                    self.assertFalse(res_1001.applied)
                    self.assertIn("未套用", res_1001.reason or "")
                    self.assertEqual(res_1001.config.remove_channel_id, "1105")
                    self.assertEqual(res_1001.config.leave_applied_version, 2)
                    self.assertIn("未套用", fup_3003.await_args.args[0])

                    # 6. Verify Cache, on-disk JSON, AND live `on_member_remove` destination channel ALL keep the NEW values!
                    cfg_a = w_store.get_guild_config(1001)
                    self.assertEqual(cfg_a.remove_channel_id, "1105")
                    self.assertEqual(cfg_a.leave_applied_version, 2)

                    cfg_c = w_store.get_guild_config(3003)
                    self.assertEqual(cfg_c.remove_channel_id, "3302")
                    self.assertEqual(cfg_c.leave_applied_version, 1)

                    with open(welcome_json_path, "r", encoding="utf-8") as jf:
                        disk_json = json.load(jf)
                    self.assertEqual(disk_json["1001"]["member_remove_channel"], "1105")
                    self.assertEqual(disk_json["1001"]["leave_applied_version"], 2)
                    self.assertEqual(disk_json["3003"]["member_remove_channel"], "3302")
                    self.assertEqual(disk_json["3003"]["leave_applied_version"], 1)

                    await member_cog.on_member_remove(SimpleNamespace(id=8102, guild=guild_a))
                    await member_cog.on_member_remove(SimpleNamespace(id=8302, guild=guild_c))
                    self.assertEqual(ch_web_new.sent_messages, ["Bye <@8101>!", "Bye <@8102>!"])
                    self.assertEqual(ch_old.sent_messages, [])
                    self.assertEqual(ch_slash_rejected.sent_messages, [])
                    self.assertEqual(ch_first_web.sent_messages, ["Bye <@8301>!", "Bye <@8302>!"])
                    self.assertEqual(ch_first_slash.sent_messages, [])
                finally:
                    if sync_cog._session and not sync_cog._session.closed:
                        await sync_cog._session.close()
            finally:
                proc.terminate()
                proc.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()
