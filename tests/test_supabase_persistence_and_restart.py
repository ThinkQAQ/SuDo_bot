from datetime import datetime, timezone
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import re
import shutil
import subprocess
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock
from urllib.parse import parse_qs, unquote, urlparse

from cogs.member import Member
from cogs.portal_sync import PortalSync
from scripts.import_welcome_to_supabase import main as run_import_cli
from tests.test_e2e_portal_bot_integration import _find_free_port, _find_portal_dll
from tests.test_portal_welcome import FakeBot, FakeGuild, FakeTextChannel
from util.supabase_welcome import SupabaseWelcomeClient
from util.welcome_store import WelcomeStore


class _MockSupabaseState:
    def __init__(self, expected_key: str):
        self.expected_key = expected_key
        self.lock = threading.Lock()
        self.welcome_rows: dict[str, dict] = {}
        self.failure_rows: list[dict] = []
        self.raw_welcome_table_post_count = 0


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _ensure_row_locked(state: _MockSupabaseState, gid: str) -> dict:
    row = state.welcome_rows.get(gid)
    if row is None:
        row = {
            "guild_id": gid,
            "next_version": 1,
            "applied_version": None,
            "applied_enabled": None,
            "applied_channel_id": None,
            "applied_welcome_message": None,
            "applied_updated_at": None,
            "applied_updated_by": None,
            "member_remove_channel": "",
            "latest_version": None,
            "latest_enabled": None,
            "latest_channel_id": None,
            "latest_welcome_message": None,
            "latest_status": None,
            "latest_failure_reason": None,
            "latest_updated_at": None,
            "latest_updated_by": None,
            "updated_at": _now_iso(),
        }
        state.welcome_rows[gid] = row
    return row


