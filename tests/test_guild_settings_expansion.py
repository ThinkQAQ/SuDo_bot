import http.client
import json
import os
import shutil
import subprocess
import tempfile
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

            # Verify `/list_msg_manage_setting` reflects exact configured channels
            inter_list, send_list, _ = _make_interaction(guild_a)
            await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list)
            embed = send_list.await_args.kwargs["embed"]
            fields = {f.name: f.value for f in embed.fields}
            self.assertEqual(fields["Message edit channel"], "<#1103>")
            self.assertEqual(fields["Message delete channel"], "<#1104>")
            self.assertIn("<#1102>", fields["Non-listening channel"])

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


if __name__ == "__main__":
    unittest.main()
