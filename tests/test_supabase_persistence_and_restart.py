import asyncio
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
        self.message_log_rows: dict[str, dict] = {}
        self.ticket_settings_rows: dict[str, dict] = {}
        self.ticket_rows: dict[int, dict] = {}
        self.ticket_audit_rows: list[dict] = []
        self.next_ticket_row_id: int = 1
        self.failure_rows: list[dict] = []
        self.raw_welcome_table_post_count = 0
        self.rpc_pre_hook = None
        self.rpc_post_hook = None
        self.legacy_remove_rpc_204 = False
        self.get_welcome_post_snapshot_hook = None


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
            "remove_channel_version": 0,
            "latest_version": None,
            "latest_enabled": None,
            "latest_channel_id": None,
            "latest_welcome_message": None,
            "latest_status": None,
            "latest_failure_reason": None,
            "latest_updated_at": None,
            "latest_updated_by": None,
            "leave_next_version": 1,
            "leave_applied_version": None,
            "leave_applied_enabled": None,
            "leave_applied_channel_id": None,
            "leave_applied_updated_at": None,
            "leave_applied_updated_by": None,
            "leave_latest_version": None,
            "leave_latest_enabled": None,
            "leave_latest_channel_id": None,
            "leave_latest_status": None,
            "leave_latest_failure_reason": None,
            "leave_latest_updated_at": None,
            "leave_latest_updated_by": None,
            "updated_at": _now_iso(),
        }
        state.welcome_rows[gid] = row
    return row


def _ensure_msg_log_row_locked(state: _MockSupabaseState, gid: str) -> dict:
    row = state.message_log_rows.get(gid)
    if row is None:
        row = {
            "guild_id": gid,
            "next_version": 1,
            "applied_version": None,
            "applied_edit_channel_id": "",
            "applied_delete_channel_id": "",
            "applied_ignored_channel_ids": [],
            "applied_updated_at": None,
            "applied_updated_by": None,
            "latest_version": None,
            "latest_edit_channel_id": None,
            "latest_delete_channel_id": None,
            "latest_ignored_channel_ids": None,
            "latest_status": None,
            "latest_failure_reason": None,
            "latest_updated_at": None,
            "latest_updated_by": None,
            "updated_at": _now_iso(),
        }
        state.message_log_rows[gid] = row
    return row


def _dedupe_str_list(items) -> list[str]:
    out: list[str] = []
    seen = set()
    for x in items or []:
        s = str(x or "").strip()
        if s and s not in seen:
            seen.add(s)
            out.append(s)
    return out


def _normalize_ticket_categories_list(raw_cats) -> list[dict]:
    out: list[dict] = []
    seen = set()
    order = 0
    for c in raw_cats or []:
        if not isinstance(c, dict):
            continue
        cid = str(c.get("category_id") or c.get("categoryId") or "").strip()[:64]
        cname = str(c.get("name") or "").strip()[:80]
        if not cid or not cname or cid in seen:
            continue
        seen.add(cid)
        order += 1
        out.append(
            {
                "category_id": cid,
                "name": cname,
                "description": str(c.get("description") or "").strip()[:100],
                "enabled": bool(c.get("enabled", True)),
                "sort_order": order,
            }
        )
    return out


def _ensure_ticket_settings_row_locked(state: _MockSupabaseState, gid: str) -> dict:
    row = state.ticket_settings_rows.get(gid)
    if row is None:
        now_iso = _now_iso()
        row = {
            "guild_id": gid,
            "panel_locale": "zh-TW",
            "panel_title": "",
            "panel_description": "",
            "panel_channel_id": "",
            "open_category_id": "",
            "archive_category_id": "",
            "support_role_ids": [],
            "categories": [],
            "settings_version": 0,
            "settings_updated_at": now_iso,
            "settings_updated_by": "",
            "next_publish_version": 1,
            "publish_version": None,
            "publish_status": None,
            "publish_failure_reason": None,
            "publish_updated_at": None,
            "publish_updated_by": None,
            "published_channel_id": "",
            "published_message_id": "",
            "published_version": None,
            "published_at": None,
            "next_ticket_number": 1,
            "updated_at": now_iso,
        }
        state.ticket_settings_rows[gid] = row
    return row