def _start_mock_supabase_server(expected_key: str) -> tuple[ThreadingHTTPServer, _MockSupabaseState, str]:
    state = _MockSupabaseState(expected_key)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format, *_args):
            return

        def _check_auth(self) -> bool:
            api_key = self.headers.get("apikey", "")
            auth = self.headers.get("Authorization", "")
            if api_key != state.expected_key or auth != f"Bearer {state.expected_key}":
                self.send_response(401)
                self.end_headers()
                return False
            return True

        def _send_json(self, code: int, payload) -> None:
            raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self):
            if not self._check_auth():
                return
            parsed = urlparse(self.path)
            qs = parse_qs(parsed.query)

            if parsed.path == "/rest/v1/welcome_guild_settings":
                with state.lock:
                    if "guild_id" in qs:
                        expr = qs["guild_id"][0]
                        m = re.match(r"^eq\.(.+)$", expr)
                        gid = unquote(m.group(1)) if m else ""
                        row = state.welcome_rows.get(gid)
                        self._send_json(200, [dict(row)] if row is not None else [])
                    else:
                        self._send_json(200, [dict(r) for r in state.welcome_rows.values()])
                return

            if parsed.path == "/rest/v1/welcome_apply_failures":
                limit = int(qs.get("limit", ["100"])[0])
                with state.lock:
                    rows = list(reversed(state.failure_rows))[:limit]
                self._send_json(200, rows)
                return

            self.send_response(404)
            self.end_headers()

        def do_POST(self):
            if not self._check_auth():
                return
            parsed = urlparse(self.path)
            length = int(self.headers.get("Content-Length", "0"))
            raw_body = self.rfile.read(length).decode("utf-8") if length > 0 else "{}"
            body = json.loads(raw_body)

            if parsed.path.startswith("/rest/v1/rpc/"):
                fn_name = parsed.path[len("/rest/v1/rpc/"):]
                with state.lock:
                    self._handle_rpc_locked(fn_name, body)
                return

            if parsed.path == "/rest/v1/welcome_guild_settings":
                # Only reachable by explicit `--force` CLI import
                items = body if isinstance(body, list) else [body]
                with state.lock:
                    state.raw_welcome_table_post_count += 1
                    for item in items:
                        gid = str(item["guild_id"])
                        state.welcome_rows[gid] = dict(item)
                self.send_response(201)
                self.end_headers()
                return

            if parsed.path == "/rest/v1/welcome_apply_failures":
                items = body if isinstance(body, list) else [body]
                with state.lock:
                    for item in items:
                        state.failure_rows.append(dict(item))
                self.send_response(201)
                self.end_headers()
                return

            self.send_response(404)
            self.end_headers()

        def _handle_rpc_locked(self, fn_name: str, args: dict) -> None:
            now_iso = _now_iso()

            if fn_name == "set_guild_remove_channel":
                gid = str(args["p_guild_id"]).strip()
                rem_ch = str(args.get("p_remove_channel_id") or "").strip()
                row = _ensure_row_locked(state, gid)
                row["member_remove_channel"] = rem_ch
                row["updated_at"] = now_iso
                self.send_response(204)
                self.end_headers()
                return

            if fn_name == "save_pending_welcome_setting":
                gid = str(args["p_guild_id"]).strip()
                enabled = bool(args.get("p_enabled", False))
                ch = str(args.get("p_channel_id") or "").strip() if enabled else ""
                raw_msg = str(args.get("p_welcome_message") or "").strip()
                updated_by = str(args.get("p_updated_by") or "")

                row = _ensure_row_locked(state, gid)
                ver = max(
                    int(row.get("next_version") or 1),
                    int(row.get("latest_version") or 0) + 1,
                    int(row.get("applied_version") or 0) + 1,
                )
                msg = raw_msg or str(row.get("applied_welcome_message") or "").strip() or "Welcome {user}!"

                row["next_version"] = ver + 1
                row["latest_version"] = ver
                row["latest_enabled"] = enabled
                row["latest_channel_id"] = ch
                row["latest_welcome_message"] = msg
                row["latest_status"] = "Pending"
                row["latest_failure_reason"] = None
                row["latest_updated_at"] = now_iso
                row["latest_updated_by"] = updated_by
                row["updated_at"] = now_iso
                self._send_json(200, [dict(row)])
                return

            if fn_name == "ack_welcome_setting_version":
                gid = str(args["p_guild_id"]).strip()
                ver = int(args["p_version"])
                ok = bool(args.get("p_success", False))
                reason = str(args.get("p_reason") or "").strip()

                row = state.welcome_rows.get(gid)
                if row is None or row.get("latest_version") != ver or row.get("latest_status") != "Pending":
                    self._send_json(200, False)
                    return

                if ok:
                    row["latest_status"] = "Applied"
                    row["latest_failure_reason"] = None
                    row["latest_updated_at"] = now_iso
                    row["applied_version"] = row["latest_version"]
                    row["applied_enabled"] = row["latest_enabled"]
                    row["applied_channel_id"] = row["latest_channel_id"]
                    row["applied_welcome_message"] = row["latest_welcome_message"]
                    row["applied_updated_at"] = now_iso
                    row["applied_updated_by"] = row["latest_updated_by"]
                    row["updated_at"] = now_iso
                else:
                    row["latest_status"] = "Failed"
                    row["latest_failure_reason"] = reason or "Bot 套用設定時回報未知錯誤"
                    row["latest_updated_at"] = now_iso
                    row["updated_at"] = now_iso

                self._send_json(200, True)
                return

            if fn_name == "seed_guild_welcome_if_absent":
                gid = str(args["p_guild_id"]).strip()
                enabled = bool(args.get("p_enabled", False))
                ch = str(args.get("p_channel_id") or "").strip() if enabled else ""
                rem = str(args.get("p_remove_channel_id") or "").strip()
                msg = str(args.get("p_welcome_message") or "").strip() or "Welcome {user}!"
                ver = max(1, int(args.get("p_version") or 1))
                updated_by = str(args.get("p_updated_by") or "bot-seed")

                row = _ensure_row_locked(state, gid)
                if row.get("applied_version") is None and row.get("latest_version") is None:
                    row["next_version"] = max(int(row.get("next_version") or 1), ver + 1)
                    row["applied_version"] = ver
                    row["applied_enabled"] = enabled
                    row["applied_channel_id"] = ch
                    row["applied_welcome_message"] = msg
                    row["applied_updated_at"] = now_iso
                    row["applied_updated_by"] = updated_by
                    if not str(row.get("member_remove_channel") or "").strip() and rem:
                        row["member_remove_channel"] = rem
                    row["latest_version"] = ver
                    row["latest_enabled"] = enabled
                    row["latest_channel_id"] = ch
                    row["latest_welcome_message"] = msg
                    row["latest_status"] = "Applied"
                    row["latest_failure_reason"] = None
                    row["latest_updated_at"] = now_iso
                    row["latest_updated_by"] = updated_by
                    row["updated_at"] = now_iso
                elif not str(row.get("member_remove_channel") or "").strip() and rem:
                    row["member_remove_channel"] = rem
                    row["updated_at"] = now_iso

                self._send_json(200, [dict(row)])
                return

            if fn_name == "apply_slash_join_channel":
                gid = str(args["p_guild_id"]).strip()
                ch = str(args.get("p_channel_id") or "").strip()
                expected_base = args.get("p_expected_base_version")

                row = _ensure_row_locked(state, gid)
                highest = max(int(row.get("latest_version") or 0), int(row.get("applied_version") or 0))
                if row.get("latest_status") == "Pending" or (
                    expected_base is not None and highest > int(expected_base)
                ):
                    self._send_json(200, [dict(row)])
                    return

                enabled = bool(ch)
                ver = max(int(row.get("next_version") or 1), highest + 1)
                msg = str(row.get("applied_welcome_message") or "").strip() or "Welcome {user}!"

                row["next_version"] = ver + 1
                row["applied_version"] = ver
                row["applied_enabled"] = enabled
                row["applied_channel_id"] = ch if enabled else ""
                row["applied_welcome_message"] = msg
                row["applied_updated_at"] = now_iso
                row["applied_updated_by"] = "discord-slash"
                row["latest_version"] = ver
                row["latest_enabled"] = enabled
                row["latest_channel_id"] = ch if enabled else ""
                row["latest_welcome_message"] = msg
                row["latest_status"] = "Applied"
                row["latest_failure_reason"] = None
                row["latest_updated_at"] = now_iso
                row["latest_updated_by"] = "discord-slash"
                row["updated_at"] = now_iso

                self._send_json(200, [dict(row)])
                return

            self.send_response(404)
            self.end_headers()

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, state, f"http://127.0.0.1:{port}"


