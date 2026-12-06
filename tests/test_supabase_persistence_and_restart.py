import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import re
import shutil
import socket
import subprocess
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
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
                        self._send_json(200, [row] if row is not None else [])
                    else:
                        self._send_json(200, list(state.welcome_rows.values()))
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

            if parsed.path == "/rest/v1/welcome_guild_settings":
                items = body if isinstance(body, list) else [body]
                with state.lock:
                    for item in items:
                        gid = str(item["guild_id"])
                        state.welcome_rows[gid] = item
                self.send_response(201)
                self.end_headers()
                return

            if parsed.path == "/rest/v1/welcome_apply_failures":
                items = body if isinstance(body, list) else [body]
                with state.lock:
                    for item in items:
                        state.failure_rows.append(item)
                self.send_response(201)
                self.end_headers()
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

                # 2. Actual import writes both Guild A and Guild B isolated
                rc_imp = run_import_cli(["--file", welcome_path])
                self.assertEqual(rc_imp, 0)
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
            env["DISCORD_OWNER_ID"] = "900000000000000001"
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

                    # Queue Pending v2 update for Guild A in Supabase (Web -> Bot -> ACK flow)
                    with self.db_state.lock:
                        row_a = dict(self.db_state.welcome_rows["1001"])
                        row_a["next_version"] = 3
                        row_a["latest_version"] = 2
                        row_a["latest_enabled"] = True
                        row_a["latest_channel_id"] = "1102"
                        row_a["latest_welcome_message"] = "重啟後依然生效：歡迎 {user} 來到 {server}！"
                        row_a["latest_status"] = "Pending"
                        row_a["latest_failure_reason"] = None
                        self.db_state.welcome_rows["1001"] = row_a

                    acks = await sync1.sync_once()
                    self.assertEqual(len(acks), 1)
                    self.assertTrue(acks[0]["success"])
                    self.assertEqual(acks[0]["version"], 2)

                    # Confirm Supabase row for Guild A promoted to Applied v2, while Guild B stayed v1
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_version"], 2)
                    self.assertEqual(self.db_state.welcome_rows["1001"]["applied_channel_id"], "1102")
                    self.assertEqual(self.db_state.welcome_rows["2002"]["applied_version"], 1)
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