def _start_mock_supabase_server(expected_key: str) -> tuple[ThreadingHTTPServer, _MockSupabaseState, str]:
    state = _MockSupabaseState(expected_key)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format, *_args):
            return

        def _check_auth(self) -> bool:
            api_key = self.headers.get("apikey", "")
            auth = self.headers.get("Authorization")
            if api_key != state.expected_key:
                self._send_json(401, {"code": "PGRST301", "message": "Invalid API key"})
                return False
            if state.expected_key.lower().startswith("sb_"):
                # Real Supabase Data API rule: opaque `sb_secret_` keys must NOT be sent as `Authorization: Bearer ...`
                if auth is not None:
                    self._send_json(401, {"code": "PGRST301", "message": "JWSError JWSInvalidCompact"})
                    return False
                return True
            if auth != f"Bearer {state.expected_key}":
                self._send_json(401, {"code": "PGRST301", "message": "Invalid Bearer token"})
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
                        snapshot = [dict(row)] if row is not None else []
                    else:
                        snapshot = [dict(r) for r in state.welcome_rows.values()]
                get_hook = state.get_welcome_post_snapshot_hook
                if get_hook is not None:
                    get_hook(parsed.query, snapshot)
                self._send_json(200, snapshot)
                return

            if parsed.path == "/rest/v1/welcome_apply_failures":
                limit = int(qs.get("limit", ["100"])[0])
                with state.lock:
                    rows = list(reversed(state.failure_rows))[:limit]
                self._send_json(200, rows)
                return

            if parsed.path == "/rest/v1/guild_message_log_settings":
                with state.lock:
                    if "guild_id" in qs:
                        expr = qs["guild_id"][0]
                        m = re.match(r"^eq\.(.+)$", expr)
                        gid = unquote(m.group(1)) if m else ""
                        row = state.message_log_rows.get(gid)
                        snapshot = [dict(row)] if row is not None else []
                    else:
                        snapshot = [dict(r) for r in state.message_log_rows.values()]
                self._send_json(200, snapshot)
                return

            if parsed.path == "/rest/v1/guild_ticket_settings":
                with state.lock:
                    if "guild_id" in qs:
                        expr = qs["guild_id"][0]
                        m = re.match(r"^eq\.(.+)$", expr)
                        gid = unquote(m.group(1)) if m else ""
                        row = state.ticket_settings_rows.get(gid)
                        snapshot = [json.loads(json.dumps(row))] if row is not None else []
                    else:
                        snapshot = [json.loads(json.dumps(r)) for r in state.ticket_settings_rows.values()]
                self._send_json(200, snapshot)
                return

            if parsed.path == "/rest/v1/guild_tickets":
                with state.lock:
                    items = [dict(r) for r in state.ticket_rows.values()]
                    if "or" in qs:
                        items = [r for r in items if r["status"] == "Archiving"
                                 or (r["status"] == "Claimed" and not r.get("claim_synced"))]
                    if "id" in qs:
                        m = re.match(r"^eq\.(\d+)$", qs["id"][0])
                        tid = int(m.group(1)) if m else -1
                        items = [r for r in items if int(r["id"]) == tid]
                    if "guild_id" in qs:
                        m = re.match(r"^eq\.(.+)$", qs["guild_id"][0])
                        gid = unquote(m.group(1)) if m else ""
                        items = [r for r in items if r["guild_id"] == gid]
                    if "requester_user_id" in qs:
                        m = re.match(r"^eq\.(.+)$", qs["requester_user_id"][0])
                        uid = unquote(m.group(1)) if m else ""
                        items = [r for r in items if r["requester_user_id"] == uid]
                    if "status" in qs:
                        st_expr = qs["status"][0]
                        m_eq = re.match(r"^eq\.(.+)$", st_expr)
                        m_in = re.match(r"^in\.\((.+)\)$", st_expr)
                        if m_eq:
                            st_val = unquote(m_eq.group(1))
                            items = [r for r in items if r["status"] == st_val]
                        elif m_in:
                            allowed = {s.strip() for s in m_in.group(1).split(",") if s.strip()}
                            items = [r for r in items if r["status"] in allowed]
                    items.sort(key=lambda r: int(r["ticket_number"]), reverse=True)
                    if "limit" in qs:
                        lim = int(qs["limit"][0])
                        items = items[:lim]
                self._send_json(200, items)
                return

            if parsed.path == "/rest/v1/guild_ticket_audit_logs":
                with state.lock:
                    snapshot = [dict(r) for r in reversed(state.ticket_audit_rows)]
                self._send_json(200, snapshot)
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
                hook = state.rpc_pre_hook
                if hook is not None:
                    hook(fn_name, body)
                with state.lock:
                    status_code, resp_payload = self._compute_rpc_locked(fn_name, body)
                post_hook = state.rpc_post_hook
                if post_hook is not None:
                    post_hook(fn_name, body, resp_payload)
                if status_code == 204 or resp_payload is None:
                    self.send_response(status_code)
                    self.end_headers()
                else:
                    self._send_json(status_code, resp_payload)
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

            if parsed.path == "/rest/v1/guild_message_log_settings":
                items = body if isinstance(body, list) else [body]
                with state.lock:
                    for item in items:
                        gid = str(item["guild_id"])
                        state.message_log_rows[gid] = dict(item)
                self.send_response(201)
                self.end_headers()
                return

            self.send_response(404)
            self.end_headers()

        def _compute_rpc_locked(self, fn_name: str, args: dict) -> tuple[int, object]:
            now_iso = _now_iso()

            if fn_name == "set_guild_remove_channel":
                gid = str(args["p_guild_id"]).strip()
                rem_ch = str(args.get("p_remove_channel_id") or "").strip()
                row = _ensure_row_locked(state, gid)
                if row.get("leave_latest_status") == "Pending":
                    return 200, [dict(row)]
                lver = max(
                    int(row.get("leave_next_version") or 1),
                    int(row.get("leave_latest_version") or 0) + 1,
                    int(row.get("leave_applied_version") or 0) + 1,
                )
                enabled = bool(rem_ch)
                row["member_remove_channel"] = rem_ch
                row["remove_channel_version"] = int(row.get("remove_channel_version") or 0) + 1
                row["leave_next_version"] = lver + 1
                row["leave_applied_version"] = lver
                row["leave_applied_enabled"] = enabled
                row["leave_applied_channel_id"] = rem_ch
                row["leave_applied_updated_at"] = now_iso
                row["leave_applied_updated_by"] = "discord-slash"
                row["leave_latest_version"] = lver
                row["leave_latest_enabled"] = enabled
                row["leave_latest_channel_id"] = rem_ch
                row["leave_latest_status"] = "Applied"
                row["leave_latest_failure_reason"] = None
                row["leave_latest_updated_at"] = now_iso
                row["leave_latest_updated_by"] = "discord-slash"
                row["updated_at"] = now_iso
                if state.legacy_remove_rpc_204:
                    return 204, None
                return 200, [dict(row)]

            if fn_name == "save_pending_leave_setting":
                gid = str(args["p_guild_id"]).strip()
                enabled = bool(args.get("p_enabled", False))
                ch = str(args.get("p_channel_id") or "").strip() if enabled else ""
                updated_by = str(args.get("p_updated_by") or "")
                row = _ensure_row_locked(state, gid)
                lver = max(
                    int(row.get("leave_next_version") or 1),
                    int(row.get("leave_latest_version") or 0) + 1,
                    int(row.get("leave_applied_version") or 0) + 1,
                )
                row["leave_next_version"] = lver + 1
                row["leave_latest_version"] = lver
                row["leave_latest_enabled"] = enabled
                row["leave_latest_channel_id"] = ch
                row["leave_latest_status"] = "Pending"
                row["leave_latest_failure_reason"] = None
                row["leave_latest_updated_at"] = now_iso
                row["leave_latest_updated_by"] = updated_by
                row["updated_at"] = now_iso
                return 200, [dict(row)]

            if fn_name == "ack_leave_setting_version":
                gid = str(args["p_guild_id"]).strip()
                ver = int(args["p_version"])
                ok = bool(args.get("p_success", False))
                reason = str(args.get("p_reason") or "").strip()
                row = state.welcome_rows.get(gid)
                if row is None or row.get("leave_latest_version") != ver or row.get("leave_latest_status") != "Pending":
                    return 200, False
                if ok:
                    active_ch = (
                        str(row.get("leave_latest_channel_id") or "").strip()
                        if row.get("leave_latest_enabled")
                        else ""
                    )
                    row["leave_latest_status"] = "Applied"
                    row["leave_latest_failure_reason"] = None
                    row["leave_latest_updated_at"] = now_iso
                    row["leave_applied_version"] = row["leave_latest_version"]
                    row["leave_applied_enabled"] = bool(row.get("leave_latest_enabled"))
                    row["leave_applied_channel_id"] = active_ch
                    row["leave_applied_updated_at"] = now_iso
                    row["leave_applied_updated_by"] = row["leave_latest_updated_by"]
                    row["member_remove_channel"] = active_ch
                    row["remove_channel_version"] = int(row.get("remove_channel_version") or 0) + 1
                    row["updated_at"] = now_iso
                else:
                    row["leave_latest_status"] = "Failed"
                    row["leave_latest_failure_reason"] = reason or "Bot 套用離開通知設定時回報未知錯誤"
                    row["leave_latest_updated_at"] = now_iso
                    row["updated_at"] = now_iso
                return 200, True

            if fn_name == "seed_guild_message_log_if_absent":
                gid = str(args["p_guild_id"]).strip()
                edit_ch = str(args.get("p_edit_channel_id") or "").strip()
                del_ch = str(args.get("p_delete_channel_id") or "").strip()
                ign = _dedupe_str_list(args.get("p_ignored_channel_ids"))
                ver = max(1, int(args.get("p_version") or 1))
                updated_by = str(args.get("p_updated_by") or "bot-seed")
                row = _ensure_msg_log_row_locked(state, gid)
                if row.get("applied_version") is None and row.get("latest_version") is None:
                    row["next_version"] = max(int(row.get("next_version") or 1), ver + 1)
                    row["applied_version"] = ver
                    row["applied_edit_channel_id"] = edit_ch
                    row["applied_delete_channel_id"] = del_ch
                    row["applied_ignored_channel_ids"] = list(ign)
                    row["applied_updated_at"] = now_iso
                    row["applied_updated_by"] = updated_by
                    row["latest_version"] = ver
                    row["latest_edit_channel_id"] = edit_ch
                    row["latest_delete_channel_id"] = del_ch
                    row["latest_ignored_channel_ids"] = list(ign)
                    row["latest_status"] = "Applied"
                    row["latest_failure_reason"] = None
                    row["latest_updated_at"] = now_iso
                    row["latest_updated_by"] = updated_by
                    row["updated_at"] = now_iso
                return 200, [dict(row)]

            if fn_name == "save_pending_message_log_setting":
                gid = str(args["p_guild_id"]).strip()
                edit_ch = str(args.get("p_edit_channel_id") or "").strip()
                del_ch = str(args.get("p_delete_channel_id") or "").strip()
                ign = _dedupe_str_list(args.get("p_ignored_channel_ids"))
                updated_by = str(args.get("p_updated_by") or "")
                row = _ensure_msg_log_row_locked(state, gid)
                ver = max(
                    int(row.get("next_version") or 1),
                    int(row.get("latest_version") or 0) + 1,
                    int(row.get("applied_version") or 0) + 1,
                )
                row["next_version"] = ver + 1
                row["latest_version"] = ver
                row["latest_edit_channel_id"] = edit_ch
                row["latest_delete_channel_id"] = del_ch
                row["latest_ignored_channel_ids"] = list(ign)
                row["latest_status"] = "Pending"
                row["latest_failure_reason"] = None
                row["latest_updated_at"] = now_iso
                row["latest_updated_by"] = updated_by
                row["updated_at"] = now_iso
                return 200, [dict(row)]

            if fn_name == "ack_message_log_setting_version":
                gid = str(args["p_guild_id"]).strip()
                ver = int(args["p_version"])
                ok = bool(args.get("p_success", False))
                reason = str(args.get("p_reason") or "").strip()
                row = state.message_log_rows.get(gid)
                if row is None or row.get("latest_version") != ver or row.get("latest_status") != "Pending":
                    return 200, False
                if ok:
                    row["latest_status"] = "Applied"
                    row["latest_failure_reason"] = None
                    row["latest_updated_at"] = now_iso
                    row["applied_version"] = row["latest_version"]
                    row["applied_edit_channel_id"] = str(row.get("latest_edit_channel_id") or "")
                    row["applied_delete_channel_id"] = str(row.get("latest_delete_channel_id") or "")
                    row["applied_ignored_channel_ids"] = _dedupe_str_list(row.get("latest_ignored_channel_ids"))
                    row["applied_updated_at"] = now_iso
                    row["applied_updated_by"] = row["latest_updated_by"]
                    row["updated_at"] = now_iso
                else:
                    row["latest_status"] = "Failed"
                    row["latest_failure_reason"] = reason or "Bot 套用訊息紀錄設定時回報未知錯誤"
                    row["latest_updated_at"] = now_iso
                    row["updated_at"] = now_iso
                return 200, True

            if fn_name == "apply_slash_message_log_mutation":
                gid = str(args["p_guild_id"]).strip()
                op = str(args.get("p_op") or "").strip().lower()
                ch = str(args.get("p_channel_id") or "").strip()
                row = _ensure_msg_log_row_locked(state, gid)
                if row.get("latest_status") == "Pending":
                    return 200, [dict(row)]
                edit_ch = str(row.get("applied_edit_channel_id") or "")
                del_ch = str(row.get("applied_delete_channel_id") or "")
                ign = _dedupe_str_list(row.get("applied_ignored_channel_ids"))
                if op == "set_edit":
                    edit_ch = ch
                elif op == "set_delete":
                    del_ch = ch
                elif op == "add_ignored":
                    if ch and ch not in ign:
                        ign.append(ch)
                elif op == "remove_ignored":
                    ign = [x for x in ign if x != ch]
                ver = max(
                    int(row.get("next_version") or 1),
                    int(row.get("latest_version") or 0) + 1,
                    int(row.get("applied_version") or 0) + 1,
                )
                row["next_version"] = ver + 1
                row["applied_version"] = ver
                row["applied_edit_channel_id"] = edit_ch
                row["applied_delete_channel_id"] = del_ch
                row["applied_ignored_channel_ids"] = list(ign)
                row["applied_updated_at"] = now_iso
                row["applied_updated_by"] = "discord-slash"
                row["latest_version"] = ver
                row["latest_edit_channel_id"] = edit_ch
                row["latest_delete_channel_id"] = del_ch
                row["latest_ignored_channel_ids"] = list(ign)
                row["latest_status"] = "Applied"
                row["latest_failure_reason"] = None
                row["latest_updated_at"] = now_iso
                row["latest_updated_by"] = "discord-slash"
                row["updated_at"] = now_iso
                return 200, [dict(row)]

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
                return 200, [dict(row)]

            if fn_name == "ack_welcome_setting_version":
                gid = str(args["p_guild_id"]).strip()
                ver = int(args["p_version"])
                ok = bool(args.get("p_success", False))
                reason = str(args.get("p_reason") or "").strip()

                row = state.welcome_rows.get(gid)
                if row is None or row.get("latest_version") != ver or row.get("latest_status") != "Pending":
                    return 200, False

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

                return 200, True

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
                        row["remove_channel_version"] = max(int(row.get("remove_channel_version") or 0), 1)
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
                    row["remove_channel_version"] = max(int(row.get("remove_channel_version") or 0), 1)
                    row["updated_at"] = now_iso

                return 200, [dict(row)]

            if fn_name == "apply_slash_join_channel":
                gid = str(args["p_guild_id"]).strip()
                ch = str(args.get("p_channel_id") or "").strip()
                expected_base = args.get("p_expected_base_version")

                row = _ensure_row_locked(state, gid)
                highest = max(int(row.get("latest_version") or 0), int(row.get("applied_version") or 0))
                if row.get("latest_status") == "Pending" or (
                    expected_base is not None and highest > int(expected_base)
                ):
                    return 200, [dict(row)]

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

                return 200, [dict(row)]

            if fn_name == "save_guild_ticket_settings":
                gid = str(args["p_guild_id"]).strip()
                loc = str(args.get("p_panel_locale") or "zh-TW").strip()
                if loc not in ("zh-TW", "en-US", "ja"):
                    loc = "zh-TW"
                row = _ensure_ticket_settings_row_locked(state, gid)
                row["panel_locale"] = loc
                row["panel_title"] = str(args.get("p_panel_title") or "").strip()[:120]
                row["panel_description"] = str(args.get("p_panel_description") or "").strip()[:2000]
                row["panel_channel_id"] = str(args.get("p_panel_channel_id") or "").strip()
                row["open_category_id"] = str(args.get("p_open_category_id") or "").strip()
                row["archive_category_id"] = str(args.get("p_archive_category_id") or "").strip()
                row["support_role_ids"] = _dedupe_str_list(args.get("p_support_role_ids"))
                row["categories"] = _normalize_ticket_categories_list(args.get("p_categories"))
                row["settings_version"] = int(row.get("settings_version") or 0) + 1
                row["settings_updated_at"] = now_iso
                row["settings_updated_by"] = str(args.get("p_updated_by") or "").strip()
                row["updated_at"] = now_iso
                state.ticket_audit_rows.append(
                    {
                        "occurred_at": now_iso,
                        "guild_id": gid,
                        "ticket_id": None,
                        "ticket_number": None,
                        "action": "settings_saved",
                        "actor_user_id": row["settings_updated_by"],
                        "detail": f"v{row['settings_version']}",
                    }
                )
                return 200, [json.loads(json.dumps(row))]

            if fn_name == "request_ticket_panel_publish":
                gid = str(args["p_guild_id"]).strip()
                row = state.ticket_settings_rows.get(gid)
                if row is None:
                    return 400, {"code": "P0001", "message": "Ticket settings not configured"}
                pver = max(
                    int(row.get("next_publish_version") or 1),
                    int(row.get("publish_version") or 0) + 1,
                    int(row.get("published_version") or 0) + 1,
                )
                row["next_publish_version"] = pver + 1
                row["publish_version"] = pver
                row["publish_status"] = "Pending"
                row["publish_failure_reason"] = None
                row["publish_updated_at"] = now_iso
                row["publish_updated_by"] = str(args.get("p_requested_by") or "").strip()
                row["updated_at"] = now_iso
                return 200, [json.loads(json.dumps(row))]

            if fn_name == "ack_ticket_panel_publish":
                gid = str(args["p_guild_id"]).strip()
                pver = int(args["p_publish_version"])
                ok = bool(args.get("p_success", False))
                row = state.ticket_settings_rows.get(gid)
                if row is None or row.get("publish_version") != pver or row.get("publish_status") != "Pending":
                    return 200, False
                if ok:
                    row["publish_status"] = "Published"
                    row["publish_failure_reason"] = None
                    row["publish_updated_at"] = now_iso
                    row["published_channel_id"] = str(args.get("p_channel_id") or "").strip()
                    row["published_message_id"] = str(args.get("p_message_id") or "").strip()
                    row["published_version"] = pver
                    row["published_at"] = now_iso
                    row["updated_at"] = now_iso
                else:
                    row["publish_status"] = "Failed"
                    row["publish_failure_reason"] = (
                        str(args.get("p_reason") or "").strip() or "Bot 發布工單面板時回報未知錯誤"
                    )
                    row["publish_updated_at"] = now_iso
                    row["updated_at"] = now_iso
                return 200, True

            if fn_name == "begin_guild_ticket_creation":
                gid = str(args["p_guild_id"]).strip()
                uid = str(args["p_requester_user_id"]).strip()
                uname = str(args.get("p_requester_display_name") or "").strip()[:80]
                cid = str(args["p_category_id"]).strip()
                settings_row = state.ticket_settings_rows.get(gid)
                if settings_row is None or not str(settings_row.get("published_message_id") or "").strip():
                    return 200, {"outcome": "not_configured", "ticket": None}

                active_statuses = {"Creating", "Open", "Claimed", "Archiving", "ArchiveFailed"}
                existing = next(
                    (
                        t
                        for t in sorted(state.ticket_rows.values(), key=lambda x: int(x["id"]), reverse=True)
                        if t["guild_id"] == gid and t["requester_user_id"] == uid and t["status"] in active_statuses
                    ),
                    None,
                )
                if existing is not None:
                    outcome = "resume_creating" if existing["status"] == "Creating" else "existing_active"
                    return 200, {"outcome": outcome, "ticket": dict(existing)}

                cat = next(
                    (c for c in (settings_row.get("categories") or []) if c.get("category_id") == cid),
                    None,
                )
                if cat is None or not bool(cat.get("enabled", False)):
                    return 200, {"outcome": "category_disabled", "ticket": None}

                tnum = max(1, int(settings_row.get("next_ticket_number") or 1))
                settings_row["next_ticket_number"] = tnum + 1
                settings_row["updated_at"] = now_iso
                tid = state.next_ticket_row_id
                state.next_ticket_row_id += 1
                new_t = {
                    "id": tid,
                    "guild_id": gid,
                    "ticket_number": tnum,
                    "requester_user_id": uid,
                    "requester_display_name": uname,
                    "category_id": cid,
                    "category_name": str(cat.get("name") or cid),
                    "status": "Creating",
                    "channel_id": "",
                    "control_message_id": "",
                    "channel_exists": True,
                    "claimed_by_user_id": None,
                    "claimed_by_display_name": None,
                    "claimed_at": None,
                    "closed_by_user_id": None,
                    "closed_by_display_name": None,
                    "closed_at": None,
                    "last_error": None,
                    "created_at": now_iso,
                    "updated_at": now_iso,
                }
                state.ticket_rows[tid] = new_t
                state.ticket_audit_rows.append(
                    {
                        "occurred_at": now_iso,
                        "guild_id": gid,
                        "ticket_id": tid,
                        "ticket_number": tnum,
                        "action": "ticket_creating",
                        "actor_user_id": uid,
                        "detail": new_t["category_name"],
                    }
                )
                return 200, {"outcome": "created", "ticket": dict(new_t)}

            if fn_name == "complete_guild_ticket_creation":
                gid = str(args["p_guild_id"]).strip()
                tid = int(args["p_ticket_id"])
                ok = bool(args.get("p_success", False))
                ch = str(args.get("p_channel_id") or "").strip()
                msg = str(args.get("p_control_message_id") or "").strip()
                err = str(args.get("p_error") or "").strip() or "建立工單頻道失敗"
                t = state.ticket_rows.get(tid)
                if t is None or t["guild_id"] != gid:
                    return 200, {"outcome": "not_found", "ticket": None}
                if t["status"] != "Creating":
                    return 200, {"outcome": "opened" if t["status"] == "Open" else "invalid_status", "ticket": dict(t)}
                if ok:
                    if t["status"] == "Creating":
                        t["status"] = "Open"
                    if ch:
                        t["channel_id"] = ch
                    if msg:
                        t["control_message_id"] = msg
                    t["channel_exists"] = True
                    t["last_error"] = None
                    t["updated_at"] = now_iso
                    return 200, {"outcome": "opened", "ticket": dict(t)}
                if args.get("p_retryable") or ch or t["channel_id"]:
                    t["status"] = "Creating"
                    if ch:
                        t["channel_id"] = ch
                    t["last_error"] = err
                    t["updated_at"] = now_iso
                    return 200, {"outcome": "partial_failed", "ticket": dict(t)}
                t["status"] = "CreateFailed"
                t["channel_exists"] = False
                t["last_error"] = err
                t["updated_at"] = now_iso
                return 200, {"outcome": "failed", "ticket": dict(t)}

            if fn_name == "claim_guild_ticket":
                gid = str(args["p_guild_id"]).strip()
                tid = int(args["p_ticket_id"])
                suid = str(args["p_staff_user_id"]).strip()
                sname = str(args.get("p_staff_display_name") or "").strip()[:80]
                t = state.ticket_rows.get(tid)
                if t is None or t["guild_id"] != gid:
                    return 200, {"outcome": "not_found", "ticket": None}
                if t["status"] == "Closed":
                    return 200, {"outcome": "already_closed", "ticket": dict(t)}
                if t["status"] == "Claimed" or t.get("claimed_by_user_id"):
                    return 200, {"outcome": "already_claimed", "ticket": dict(t)}
                if t["status"] != "Open":
                    return 200, {"outcome": "invalid_status", "ticket": dict(t)}
                t["status"] = "Claimed"
                t["claimed_by_user_id"] = suid
                t["claimed_by_display_name"] = sname
                t["claimed_at"] = now_iso
                t["last_error"] = None
                t["updated_at"] = now_iso
                state.ticket_audit_rows.append(
                    {
                        "occurred_at": now_iso,
                        "guild_id": gid,
                        "ticket_id": tid,
                        "ticket_number": t["ticket_number"],
                        "action": "ticket_claimed",
                        "actor_user_id": suid,
                        "detail": None,
                    }
                )
                return 200, {"outcome": "claimed", "ticket": dict(t)}

            if fn_name == "confirm_ticket_claim_sync":
                t = state.ticket_rows.get(int(args["p_ticket_id"]))
                if (not t or t["guild_id"] != args["p_guild_id"] or t["status"] != "Claimed"
                        or t["claimed_by_user_id"] != args["p_staff_user_id"]):
                    return 200, {"confirmed": False}
                t["claim_synced"] = True
                return 200, {"confirmed": True}

            if fn_name == "begin_guild_ticket_archive":
                gid = str(args["p_guild_id"]).strip()
                tid = int(args["p_ticket_id"])
                suid = str(args["p_staff_user_id"]).strip()
                t = state.ticket_rows.get(tid)
                if t is None or t["guild_id"] != gid:
                    return 200, {"outcome": "not_found", "ticket": None}
                if t["status"] == "Closed":
                    return 200, {"outcome": "already_closed", "ticket": dict(t)}
                if t["status"] == "Archiving":
                    return 200, {"outcome": "in_progress", "ticket": dict(t)}
                if t["status"] not in ("Open", "Claimed", "ArchiveFailed"):
                    return 200, {"outcome": "invalid_status", "ticket": dict(t)}
                t["status"] = "Archiving"
                t["archive_actor_id"] = suid
                t["updated_at"] = now_iso
                state.ticket_audit_rows.append(
                    {
                        "occurred_at": now_iso,
                        "guild_id": gid,
                        "ticket_id": tid,
                        "ticket_number": t["ticket_number"],
                        "action": "ticket_archive_started",
                        "actor_user_id": suid,
                        "detail": None,
                    }
                )
                return 200, {"outcome": "started", "ticket": dict(t)}

            if fn_name == "complete_guild_ticket_archive":
                gid = str(args["p_guild_id"]).strip()
                tid = int(args["p_ticket_id"])
                ok = bool(args.get("p_success", False))
                suid = str(args.get("p_staff_user_id") or "").strip()
                sname = str(args.get("p_staff_display_name") or "").strip()[:80]
                ch_exists = bool(args.get("p_channel_exists", True))
                err = str(args.get("p_error") or "").strip() or "封存 Discord 操作失敗"
                t = state.ticket_rows.get(tid)
                if t is None or t["guild_id"] != gid:
                    return 200, {"outcome": "not_found", "ticket": None}
                if ok:
                    t["status"] = "Closed"
                    t["closed_by_user_id"] = suid
                    t["closed_by_display_name"] = sname
                    t["closed_at"] = now_iso
                    t["channel_exists"] = ch_exists
                    t["last_error"] = None
                    t["updated_at"] = now_iso
                    state.ticket_audit_rows.append(
                        {
                            "occurred_at": now_iso,
                            "guild_id": gid,
                            "ticket_id": tid,
                            "ticket_number": t["ticket_number"],
                            "action": "ticket_closed",
                            "actor_user_id": suid,
                            "detail": None,
                        }
                    )
                    return 200, {"outcome": "closed", "ticket": dict(t)}
                t["status"] = "ArchiveFailed"
                t["channel_exists"] = ch_exists
                t["last_error"] = err
                t["updated_at"] = now_iso
                state.ticket_audit_rows.append(
                    {
                        "occurred_at": now_iso,
                        "guild_id": gid,
                        "ticket_id": tid,
                        "ticket_number": t["ticket_number"],
                        "action": "ticket_archive_failed",
                        "actor_user_id": suid,
                        "detail": err,
                    }
                )
                return 200, {"outcome": "failed", "ticket": dict(t)}

            if fn_name == "sync_guild_ticket_channel_presence":
                gid = str(args["p_guild_id"]).strip()
                live_set = set(_dedupe_str_list(args.get("p_live_channel_ids")))
                changed = 0
                for t in state.ticket_rows.values():
                    if t["guild_id"] == gid and t["channel_id"]:
                        ex = t["channel_id"] in live_set
                        if t["channel_exists"] != ex:
                            t["channel_exists"] = ex
                            t["updated_at"] = now_iso
                            changed += 1
                return 200, changed

            return 404, None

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
            store.hydrate_from_supabase()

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
                    defer=AsyncMock(),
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

    async def test_concurrent_two_guilds_and_portal_sync_shared_store_no_overwrite(self):
        """
        Regression test for concurrent updates sharing a single `WelcomeStore` across
        `/set_join_ch`, `/set_remove_ch`, and `PortalSync`:
          - Guild A (1001) starts `/set_join_ch` (1102) and blocks mid-flight inside Supabase RPC.
          - While Guild A's RPC is suspended mid-flight:
            * Guild B (2002) executes `/set_join_ch` (2202) and `/set_remove_ch` (2299).
            * `PortalSync` applies a directive on Guild C (3003 -> 3302, v4).
            * Guild A (1001) also executes `/set_remove_ch` (1199).
          - Guild A's `/set_join_ch` finishes LAST.
          - Verifies NO concurrent update was overwritten in memory, on local JSON disk, or in Supabase.
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
        for gid, ch_id in (("1001", "1101"), ("2002", "2201"), ("3003", "3301")):
            sb_client.seed_guild_welcome_if_absent_atomic(
                guild_id=gid,
                enabled=True,
                channel_id=ch_id,
                remove_channel_id="",
                welcome_message=f"Init {gid} {{user}}!",
                version=1,
                updated_by="init",
            )

        guild_a_rpc_entered = threading.Event()
        release_guild_a_rpc = threading.Event()

        def rpc_hook(fn_name: str, body: dict) -> None:
            if fn_name == "apply_slash_join_channel" and str(body.get("p_guild_id")) == "1001":
                guild_a_rpc_entered.set()
                if not release_guild_a_rpc.wait(timeout=10.0):
                    raise RuntimeError("Timed out waiting to release Guild A RPC")

        self.db_state.rpc_pre_hook = rpc_hook
        try:
            with tempfile.TemporaryDirectory() as tmp_dir:
                welcome_path = os.path.join(tmp_dir, "member_welcome.json")
                shared_store = WelcomeStore(welcome_path, supabase_client=sb_client)
                shared_store.hydrate_from_supabase()

                guild_a = FakeGuild(1001, "Alpha", [FakeTextChannel(1101, "a1"), FakeTextChannel(1102, "a2")])
                guild_b = FakeGuild(2002, "Beta", [FakeTextChannel(2201, "b1"), FakeTextChannel(2202, "b2")])
                guild_c = FakeGuild(3003, "Gamma", [FakeTextChannel(3301, "c1"), FakeTextChannel(3302, "c2")])
                bot = FakeBot([guild_a, guild_b, guild_c])

                member_cog = Member(bot, store=shared_store)
                sync_cog = PortalSync(bot, store=shared_store, portal_api_url="http://127.0.0.1:9", shared_secret="aaaaaaaaaaaa")

                def make_overwrite_inter(target_guild: FakeGuild, msg_id: int):
                    holder = {}
                    done_flag = False

                    async def send_prompt(text, view=None):
                        nonlocal done_flag
                        done_flag = True
                        holder["view"] = view

                    followup = AsyncMock()
                    author = SimpleNamespace(id=77)
                    inter = SimpleNamespace(
                        guild=target_guild,
                        author=author,
                        response=SimpleNamespace(
                            is_done=lambda: done_flag,
                            defer=AsyncMock(),
                            send_message=AsyncMock(side_effect=send_prompt),
                        ),
                        original_response=AsyncMock(return_value=SimpleNamespace(id=msg_id)),
                        followup=SimpleNamespace(send=followup),
                    )
                    return inter, holder, followup

                def make_first_time_inter(target_guild: FakeGuild):
                    done_flag = False

                    async def do_defer():
                        nonlocal done_flag
                        done_flag = True

                    followup = AsyncMock()
                    inter = SimpleNamespace(
                        guild=target_guild,
                        author=SimpleNamespace(id=77),
                        response=SimpleNamespace(
                            is_done=lambda: done_flag,
                            defer=AsyncMock(side_effect=do_defer),
                            send_message=AsyncMock(),
                        ),
                        followup=SimpleNamespace(send=followup),
                    )
                    return inter, followup

                inter_a_join, holder_a, followup_a_join = make_overwrite_inter(guild_a, 101)
                inter_b_join, holder_b, followup_b_join = make_overwrite_inter(guild_b, 202)
                inter_b_rem, followup_b_rem = make_first_time_inter(guild_b)
                inter_a_rem, followup_a_rem = make_first_time_inter(guild_a)

                async def auto_confirm_wait_for(_event, check=None):
                    for h, mid in ((holder_a, 101), (holder_b, 202)):
                        view = h.get("view")
                        if view is not None and view.value is None:
                            view.value = True
                            if check is not None:
                                check(SimpleNamespace(message=SimpleNamespace(id=mid), author=SimpleNamespace(id=77)))

                bot.wait_for = auto_confirm_wait_for

                # 1. Start Guild A `/set_join_ch` -> enters Supabase RPC and blocks
                task_a_join = asyncio.create_task(
                    member_cog.set_join_ch.callback(member_cog, inter_a_join, channel_id=1102)
                )
                entered = await asyncio.to_thread(guild_a_rpc_entered.wait, 5.0)
                self.assertTrue(entered, "Guild A RPC did not enter barrier")

                # 2. Concurrently execute Guild B `/set_join_ch` + `/set_remove_ch`, Guild A `/set_remove_ch`,
                #    and `PortalSync.apply_directive_locally` on Guild C while Guild A is suspended mid-RPC!
                await asyncio.gather(
                    member_cog.set_join_ch.callback(member_cog, inter_b_join, channel_id=2202),
                    member_cog.set_remove_ch.callback(member_cog, inter_b_rem, channel_id=2299),
                    member_cog.set_remove_ch.callback(member_cog, inter_a_rem, channel_id=1199),
                )
                ack_c = sync_cog.apply_directive_locally(
                    {
                        "guildId": "3003",
                        "version": 4,
                        "enabled": True,
                        "channelId": "3302",
                        "welcomeMessage": "PortalSync Gamma {user}!",
                    }
                )
                self.assertTrue(ack_c["success"])

                # 3. Release Guild A so its `/set_join_ch` finishes LAST
                release_guild_a_rpc.set()
                await task_a_join

                followup_a_join.assert_awaited_once_with("設置成功")
                followup_b_join.assert_awaited_once_with("設置成功")
                followup_b_rem.assert_awaited_once_with("設置成功")
                followup_a_rem.assert_awaited_once_with("設置成功")

                # 4. Verify in-memory store preserved ALL concurrent updates across Guilds A, B, and C!
                cfg_a = shared_store.get_guild_config("1001")
                cfg_b = shared_store.get_guild_config("2002")
                cfg_c = shared_store.get_guild_config("3003")

                self.assertEqual(cfg_a.channel_id, "1102")
                self.assertEqual(cfg_a.remove_channel_id, "1199")
                self.assertEqual(cfg_b.channel_id, "2202")
                self.assertEqual(cfg_b.remove_channel_id, "2299")
                self.assertEqual(cfg_c.channel_id, "3302")
                self.assertEqual(cfg_c.welcome_message, "PortalSync Gamma {user}!")
                self.assertEqual(cfg_c.applied_version, 4)

                # 5. Verify on-disk JSON file ALSO has all three guilds intact!
                with open(welcome_path, "r", encoding="utf-8") as f:
                    disk = json.load(f)
                self.assertEqual(disk["1001"]["member_join_channel"], "1102")
                self.assertEqual(disk["1001"]["member_remove_channel"], "1199")
                self.assertEqual(disk["2002"]["member_join_channel"], "2202")
                self.assertEqual(disk["2002"]["member_remove_channel"], "2299")
                self.assertEqual(disk["3003"]["member_join_channel"], "3302")
                self.assertEqual(disk["3003"]["applied_version"], 4)
        finally:
            release_guild_a_rpc.set()
            self.db_state.rpc_pre_hook = None

    async def test_first_time_set_channel_defers_before_slow_supabase_and_replies_actual_result(self):
        """
        Regression test for first-time channel setup against slow Supabase responses:
          1) First-time `/set_join_ch` (slow success): confirms interaction via `defer()` BEFORE
             Supabase completes, waits for slow response, then replies "設置成功" via `followup.send`.
          2) First-time `/set_join_ch` (slow rejection due to existing Pending Web version): confirms
             interaction via `defer()` BEFORE Supabase completes, then replies actual rejected ("未套用")
             result via `followup.send` without saving rejected channel locally.
          3) First-time `/set_remove_ch` (slow response): confirms via `defer()` first, then replies
             actual result via `followup.send`.
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)

        # Pre-seed Guild 5005 with ONLY a Pending v1 Web setting (no active applied_channel_id yet!)
        status, _ = sb_client._request(
            "POST",
            "/rest/v1/rpc/save_pending_welcome_setting",
            body=json.dumps(
                {
                    "p_guild_id": "5005",
                    "p_enabled": True,
                    "p_channel_id": "5509",
                    "p_welcome_message": "Pending first-time {user}!",
                    "p_updated_by": "web-admin",
                },
                ensure_ascii=False,
            ),
            extra_headers={"Content-Type": "application/json"},
        )
        self.assertEqual(status, 200)

        rpc_entered = threading.Event()
        release_rpc = threading.Event()

        def slow_rpc_hook(_fn_name: str, _body: dict) -> None:
            rpc_entered.set()
            if not release_rpc.wait(timeout=10.0):
                raise RuntimeError("Timed out waiting on slow Supabase RPC barrier")

        self.db_state.rpc_pre_hook = slow_rpc_hook
        try:
            with tempfile.TemporaryDirectory() as tmp_dir:
                welcome_path = os.path.join(tmp_dir, "member_welcome.json")
                # Start with a COLD unhydrated WelcomeStore to verify even cold hydration defers first!
                store = WelcomeStore(welcome_path, supabase_client=sb_client)

                guild_4004 = FakeGuild(4004, "Delta", [FakeTextChannel(4401, "delta-welcome")])
                guild_5005 = FakeGuild(5005, "Epsilon", [FakeTextChannel(5501, "eps-attempt"), FakeTextChannel(5509, "eps-pending")])
                bot = FakeBot([guild_4004, guild_5005])
                member_cog = Member(bot, store=store)

                def build_inter(g: FakeGuild):
                    done = False

                    async def do_defer():
                        nonlocal done
                        done = True

                    defer_mock = AsyncMock(side_effect=do_defer)
                    send_msg_mock = AsyncMock()
                    followup_mock = AsyncMock()
                    inter = SimpleNamespace(
                        guild=g,
                        author=SimpleNamespace(id=99),
                        response=SimpleNamespace(
                            is_done=lambda: done,
                            defer=defer_mock,
                            send_message=send_msg_mock,
                        ),
                        followup=SimpleNamespace(send=followup_mock),
                    )
                    return inter, defer_mock, send_msg_mock, followup_mock

                # Case 1: First-time `/set_join_ch` on Guild 4004 (slow success)
                inter1, defer1, send1, followup1 = build_inter(guild_4004)
                task1 = asyncio.create_task(member_cog.set_join_ch.callback(member_cog, inter1, channel_id=4401))
                self.assertTrue(await asyncio.to_thread(rpc_entered.wait, 5.0))

                # While Supabase RPC is STILL blocked and slow: Discord MUST already have received `defer()`!
                defer1.assert_awaited_once()
                send1.assert_not_awaited()
                followup1.assert_not_awaited()

                await asyncio.sleep(0.15)  # Simulate additional slow Supabase latency
                release_rpc.set()
                await task1

                followup1.assert_awaited_once_with("設置成功")
                send1.assert_not_awaited()
                self.assertEqual(store.get_guild_config("4004").channel_id, "4401")

                # Case 2: First-time `/set_join_ch` on Guild 5005 (warm store, slow rejection due to Pending v1)
                rpc_entered.clear()
                release_rpc.clear()
                inter2, defer2, send2, followup2 = build_inter(guild_5005)
                task2 = asyncio.create_task(member_cog.set_join_ch.callback(member_cog, inter2, channel_id=5501))
                self.assertTrue(await asyncio.to_thread(rpc_entered.wait, 5.0))

                defer2.assert_awaited_once()
                followup2.assert_not_awaited()

                await asyncio.sleep(0.15)
                release_rpc.set()
                await task2

                followup2.assert_awaited_once()
                reject_reply = followup2.await_args.args[0]
                self.assertIn("未套用", reject_reply)
                self.assertNotIn("設置成功", reject_reply)
                send2.assert_not_awaited()
                cfg_5005 = store.get_guild_config("5005")
                self.assertTrue(cfg_5005 is None or cfg_5005.channel_id == "")

                # Case 3: First-time `/set_remove_ch` on Guild 4004 (slow response)
                rpc_entered.clear()
                release_rpc.clear()
                inter3, defer3, send3, followup3 = build_inter(guild_4004)
                task3 = asyncio.create_task(member_cog.set_remove_ch.callback(member_cog, inter3, channel_id=4499))
                self.assertTrue(await asyncio.to_thread(rpc_entered.wait, 5.0))

                defer3.assert_awaited_once()
                followup3.assert_not_awaited()

                await asyncio.sleep(0.15)
                release_rpc.set()
                await task3

                followup3.assert_awaited_once_with("設置成功")
                send3.assert_not_awaited()
                self.assertEqual(store.get_guild_config("4004").remove_channel_id, "4499")
        finally:
            release_rpc.set()
            self.db_state.rpc_pre_hook = None

    async def test_delayed_hydrate_from_supabase_does_not_overwrite_newer_set_remove_ch(self):
        """
        Regression test with controllable read-return timing for `hydrate_from_supabase()` vs `/set_remove_ch`:
          1) `hydrate_from_supabase()` snapshots an older `member_remove_channel` ("1108") from Supabase
             (alongside a newer `applied_version = 2` welcome update so `hydrate_from_supabase()` MUST
             merge and write `merged` to the on-disk JSON file when it returns), then pauses before returning.
          2) While that read is still in flight, `/set_remove_ch` succeeds and updates Guild 1001's leave
             channel to "1199".
          3) The delayed `hydrate_from_supabase()` read returns last and writes its merged JSON to disk.
          4) Verifies BOTH the in-memory cache (`WelcomeStore`) and the on-disk JSON file retain the new
             leave channel "1199" (while still adopting `applied_version = 2`), and also verifies the
             cold-start race variant.
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
        sb_client.seed_guild_welcome_if_absent_atomic(
            guild_id="1001",
            enabled=True,
            channel_id="1101",
            remove_channel_id="1108",
            welcome_message="Initial v1 {user}!",
            version=1,
            updated_by="init",
        )

        with tempfile.TemporaryDirectory() as tmp_dir:
            # --- Case 1: Warm store where delayed `hydrate_from_supabase()` writes merged v2 JSON to disk ---
            welcome_path = os.path.join(tmp_dir, "member_welcome.json")
            store = WelcomeStore(welcome_path, supabase_client=sb_client)
            self.assertTrue(store.hydrate_from_supabase())
            self.assertEqual(store.get_guild_config("1001").remove_channel_id, "1108")
            self.assertEqual(store.get_guild_config("1001").applied_version, 1)

            # Advance Supabase welcome config to Applied v2 while keeping old remove_channel "1108" in DB
            # so the upcoming `hydrate_from_supabase()` will detect `changed == True` and write JSON to disk!
            status_save, _ = sb_client._request(
                "POST",
                "/rest/v1/rpc/save_pending_welcome_setting",
                body=json.dumps(
                    {
                        "p_guild_id": "1001",
                        "p_enabled": True,
                        "p_channel_id": "1102",
                        "p_welcome_message": "Hydrated v2 {user}!",
                        "p_updated_by": "web-admin",
                    },
                    ensure_ascii=False,
                ),
                extra_headers={"Content-Type": "application/json"},
            )
            self.assertEqual(status_save, 200)
            status_ack, _ = sb_client._request(
                "POST",
                "/rest/v1/rpc/ack_welcome_setting_version",
                body=json.dumps({"p_guild_id": "1001", "p_version": 2, "p_success": True}),
                extra_headers={"Content-Type": "application/json"},
            )
            self.assertEqual(status_ack, 200)

            stale_read_captured = threading.Event()
            release_stale_read = threading.Event()
            hook_armed = True
            captured_snapshots: list[list[dict]] = []

            def controllable_get_hook(_query: str, snapshot: list[dict]) -> None:
                nonlocal hook_armed
                if not hook_armed:
                    return
                hook_armed = False
                captured_snapshots.append(snapshot)
                stale_read_captured.set()
                if not release_stale_read.wait(timeout=10.0):
                    raise RuntimeError("Timed out waiting to release delayed hydrate_from_supabase GET")

            self.db_state.get_welcome_post_snapshot_hook = controllable_get_hook
            try:
                # t1: Start `hydrate_from_supabase()` and pause AFTER it captures old remove_channel "1108"
                hydrate_task = asyncio.create_task(asyncio.to_thread(store.hydrate_from_supabase))
                self.assertTrue(await asyncio.to_thread(stale_read_captured.wait, 5.0))
                self.assertEqual(len(captured_snapshots), 1)
                self.assertEqual(captured_snapshots[0][0]["member_remove_channel"], "1108")
                self.assertEqual(captured_snapshots[0][0]["applied_version"], 2)

                # t2: `/set_remove_ch` executes and succeeds with new channel 1199 while old GET is still in flight
                ch_1101 = FakeTextChannel(1101, "join-v1", can_send=True)
                ch_1102 = FakeTextChannel(1102, "join-v2", can_send=True)
                ch_1108 = FakeTextChannel(1108, "leave-old", can_send=True)
                ch_1199 = FakeTextChannel(1199, "leave-new", can_send=True)
                guild = FakeGuild(1001, "Alpha", [ch_1101, ch_1102, ch_1108, ch_1199])
                bot = FakeBot([guild])
                member_cog = Member(bot, store=store)

                prompt_holder = {}
                done_flag = False
                author = SimpleNamespace(id=88)

                async def fake_send_prompt(text, view=None):
                    nonlocal done_flag
                    done_flag = True
                    prompt_holder["view"] = view

                async def fake_wait_for(_event, check=None):
                    view = prompt_holder["view"]
                    view.value = True
                    if check is not None:
                        check(SimpleNamespace(message=SimpleNamespace(id=501), author=author))

                bot.wait_for = fake_wait_for
                followup_mock = AsyncMock()
                inter = SimpleNamespace(
                    guild=guild,
                    author=author,
                    response=SimpleNamespace(
                        is_done=lambda: done_flag,
                        defer=AsyncMock(),
                        send_message=AsyncMock(side_effect=fake_send_prompt),
                    ),
                    original_response=AsyncMock(return_value=SimpleNamespace(id=501)),
                    followup=SimpleNamespace(send=followup_mock),
                )

                await member_cog.set_remove_ch.callback(member_cog, inter, channel_id=1199)
                followup_mock.assert_awaited_once_with("設置成功")
                self.assertEqual(sb_client.fetch_guild_row("1001")["member_remove_channel"], "1199")

                # t3: Allow the delayed `hydrate_from_supabase()` (carrying stale "1108" + new v2) to return & merge
                release_stale_read.set()
                self.assertTrue(await hydrate_task)

                # Assert BOTH cache and on-disk JSON kept new leave channel "1199" AND merged v2 welcome!
                cfg_after = store.get_guild_config("1001")
                self.assertIsNotNone(cfg_after)
                self.assertEqual(cfg_after.remove_channel_id, "1199")
                self.assertEqual(cfg_after.channel_id, "1102")
                self.assertEqual(cfg_after.applied_version, 2)
                self.assertEqual(cfg_after.welcome_message, "Hydrated v2 {user}!")

                with open(welcome_path, "r", encoding="utf-8") as f:
                    disk_after = json.load(f)
                self.assertEqual(disk_after["1001"]["member_remove_channel"], "1199")
                self.assertEqual(disk_after["1001"]["member_join_channel"], "1102")
                self.assertEqual(disk_after["1001"]["applied_version"], 2)

                await member_cog.on_member_remove(SimpleNamespace(id=3101, guild=guild))
                await member_cog.on_member_join(SimpleNamespace(id=3101, guild=guild))
                self.assertEqual(ch_1108.sent_messages, [])
                self.assertEqual(ch_1199.sent_messages, ["Bye <@3101>!"])
                self.assertEqual(ch_1102.sent_messages, ["Hydrated v2 <@3101>!"])

                # --- Case 2: Cold unhydrated store startup race (`hydrate_from_supabase()` vs `/set_remove_ch`) ---
                cold_welcome_path = os.path.join(tmp_dir, "cold_member_welcome.json")
                cold_store = WelcomeStore(cold_welcome_path, supabase_client=sb_client)

                stale_read_captured.clear()
                release_stale_read.clear()
                captured_snapshots.clear()
                hook_armed = True

                cold_hydrate_task = asyncio.create_task(asyncio.to_thread(cold_store.hydrate_from_supabase))
                self.assertTrue(await asyncio.to_thread(stale_read_captured.wait, 5.0))
                self.assertEqual(captured_snapshots[0][0]["member_remove_channel"], "1199")

                # Update via `/set_remove_ch` on cold store to a brand-new leave channel 1205 while cold hydrate is paused
                ch_1205 = FakeTextChannel(1205, "leave-cold-new", can_send=True)
                guild_cold = FakeGuild(1001, "Alpha", [ch_1102, ch_1199, ch_1205])
                bot_cold = FakeBot([guild_cold])
                member_cog_cold = Member(bot_cold, store=cold_store)

                cold_prompt_holder = {}
                cold_done = False

                async def cold_defer():
                    nonlocal cold_done
                    cold_done = True

                async def cold_followup_send(text, view=None, wait=False):
                    if view is not None:
                        cold_prompt_holder["view"] = view
                        return SimpleNamespace(id=601)
                    cold_prompt_holder["final_reply"] = text
                    return None

                async def cold_wait_for(_event, check=None):
                    view = cold_prompt_holder["view"]
                    view.value = True
                    if check is not None:
                        check(SimpleNamespace(message=SimpleNamespace(id=601), author=author))

                bot_cold.wait_for = cold_wait_for
                inter_cold = SimpleNamespace(
                    guild=guild_cold,
                    author=author,
                    response=SimpleNamespace(
                        is_done=lambda: cold_done,
                        defer=AsyncMock(side_effect=cold_defer),
                        send_message=AsyncMock(),
                    ),
                    original_response=AsyncMock(return_value=SimpleNamespace(id=601)),
                    followup=SimpleNamespace(send=AsyncMock(side_effect=cold_followup_send)),
                )

                await member_cog_cold.set_remove_ch.callback(member_cog_cold, inter_cold, channel_id=1205)
                self.assertEqual(cold_prompt_holder.get("final_reply"), "設置成功")

                release_stale_read.set()
                self.assertTrue(await cold_hydrate_task)

                self.assertEqual(cold_store.get_guild_config("1001").remove_channel_id, "1205")
                with open(cold_welcome_path, "r", encoding="utf-8") as f:
                    cold_disk = json.load(f)
                self.assertEqual(cold_disk["1001"]["member_remove_channel"], "1205")
            finally:
                release_stale_read.set()
                self.db_state.get_welcome_post_snapshot_hook = None

    async def test_same_guild_two_set_remove_ch_out_of_order_responses_keep_second_value(self):
        """
        Regression test for two concurrent `/set_remove_ch` calls on the SAME guild returning out of order:
          1) First `/set_remove_ch` (channel 1150) writes "1150" to Supabase DB FIRST, and its HTTP response
             is held before returning to the Bot.
          2) Second `/set_remove_ch` (channel 1199) runs on the same guild, writes "1199" to Supabase DB,
             receives its response, updates local cache + JSON, and completes.
          3) First `/set_remove_ch`'s delayed response ("1150") is then released and finishes.
          4) Verifies Supabase DB, in-memory `WelcomeStore` cache, on-disk JSON file, and live
             `on_member_remove` delivery ALL retain the second value ("1199"), both for the versioned RPC
             response and for the legacy 204/void RPC fallback.
        """
        sb_client = SupabaseWelcomeClient(self.supabase_url, self.supabase_key)
        sb_client.seed_guild_welcome_if_absent_atomic(
            guild_id="1001",
            enabled=True,
            channel_id="1101",
            remove_channel_id="1108",
            welcome_message="Welcome {user}!",
            version=1,
            updated_by="init",
        )

        with tempfile.TemporaryDirectory() as tmp_dir:
            for legacy_204, first_ch, second_ch, file_name in (
                (False, 1150, 1199, "member_welcome_v200.json"),
                (True, 1250, 1299, "member_welcome_v204.json"),
            ):
                self.db_state.legacy_remove_rpc_204 = legacy_204
                welcome_path = os.path.join(tmp_dir, file_name)
                store = WelcomeStore(welcome_path, supabase_client=sb_client)
                self.assertTrue(store.hydrate_from_supabase())

                ch_join = FakeTextChannel(1101, "join-ch", can_send=True)
                ch_first = FakeTextChannel(first_ch, "leave-first", can_send=True)
                ch_second = FakeTextChannel(second_ch, "leave-second", can_send=True)
                guild = FakeGuild(1001, "Alpha", [ch_join, ch_first, ch_second])
                bot = FakeBot([guild])
                member_cog = Member(bot, store=store)

                first_written_to_db = threading.Event()
                release_first_response = threading.Event()

                def post_rpc_hook(fn_name: str, body: dict, _resp_payload: object) -> None:
                    if (
                        fn_name == "set_guild_remove_channel"
                        and str(body.get("p_guild_id")) == "1001"
                        and str(body.get("p_remove_channel_id")) == str(first_ch)
                    ):
                        first_written_to_db.set()
                        if not release_first_response.wait(timeout=10.0):
                            raise RuntimeError("Timed out waiting to release first /set_remove_ch response")

                def make_overwrite_inter(msg_id: int, author_id: int, holders: dict):
                    done = False

                    async def send_prompt(text, view=None):
                        nonlocal done
                        done = True
                        holders[msg_id] = view

                    followup = AsyncMock()
                    author = SimpleNamespace(id=author_id)
                    inter = SimpleNamespace(
                        guild=guild,
                        author=author,
                        response=SimpleNamespace(
                            is_done=lambda: done,
                            defer=AsyncMock(),
                            send_message=AsyncMock(side_effect=send_prompt),
                        ),
                        original_response=AsyncMock(return_value=SimpleNamespace(id=msg_id)),
                        followup=SimpleNamespace(send=followup),
                    )
                    return inter, followup

                holders = {}
                inter1, followup1 = make_overwrite_inter(701, 41, holders)
                inter2, followup2 = make_overwrite_inter(702, 42, holders)

                async def auto_yes_wait_for(_event, check=None):
                    for mid, author_id in ((701, 41), (702, 42)):
                        view = holders.get(mid)
                        if view is not None and view.value is None:
                            view.value = True
                            if check is not None:
                                check(SimpleNamespace(message=SimpleNamespace(id=mid), author=SimpleNamespace(id=author_id)))

                bot.wait_for = auto_yes_wait_for
                self.db_state.rpc_post_hook = post_rpc_hook
                try:
                    # 1) Launch first `/set_remove_ch` -> writes `first_ch` to DB first, then holds its HTTP response
                    task1 = asyncio.create_task(
                        member_cog.set_remove_ch.callback(member_cog, inter1, channel_id=first_ch)
                    )
                    self.assertTrue(await asyncio.to_thread(first_written_to_db.wait, 5.0))
                    with self.db_state.lock:
                        self.assertEqual(
                            self.db_state.welcome_rows["1001"]["member_remove_channel"],
                            str(first_ch),
                        )

                    # 2) Execute second `/set_remove_ch` (`second_ch`) to completion BEFORE releasing first response
                    await member_cog.set_remove_ch.callback(member_cog, inter2, channel_id=second_ch)
                    followup2.assert_awaited_once_with("設置成功")
                    self.assertFalse(task1.done(), "First /set_remove_ch must still be awaiting its held HTTP response")
                    self.assertEqual(store.get_guild_config("1001").remove_channel_id, str(second_ch))

                    # 3) Release first `/set_remove_ch`'s delayed response and await completion
                    release_first_response.set()
                    await task1
                    followup1.assert_awaited_once_with("設置成功")

                    # 4) Verify Supabase, in-memory cache, on-disk JSON, and live member-remove event ALL kept `second_ch`!
                    db_row_final = sb_client.fetch_guild_row("1001")
                    self.assertIsNotNone(db_row_final)
                    self.assertEqual(db_row_final["member_remove_channel"], str(second_ch))

                    cfg_final = store.get_guild_config("1001")
                    self.assertIsNotNone(cfg_final)
                    self.assertEqual(cfg_final.remove_channel_id, str(second_ch))

                    with open(welcome_path, "r", encoding="utf-8") as f:
                        disk_final = json.load(f)
                    self.assertEqual(disk_final["1001"]["member_remove_channel"], str(second_ch))

                    await member_cog.on_member_remove(SimpleNamespace(id=8801, guild=guild))
                    self.assertEqual(ch_first.sent_messages, [])
                    self.assertEqual(ch_second.sent_messages, ["Bye <@8801>!"])
                finally:
                    release_first_response.set()
                    self.db_state.rpc_post_hook = None
                    self.db_state.legacy_remove_rpc_204 = False

    async def test_sb_secret_opaque_key_full_portal_and_bot_read_write_sync(self):
        """
        Verifies end-to-end compatibility with Supabase's modern opaque `sb_secret_...` API keys
        (which reject `Authorization: Bearer sb_secret_...` with HTTP 401 `JWSError JWSInvalidCompact`)
        across BOTH the C# Web Portal process and the Python Discord Bot (`WelcomeStore` + `PortalSync` + `Member`).
        """
        opaque_key = "sb_" + "secret_" + ("a" * 12)
        sb_server, sb_state, sb_url = _start_mock_supabase_server(opaque_key)
        try:
            # Verify raw request WITH `Authorization: Bearer sb_secret_...` is rejected with 401 by the mock gateway
            parsed = urlparse(sb_url)
            bad_conn = http.client.HTTPConnection(parsed.hostname, parsed.port, timeout=3.0)
            try:
                bad_conn.request(
                    "GET",
                    "/rest/v1/welcome_guild_settings?select=*",
                    headers={
                        "apikey": opaque_key,
                        "Authorization": f"Bearer {opaque_key}",
                    },
                )
                bad_resp = bad_conn.getresponse()
                bad_resp.read()
                self.assertEqual(bad_resp.status, 401)
            finally:
                bad_conn.close()

            # Also pass quoted URL with `/rest/v1/` suffix to test URL normalization in both Python & C#
            noisy_url = f'"{sb_url}/rest/v1/"'
            sb_client = SupabaseWelcomeClient(noisy_url, f'"{opaque_key}"')
            sb_client.seed_guild_welcome_if_absent_atomic(
                guild_id="1001",
                enabled=True,
                channel_id="1101",
                remove_channel_id="1108",
                welcome_message="Opaque key Alpha {user}!",
                version=1,
                updated_by="init",
            )

            repo_root = os.path.abspath(os.getcwd())
            dll_path = _find_portal_dll(repo_root)
            self.assertTrue(dll_path and os.path.exists(dll_path), "SuDoBot.Web.dll not found")
            dotnet_bin = shutil.which("dotnet") or "dotnet"
            port = _find_free_port()
            shared_key = "aaaaaaaaaaaa"

            with tempfile.TemporaryDirectory() as tmp_dir:
                env = os.environ.copy()
                env.pop("ASPNETCORE_URLS", None)
                env["PORT"] = str(port)
                env["SUPABASE_URL"] = noisy_url
                env.pop("SUPABASE_SERVICE_ROLE_KEY", None)
                env["SUPABASE_SECRET_KEY"] = f'"{opaque_key}"'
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

                    welcome_path = os.path.join(tmp_dir, "member_welcome.json")
                    store = WelcomeStore(welcome_path, supabase_client=sb_client)

                    ch_1101 = FakeTextChannel(1101, "alpha-welcome", can_send=True)
                    ch_3301 = FakeTextChannel(3301, "first-time-welcome", can_send=True)
                    guild_a = FakeGuild(1001, "Alpha", [ch_1101])
                    guild_new = FakeGuild(3003, "FirstTime", [ch_3301])
                    bot = FakeBot([guild_a, guild_new])
                    member_cog = Member(bot, store=store)
                    sync_cog = PortalSync(
                        bot,
                        store=store,
                        portal_api_url=f"http://127.0.0.1:{port}",
                        shared_secret=shared_key,
                    )
                    try:
                        await sync_cog.on_ready()
                        if sync_cog.sync_loop.is_running():
                            sync_cog.sync_loop.cancel()

                        await sync_cog.sync_once()

                        # Save Pending v1 on brand-new FirstTime guild 3003 via Supabase RPC
                        status, _ = sb_client._request(
                            "POST",
                            "/rest/v1/rpc/save_pending_welcome_setting",
                            body=json.dumps(
                                {
                                    "p_guild_id": "3003",
                                    "p_enabled": True,
                                    "p_channel_id": "3301",
                                    "p_welcome_message": "First-time welcome {user} to {server}!",
                                    "p_updated_by": "web-admin",
                                },
                                ensure_ascii=False,
                            ),
                            extra_headers={"Content-Type": "application/json"},
                        )
                        self.assertEqual(status, 200)

                        acks = await sync_cog.sync_once()
                        self.assertEqual(len(acks), 1)
                        self.assertTrue(acks[0]["success"])
                        self.assertEqual(acks[0]["guildId"], "3003")

                        self.assertEqual(sb_state.welcome_rows["3003"]["latest_status"], "Applied")
                        await member_cog.on_member_join(SimpleNamespace(id=5151, guild=guild_new))
                        self.assertEqual(ch_3301.sent_messages, ["First-time welcome <@5151> to FirstTime!"])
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
        finally:
            sb_server.shutdown()
            sb_server.server_close()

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