class SupabasePersistenceAndRestartE2ETests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.supabase_key = "dddddddddddd"
        self.server, self.db_state, self.supabase_url = _start_mock_supabase_server(self.supabase_key)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    def test_legacy_json_import_cli_idempotency_and_other_json_untouched(self):
        with tempfile.TemporaryDirectory() as tmp_dir:
            welcome_path = os.path.join(tmp_dir, "member_welcome.json")
            bank_path = os.path.join(tmp_dir, "bank.json")
            reminder_path = os.path.join(tmp_dir, "reminder.json")
            role_path = os.path.join(tmp_dir, "role_msg.json")

            legacy_welcome = {
                "1001": {"member_join_channel": "1101", "member_remove_channel": "1109"},
                "2002": {"member_join_channel": "2201", "member_remove_channel": ""},
            }
            with open(welcome_path, "w", encoding="utf-8") as f:
                json.dump(legacy_welcome, f)
            for p, content in ((bank_path, {"u1": 100}), (reminder_path, []), (role_path, {"1001": []})):
                with open(p, "w", encoding="utf-8") as f:
                    json.dump(content, f)

            prev_url = os.environ.get("SUPABASE_URL")
            prev_key = os.environ.get("SUPABASE_SERVICE_ROLE_KEY")
            os.environ["SUPABASE_URL"] = self.supabase_url
            os.environ["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            try:
                # 1. Dry-run writes nothing
                rc_dry = run_import_cli(["--file", welcome_path, "--dry-run"])
                self.assertEqual(rc_dry, 0)
                self.assertEqual(len(self.db_state.welcome_rows), 0)

                # 2. Actual import writes both Guild A and Guild B isolated via atomic seed RPC (no raw full-row POST)
                rc_imp = run_import_cli(["--file", welcome_path])
                self.assertEqual(rc_imp, 0)
                self.assertEqual(self.db_state.raw_welcome_table_post_count, 0)
                self.assertEqual(set(self.db_state.welcome_rows.keys()), {"1001", "2002"})
                self.assertEqual(self.db_state.welcome_rows["1001"]["applied_channel_id"], "1101")
                self.assertEqual(self.db_state.welcome_rows["1001"]["member_remove_channel"], "1109")
                self.assertEqual(self.db_state.welcome_rows["2002"]["applied_channel_id"], "2201")

                # 3. Simulate Guild A updated to v2 in Supabase -> re-running without --force must NOT overwrite v2
                self.db_state.welcome_rows["1001"]["applied_version"] = 2
                self.db_state.welcome_rows["1001"]["applied_channel_id"] = "1102"
                self.db_state.welcome_rows["1001"]["applied_welcome_message"] = "Updated v2 {user}!"

                rc_second = run_import_cli(["--file", welcome_path])
                self.assertEqual(rc_second, 0)
                self.assertEqual(self.db_state.welcome_rows["1001"]["applied_version"], 2)
                self.assertEqual(self.db_state.welcome_rows["1001"]["applied_channel_id"], "1102")

                # Verify bank, reminder, role JSON files were never modified
                with open(bank_path, "r", encoding="utf-8") as f:
                    self.assertEqual(json.load(f), {"u1": 100})
                with open(reminder_path, "r", encoding="utf-8") as f:
                    self.assertEqual(json.load(f), [])
                with open(role_path, "r", encoding="utf-8") as f:
                    self.assertEqual(json.load(f), {"1001": []})
            finally:
                if prev_url is None:
                    os.environ.pop("SUPABASE_URL", None)
                else:
                    os.environ["SUPABASE_URL"] = prev_url
                if prev_key is None:
                    os.environ.pop("SUPABASE_SERVICE_ROLE_KEY", None)
                else:
                    os.environ["SUPABASE_SERVICE_ROLE_KEY"] = prev_key

    async def test_interleaved_bot_stale_snapshot_and_web_pending_save_regression(self):
        """
        Regression test for interleaved write data-loss bug:
          1. Bot reads Guild A settings snapshot at v1.
          2. Web saves a new Pending version (v2, "等待套用") via atomic DB RPC.
          3. While Bot still holds the stale v1 snapshot, Bot runs `/set_remove_ch` (and also tests
             a stale v1-based `/set_join_ch`).
          4. Verifies v2 remains "Pending" (not overwritten by stale snapshot), leave channel IS
             updated, zero raw full-row table overwrites occurred, and subsequent Bot sync applies v2
             while keeping the new leave channel active!
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
        sb_client.seed_guild_welcome_if_absent_atomic(
            guild_id="1001",
            enabled=True,
            channel_id="1101",
            remove_channel_id="1108",
            welcome_message="Original v1 {user}!",
            version=1,
            updated_by="init",
        )

        with tempfile.TemporaryDirectory() as tmp_dir:
            bot_welcome_path = os.path.join(tmp_dir, "member_welcome.json")
            store = WelcomeStore(bot_welcome_path, supabase_client=sb_client)

            # 1. Bot reads Guild A snapshot at t1 (caches v1 in memory)
            t1_snapshot = store.get_guild_config("1001")
            self.assertIsNotNone(t1_snapshot)
            self.assertEqual(t1_snapshot.applied_version, 1)
            self.assertEqual(t1_snapshot.channel_id, "1101")
            self.assertEqual(t1_snapshot.remove_channel_id, "1108")

            # 2. Web Portal saves new Pending version v2 ("等待套用") at t2 via atomic DB RPC
            status, raw = sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_welcome_setting",
                body=json.dumps(
                    {
                        "p_guild_id": "1001",
                        "p_enabled": True,
                        "p_channel_id": "1102",
                        "p_welcome_message": "交錯寫入回歸：歡迎 {user} 加入 {server}！",
                        "p_updated_by": "web-admin",
                    },
                    ensure_ascii=False,
                ),
                extra_headers={"Content-Type": "application/json"},
            )
            self.assertEqual(status, 200)
            saved_rows = json.loads(raw)
            self.assertEqual(saved_rows[0]["latest_version"], 2)
            self.assertEqual(saved_rows[0]["latest_status"], "Pending")

            # 3A. Bot executes /set_remove_ch (updating leave channel to 1199) while holding stale t1 v1 cache!
            store.set_remove_channel("1001", "1199")

            row_after_remove = sb_client.fetch_guild_row("1001")
            self.assertIsNotNone(row_after_remove)
            self.assertEqual(row_after_remove["member_remove_channel"], "1199")
            self.assertEqual(row_after_remove["latest_version"], 2)
            self.assertEqual(row_after_remove["latest_status"], "Pending")
            self.assertEqual(row_after_remove["latest_channel_id"], "1102")
            self.assertEqual(
                row_after_remove["latest_welcome_message"],
                "交錯寫入回歸：歡迎 {user} 加入 {server}！",
            )

            # 3B. Even if Bot also attempts /set_join_ch based on its stale v1 snapshot, Pending v2 in DB is protected
            #     AND Bot local store keeps confirmed channel 1101 (never writing rejected 1105 locally)!
            join_res = store.try_set_join_channel("1001", "1105")
            self.assertFalse(join_res.applied)
            self.assertEqual(store.get_guild_config("1001").channel_id, "1101")
            row_after_stale_join = sb_client.fetch_guild_row("1001")
            self.assertEqual(row_after_stale_join["member_remove_channel"], "1199")
            self.assertEqual(row_after_stale_join["applied_channel_id"], "1101")
            self.assertEqual(row_after_stale_join["latest_version"], 2)
            self.assertEqual(row_after_stale_join["latest_status"], "Pending")
            self.assertEqual(row_after_stale_join["latest_channel_id"], "1102")
            self.assertEqual(self.db_state.raw_welcome_table_post_count, 0)

            # 4. Run live C# Web process + Python PortalSync to confirm Pending v2 applies & leave channel 1199 works!
            repo_root = os.path.abspath(os.getcwd())
            dll_path = _find_portal_dll(repo_root)
            self.assertTrue(dll_path and os.path.exists(dll_path))
            dotnet_bin = shutil.which("dotnet") or "dotnet"
            port = _find_free_port()
            shared_key = "aaaaaaaaaaaa"

            env = os.environ.copy()
            env.pop("ASPNETCORE_URLS", None)
            env["PORT"] = str(port)
            env["SUPABASE_URL"] = self.supabase_url
            env["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            env["PORTAL_SHARED_SECRET"] = shared_key
            env["PORTAL_STATE_FILE"] = os.path.join(tmp_dir, "ephemeral.json")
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
                self.assertTrue(ready)

                ch_1101 = FakeTextChannel(1101, "old", can_send=True)
                ch_1102 = FakeTextChannel(1102, "new", can_send=True)
                ch_1199 = FakeTextChannel(1199, "leave-new", can_send=True)
                guild_a = FakeGuild(1001, "Alpha", [ch_1101, ch_1102, ch_1199])
                bot = FakeBot([guild_a])
                member_cog = Member(bot, store=store)
                sync_cog = PortalSync(bot, store=store, portal_api_url=f"http://127.0.0.1:{port}", shared_secret=shared_key)
                try:
                    acks = await sync_cog.sync_once()
                    self.assertEqual(len(acks), 1)
                    self.assertTrue(acks[0]["success"])
                    self.assertEqual(acks[0]["version"], 2)

                    final_row = sb_client.fetch_guild_row("1001")
                    self.assertEqual(final_row["applied_version"], 2)
                    self.assertEqual(final_row["applied_channel_id"], "1102")
                    self.assertEqual(final_row["latest_status"], "Applied")
                    self.assertEqual(final_row["member_remove_channel"], "1199")

                    await member_cog.on_member_join(SimpleNamespace(id=6001, guild=guild_a))
                    await member_cog.on_member_remove(SimpleNamespace(id=6001, guild=guild_a))
                    self.assertEqual(ch_1102.sent_messages, ["交錯寫入回歸：歡迎 <@6001> 加入 Alpha！"])
                    self.assertEqual(ch_1199.sent_messages, ["Bye <@6001>!"])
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

    async def test_slash_set_join_ch_rejected_when_pending_version_exists_keeps_channel_a(self):
        """
        Regression test for `/set_join_ch` when Web Portal has a Pending version:
          - Confirmed active channel is A (1101).
          - Web Portal has a Pending version v2 (channel 1103).
          - Admin runs `/set_join_ch` attempting to switch to channel B (1102) and confirms Yes.
          - Verifies:
            1) Supabase DB still uses A (1101) as applied_channel_id.
            2) Bot (in-memory store, local JSON file, and live `on_member_join`) still uses A (1101), never B (1102).
            3) Slash command replies that the change was NOT applied ("未套用"), NOT "設置成功".
            4) Pending version v2 (channel 1103) remains intact as "Pending".
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
        sb_client.seed_guild_welcome_if_absent_atomic(
            guild_id="1001",
            enabled=True,
            channel_id="1101",
            remove_channel_id="",
            welcome_message="Active A welcome {user}!",
            version=1,
            updated_by="init",
        )

        # Save Pending version v2 (channel 1103) on Web Portal
        status, _ = sb_client._request(
            "POST",
            "/rest/v1/rpc/save_pending_welcome_setting",
            body=json.dumps(
                {
                    "p_guild_id": "1001",
                    "p_enabled": True,
                    "p_channel_id": "1103",
                    "p_welcome_message": "Pending Web v2 {user}!",
                    "p_updated_by": "web-admin",
                },
                ensure_ascii=False,
            ),
            extra_headers={"Content-Type": "application/json"},
        )
        self.assertEqual(status, 200)

        with tempfile.TemporaryDirectory() as tmp_dir:
            bot_welcome_path = os.path.join(tmp_dir, "member_welcome.json")
            store = WelcomeStore(bot_welcome_path, supabase_client=sb_client)

            ch_a = FakeTextChannel(1101, "channel-a", can_send=True)
            ch_b = FakeTextChannel(1102, "channel-b", can_send=True)
            ch_pending = FakeTextChannel(1103, "channel-pending", can_send=True)
            guild = FakeGuild(1001, "Alpha", [ch_a, ch_b, ch_pending])
            bot = FakeBot([guild])

            prompt_view_holder = {}
            is_done = False

            async def fake_send_message(text, view=None):
                nonlocal is_done
                is_done = True
                prompt_view_holder["text"] = text
                prompt_view_holder["view"] = view

            async def fake_wait_for(_event, check=None):
                # Simulate admin clicking "Yes" on YesNoButton overwrite confirmation
                view = prompt_view_holder["view"]
                view.value = True
                if check is not None:
                    check(SimpleNamespace(message=SimpleNamespace(id=901), author=author))

            bot.wait_for = fake_wait_for
            author = SimpleNamespace(id=42)
            followup_send = AsyncMock()
            inter = SimpleNamespace(
                guild=guild,
                author=author,
                response=SimpleNamespace(
                    is_done=lambda: is_done,
                    send_message=AsyncMock(side_effect=fake_send_message),
                ),
                original_response=AsyncMock(return_value=SimpleNamespace(id=901)),
                followup=SimpleNamespace(send=followup_send),
            )

            member_cog = Member(bot, store=store)

            # Execute `/set_join_ch` trying to switch from A (1101) to B (1102)
            await member_cog.set_join_ch.callback(member_cog, inter, channel_id=1102)

            # 1) Command reply clearly tells user it was NOT applied (and never says "設置成功")
            followup_send.assert_awaited_once()
            reply_msg = followup_send.await_args.args[0]
            self.assertIn("未套用", reply_msg)
            self.assertNotIn("設置成功", reply_msg)

            # 2) Database continues using A (1101), and Pending version v2 (1103) is still preserved!
            db_row = sb_client.fetch_guild_row("1001")
            self.assertIsNotNone(db_row)
            self.assertEqual(db_row["applied_version"], 1)
            self.assertEqual(db_row["applied_channel_id"], "1101")
            self.assertEqual(db_row["applied_welcome_message"], "Active A welcome {user}!")
            self.assertEqual(db_row["latest_version"], 2)
            self.assertEqual(db_row["latest_status"], "Pending")
            self.assertEqual(db_row["latest_channel_id"], "1103")
            self.assertEqual(db_row["latest_welcome_message"], "Pending Web v2 {user}!")

            # 3) Bot store (in-memory AND local JSON file on disk) continues using A (1101), never B (1102)!
            active_cfg = store.get_guild_config("1001")
            self.assertIsNotNone(active_cfg)
            self.assertEqual(active_cfg.channel_id, "1101")
            with open(bot_welcome_path, "r", encoding="utf-8") as f:
                disk_json = json.load(f)
            self.assertEqual(disk_json["1001"]["member_join_channel"], "1101")

            # 4) Live member join event sends welcome message to A (1101), with 0 messages sent to B (1102)
            await member_cog.on_member_join(SimpleNamespace(id=7777, guild=guild))
            self.assertEqual(ch_a.sent_messages, ["Active A welcome <@7777>!"])
            self.assertEqual(ch_b.sent_messages, [])

            # 5) Once Pending v2 is settled (ACKed as Applied), /set_join_ch to B (1102) succeeds normally!
            ack_status, _ = sb_client._request(
                "POST",
                "/rest/v1/rpc/ack_welcome_setting_version",
                body=json.dumps({"p_guild_id": "1001", "p_version": 2, "p_success": True}),
                extra_headers={"Content-Type": "application/json"},
            )
            self.assertEqual(ack_status, 200)
            store.hydrate_from_supabase()

            is_done = False
            followup_send.reset_mock()
            await member_cog.set_join_ch.callback(member_cog, inter, channel_id=1102)
            followup_send.assert_awaited_once_with("設置成功")
            self.assertEqual(sb_client.fetch_guild_row("1001")["applied_channel_id"], "1102")
            self.assertEqual(store.get_guild_config("1001").channel_id, "1102")

    async def test_dual_service_restart_with_supabase_and_render_port_e2e(self):
        """
        End-to-end verification across TWO separate lifecycles of BOTH the C# Release DLL process
        (bound via Render's `PORT` env var) and the Python Bot:
          Import legacy JSON -> Modify Guild A -> Bot ACK -> Restart BOTH services with fresh/stale
          container disks -> New member joins Guild A (receives v2 message) & Guild B (keeps v1).
        """
        repo_root = os.path.abspath(os.getcwd())
        dll_path = _find_portal_dll(repo_root)
        self.assertTrue(dll_path and os.path.exists(dll_path), "SuDoBot.Web.dll not found")
        dotnet_bin = shutil.which("dotnet") or "dotnet"
        shared_key = "aaaaaaaaaaaa"

        # Step 0: Import legacy JSON into Supabase
        with tempfile.TemporaryDirectory() as seed_dir:
            legacy_file = os.path.join(seed_dir, "member_welcome.json")
            with open(legacy_file, "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "1001": {"member_join_channel": "1101", "member_remove_channel": "1109"},
                        "2002": {"member_join_channel": "2201", "member_remove_channel": ""},
                    },
                    f,
                )
            prev_u, prev_k = os.environ.get("SUPABASE_URL"), os.environ.get("SUPABASE_SERVICE_ROLE_KEY")
            os.environ["SUPABASE_URL"] = self.supabase_url
            os.environ["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            try:
                self.assertEqual(run_import_cli(["--file", legacy_file]), 0)
            finally:
                if prev_u is None:
                    os.environ.pop("SUPABASE_URL", None)
                else:
                    os.environ["SUPABASE_URL"] = prev_u
                if prev_k is None:
                    os.environ.pop("SUPABASE_SERVICE_ROLE_KEY", None)
                else:
                    os.environ["SUPABASE_SERVICE_ROLE_KEY"] = prev_k

        def start_web_process(port: int, dp_dir: str) -> subprocess.Popen:
            env = os.environ.copy()
            # Intentionally omit ASPNETCORE_URLS to verify Render `PORT` binding in SuDoBot.Web!
            env.pop("ASPNETCORE_URLS", None)
            env["PORT"] = str(port)
            env["SUPABASE_URL"] = self.supabase_url
            env["SUPABASE_SERVICE_ROLE_KEY"] = self.supabase_key
            env["PORTAL_SHARED_SECRET"] = shared_key
            env["PORTAL_STATE_FILE"] = os.path.join(dp_dir, "ephemeral-state.json")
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
            if not ready:
                proc.kill()
                self.fail(f"SuDoBot.Web did not bind Render PORT={port} in time")
            return proc

        # --- Lifecycle #1: Web #1 + Bot #1 ---
        with tempfile.TemporaryDirectory() as container1_dir:
            port1 = _find_free_port()
            proc1 = start_web_process(port1, container1_dir)
            try:
                bot1_welcome_path = os.path.join(container1_dir, "member_welcome.json")
                sb_client1 = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
                store1 = WelcomeStore(bot1_welcome_path, supabase_client=sb_client1)

                ch_a1 = FakeTextChannel(1101, "alpha-old", can_send=True)
                ch_a2 = FakeTextChannel(1102, "alpha-new", can_send=True)
                guild_a1 = FakeGuild(1001, "Alpha", [ch_a1, ch_a2])
                ch_b1 = FakeTextChannel(2201, "beta-main", can_send=True)
                guild_b1 = FakeGuild(2002, "Beta", [ch_b1])

                bot1 = FakeBot([guild_a1, guild_b1])
                sync1 = PortalSync(bot1, store=store1, portal_api_url=f"http://127.0.0.1:{port1}", shared_secret=shared_key)
                try:
                    await sync1.sync_once()

                    # Queue Pending v2 update for Guild A via atomic DB RPC (Web -> Bot -> ACK flow)
                    status, _ = sb_client1._request(
                        "POST",
                        "/rest/v1/rpc/save_pending_welcome_setting",
                        body=json.dumps(
                            {
                                "p_guild_id": "1001",
                                "p_enabled": True,
                                "p_channel_id": "1102",
                                "p_welcome_message": "重啟後依然生效：歡迎 {user} 來到 {server}！",
                                "p_updated_by": "web-admin",
                            },
                            ensure_ascii=False,
                        ),
                        extra_headers={"Content-Type": "application/json"},
                    )
                    self.assertEqual(status, 200)

                    acks = await sync1.sync_once()
                    self.assertEqual(len(acks), 1)
                    self.assertTrue(acks[0]["success"])
                    self.assertEqual(acks[0]["version"], 2)

                    # Confirm Supabase row for Guild A promoted to Applied v2, while Guild B stayed v1
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_version"], 2)
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_channel_id"], "1102")
                    self.assertEqual(self.db_state.welcome_rows["2002"]["applied_version"], 1)
                    self.assertEqual(self.db_state.raw_welcome_table_post_count, 0)
                finally:
                    if sync1._session and not sync1._session.closed:
                        await sync1._session.close()
            finally:
                proc1.terminate()
                try:
                    proc1.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc1.kill()
                    proc1.wait(timeout=5)

        # container1_dir is now completely wiped!
        # --- Lifecycle #2: Restart BOTH Web #2 and Bot #2 with stale/ephemeral container filesystems ---
        with tempfile.TemporaryDirectory() as container2_dir:
            # Simulate Render Python container waking up with git's OLD unversioned member_welcome.json!
            stale_bot_welcome_path = os.path.join(container2_dir, "member_welcome.json")
            with open(stale_bot_welcome_path, "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "1001": {"member_join_channel": "1101", "member_remove_channel": "1109"},
                        "2002": {"member_join_channel": "2201", "member_remove_channel": ""},
                    },
                    f,
                )

            port2 = _find_free_port()
            proc2 = start_web_process(port2, container2_dir)
            try:
                sb_client2 = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
                store2 = WelcomeStore(stale_bot_welcome_path, supabase_client=sb_client2)

                ch2_a_old = FakeTextChannel(1101, "alpha-old", can_send=True)
                ch2_a_new = FakeTextChannel(1102, "alpha-new", can_send=True)
                ch2_a_leave = FakeTextChannel(1109, "alpha-leave", can_send=True)
                guild_a2 = FakeGuild(1001, "Alpha", [ch2_a_old, ch2_a_new, ch2_a_leave])

                ch2_b_main = FakeTextChannel(2201, "beta-main", can_send=True)
                guild_b2 = FakeGuild(2002, "Beta", [ch2_b_main])

                bot2 = FakeBot([guild_a2, guild_b2])
                member_cog2 = Member(bot2, store=store2)
                sync2 = PortalSync(bot2, store=store2, portal_api_url=f"http://127.0.0.1:{port2}", shared_secret=shared_key)
                try:
                    # Sync after restart -> must NOT clobber v2 with stale 1101!
                    await sync2.sync_once()
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_version"], 2)
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_channel_id"], "1102")
                    self.assertEqual(self.db_state.raw_welcome_table_post_count, 0)

                    # New member joins Guild A and Guild B after BOTH services restarted!
                    await member_cog2.on_member_join(SimpleNamespace(id=9001, guild=guild_a2))
                    await member_cog2.on_member_join(SimpleNamespace(id=9002, guild=guild_b2))
                    await member_cog2.on_member_remove(SimpleNamespace(id=9001, guild=guild_a2))

                    self.assertEqual(ch2_a_old.sent_messages, [])
                    self.assertEqual(
                        ch2_a_new.sent_messages,
                        ["重啟後依然生效：歡迎 <@9001> 來到 Alpha！"],
                    )
                    self.assertEqual(ch2_a_leave.sent_messages, ["Bye <@9001>!"])
                    self.assertEqual(ch2_b_main.sent_messages, ["Welcome <@9002>!"])
                finally:
                    if sync2._session and not sync2._session.closed:
                        await sync2._session.close()
            finally:
                proc2.terminate()
                try:
                    proc2.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc2.kill()
                    proc2.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()
