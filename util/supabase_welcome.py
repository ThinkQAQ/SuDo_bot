from datetime import datetime, timezone
import http.client
import json
import os
from typing import Any, Dict, List, Optional
from urllib.parse import quote, urlparse

DEFAULT_WELCOME_MESSAGE = "Welcome {user}!"


def _strip_wrapping_quotes(raw: str) -> str:
    val = raw.strip()
    if len(val) >= 2 and ((val[0] == '"' and val[-1] == '"') or (val[0] == "'" and val[-1] == "'")):
        return val[1:-1].strip()
    return val


def normalize_supabase_url(raw_url: str) -> str:
    cleaned = _strip_wrapping_quotes(raw_url).rstrip("/")
    if cleaned.lower().endswith("/rest/v1"):
        cleaned = cleaned[: -len("/rest/v1")].rstrip("/")
    return cleaned


def is_opaque_supabase_api_key(api_key: str) -> bool:
    """
    Modern Supabase API keys (`sb_secret_...` / `sb_publishable_...`) are opaque non-JWT tokens.
    Supabase Data API / PostgREST requires them exclusively in the `apikey` header and rejects
    `Authorization: Bearer sb_secret_...` with HTTP 401 (`JWSError JWSInvalidCompact`).
    """
    trimmed = _strip_wrapping_quotes(api_key)
    return trimmed.lower().startswith("sb_")


class SupabaseWelcomeClient:
    """
    Lightweight PostgREST & PostgreSQL RPC client for `public.welcome_guild_settings` using
    Python's built-in `http.client`. All runtime mutations execute via atomic PostgreSQL RPC
    functions so stale application snapshots can never overwrite newer versions or unrelated columns.
    """

    def __init__(self, supabase_url: Optional[str] = None, service_role_key: Optional[str] = None, timeout: float = 8.0):
        raw_url = supabase_url if supabase_url is not None else os.getenv("SUPABASE_URL", "")
        raw_key = (
            service_role_key
            if service_role_key is not None
            else (os.getenv("SUPABASE_SERVICE_ROLE_KEY") or os.getenv("SUPABASE_SECRET_KEY") or "")
        )
        self._url = normalize_supabase_url(raw_url)
        self._key = _strip_wrapping_quotes(raw_key)
        self._timeout = timeout

    @property
    def is_configured(self) -> bool:
        return bool(self._url and self._key)

    def fetch_all_guild_rows(self) -> List[Dict[str, Any]]:
        status, body = self._request("GET", "/rest/v1/welcome_guild_settings?select=*")
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET welcome_guild_settings failed with HTTP {status}")
        if not body.strip():
            return []
        parsed = json.loads(body)
        return parsed if isinstance(parsed, list) else []

    def fetch_guild_row(self, guild_id: str) -> Optional[Dict[str, Any]]:
        encoded_id = quote(str(guild_id), safe="")
        status, body = self._request(
            "GET",
            f"/rest/v1/welcome_guild_settings?guild_id=eq.{encoded_id}&select=*&limit=1",
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild {guild_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        if isinstance(rows, list) and rows:
            return rows[0]
        return None

    def set_remove_channel_atomic(self, guild_id: str, remove_channel_id: str) -> Optional[Dict[str, Any]]:
        """
        Atomically updates ONLY `member_remove_channel` (and monotonic `remove_channel_version`)
        via PostgreSQL RPC `set_guild_remove_channel`. Returns the committed row when available
        (or `None` if talking to a legacy void/204 RPC). Never reads a row snapshot and never touches
        welcome versions or Pending/Applied/Failed fields.
        """
        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_remove_channel_id": str(remove_channel_id).strip(),
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/set_guild_remove_channel",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC set_guild_remove_channel failed with HTTP {status}")
        if not body.strip():
            return None
        rows = json.loads(body)
        if isinstance(rows, list) and rows and isinstance(rows[0], dict):
            return rows[0]
        if isinstance(rows, dict):
            return rows
        return None

    def apply_slash_join_channel_atomic(
        self,
        guild_id: str,
        channel_id: str,
        expected_base_version: Optional[int],
    ) -> Optional[Dict[str, Any]]:
        """
        Atomically updates join channel via PostgreSQL RPC `apply_slash_join_channel`, allocating the
        new version inside PostgreSQL and refusing to overwrite if a newer version or Pending Web
        directive already exists beyond `expected_base_version`.
        """
        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_channel_id": str(channel_id).strip(),
                "p_expected_base_version": int(expected_base_version) if expected_base_version is not None else None,
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/apply_slash_join_channel",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC apply_slash_join_channel failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def seed_guild_welcome_if_absent_atomic(
        self,
        guild_id: str,
        enabled: bool,
        channel_id: str,
        remove_channel_id: str,
        welcome_message: str,
        version: int = 1,
        updated_by: str = "json-import",
    ) -> Optional[Dict[str, Any]]:
        """
        Atomically inserts initial welcome settings if the guild has no welcome version yet in PostgreSQL,
        without overwriting existing welcome settings or Pending Web versions.
        """
        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_enabled": bool(enabled),
                "p_channel_id": str(channel_id).strip(),
                "p_remove_channel_id": str(remove_channel_id).strip(),
                "p_welcome_message": welcome_message.strip() if welcome_message.strip() else DEFAULT_WELCOME_MESSAGE,
                "p_version": max(1, int(version)),
                "p_updated_by": updated_by,
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/seed_guild_welcome_if_absent",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC seed_guild_welcome_if_absent failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def force_upsert_guild_row(self, row: Dict[str, Any]) -> None:
        """
        Used ONLY by `import_welcome_to_supabase.py --force` when an operator explicitly requests
        overwriting existing Supabase rows from a backup JSON file.
        """
        payload = json.dumps(row, ensure_ascii=False)
        extra_headers = {
            "Prefer": "resolution=merge-duplicates,return=minimal",
            "Content-Type": "application/json",
        }
        status, _ = self._request(
            "POST",
            "/rest/v1/welcome_guild_settings?on_conflict=guild_id",
            body=payload,
            extra_headers=extra_headers,
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase force UPSERT guild {row.get('guild_id')} failed with HTTP {status}")

    def fetch_all_message_log_rows(self) -> List[Dict[str, Any]]:
        status, body = self._request("GET", "/rest/v1/guild_message_log_settings?select=*")
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild_message_log_settings failed with HTTP {status}")
        if not body.strip():
            return []
        parsed = json.loads(body)
        return parsed if isinstance(parsed, list) else []

    def fetch_message_log_row(self, guild_id: str) -> Optional[Dict[str, Any]]:
        encoded_id = quote(str(guild_id), safe="")
        status, body = self._request(
            "GET",
            f"/rest/v1/guild_message_log_settings?guild_id=eq.{encoded_id}&select=*&limit=1",
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild_message_log_settings {guild_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        if isinstance(rows, list) and rows:
            return rows[0]
        return None

    def seed_guild_message_log_if_absent_atomic(
        self,
        guild_id: str,
        edit_channel_id: str,
        delete_channel_id: str,
        ignored_channel_ids: List[str],
        version: int = 1,
        updated_by: str = "json-import",
    ) -> Optional[Dict[str, Any]]:
        cleaned_ignored: List[str] = []
        seen = set()
        for ch in ignored_channel_ids or []:
            val = str(ch or "").strip()
            if val and val not in seen:
                seen.add(val)
                cleaned_ignored.append(val)

        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_edit_channel_id": str(edit_channel_id or "").strip(),
                "p_delete_channel_id": str(delete_channel_id or "").strip(),
                "p_ignored_channel_ids": cleaned_ignored,
                "p_version": max(1, int(version)),
                "p_updated_by": updated_by,
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/seed_guild_message_log_if_absent",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC seed_guild_message_log_if_absent failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def apply_slash_message_log_mutation_atomic(
        self,
        guild_id: str,
        op: str,
        channel_id: str,
    ) -> Optional[Dict[str, Any]]:
        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_op": str(op).strip(),
                "p_channel_id": str(channel_id or "").strip(),
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/apply_slash_message_log_mutation",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC apply_slash_message_log_mutation failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def force_upsert_message_log_row(self, row: Dict[str, Any]) -> None:
        payload = json.dumps(row, ensure_ascii=False)
        extra_headers = {
            "Prefer": "resolution=merge-duplicates,return=minimal",
            "Content-Type": "application/json",
        }
        status, _ = self._request(
            "POST",
            "/rest/v1/guild_message_log_settings?on_conflict=guild_id",
            body=payload,
            extra_headers=extra_headers,
        )
        if status < 200 or status >= 300:
            raise RuntimeError(
                f"Supabase force UPSERT guild_message_log_settings {row.get('guild_id')} failed with HTTP {status}"
            )

    # --- Ticket Center Persistence & Atomic RPCs ---

    def fetch_all_ticket_settings_rows(self) -> List[Dict[str, Any]]:
        status, body = self._request("GET", "/rest/v1/guild_ticket_settings?select=*")
        if status == 404:
            return []
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild_ticket_settings failed with HTTP {status}")
        if not body.strip():
            return []
        parsed = json.loads(body)
        return parsed if isinstance(parsed, list) else []

    def fetch_ticket_settings_row(self, guild_id: str) -> Optional[Dict[str, Any]]:
        encoded_id = quote(str(guild_id), safe="")
        status, body = self._request(
            "GET",
            f"/rest/v1/guild_ticket_settings?guild_id=eq.{encoded_id}&select=*&limit=1",
        )
        if status == 404:
            return None
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild_ticket_settings {guild_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def fetch_guild_tickets(self, guild_id: str, statuses: Optional[List[str]] = None,
                            *, pending_sync: bool = False) -> List[Dict[str, Any]]:
        encoded_gid = quote(str(guild_id), safe="")
        query = f"/rest/v1/guild_tickets?guild_id=eq.{encoded_gid}&select=*&order=ticket_number.desc"
        if pending_sync:
            query += "&or=(status.eq.Archiving,and(status.eq.Claimed,claim_synced.eq.false))"
        if statuses:
            cleaned = [quote(s.strip(), safe="") for s in statuses if s and s.strip()]
            if cleaned:
                query += f"&status=in.({','.join(cleaned)})"
        status, body = self._request("GET", query)
        if status == 404:
            return []
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET guild_tickets {guild_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows if isinstance(rows, list) else []

    def fetch_active_user_ticket(self, guild_id: str, user_id: str) -> Optional[Dict[str, Any]]:
        encoded_gid = quote(str(guild_id), safe="")
        encoded_uid = quote(str(user_id), safe="")
        status, body = self._request(
            "GET",
            f"/rest/v1/guild_tickets?guild_id=eq.{encoded_gid}&requester_user_id=eq.{encoded_uid}"
            "&status=in.(Creating,Open,Claimed,Archiving,ArchiveFailed)&select=*&order=id.desc&limit=1",
        )
        if status == 404:
            return None
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET active ticket {guild_id}/{user_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def fetch_guild_ticket_by_id(self, guild_id: str, ticket_id: int) -> Optional[Dict[str, Any]]:
        encoded_gid = quote(str(guild_id), safe="")
        status, body = self._request(
            "GET",
            f"/rest/v1/guild_tickets?guild_id=eq.{encoded_gid}&id=eq.{int(ticket_id)}&select=*&limit=1",
        )
        if status == 404:
            return None
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase GET ticket {guild_id}/{ticket_id} failed with HTTP {status}")
        rows = json.loads(body) if body.strip() else []
        return rows[0] if isinstance(rows, list) and rows else None

    def invoke_ticket_rpc_json(self, fn_name: str, args: Dict[str, Any]) -> Dict[str, Any]:
        payload = json.dumps(args, ensure_ascii=False)
        status, body = self._request(
            "POST",
            f"/rest/v1/rpc/{fn_name}",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC {fn_name} failed with HTTP {status}")
        if not body.strip():
            return {}
        parsed = json.loads(body)
        if isinstance(parsed, list) and parsed and isinstance(parsed[0], dict):
            return parsed[0]
        if isinstance(parsed, dict):
            return parsed
        return {"result": parsed}

    def sync_ticket_channel_presence_atomic(self, guild_id: str, live_channel_ids: List[str]) -> int:
        payload = json.dumps(
            {
                "p_guild_id": str(guild_id).strip(),
                "p_live_channel_ids": [str(cid).strip() for cid in (live_channel_ids or []) if str(cid).strip()],
            },
            ensure_ascii=False,
        )
        status, body = self._request(
            "POST",
            "/rest/v1/rpc/sync_guild_ticket_channel_presence",
            body=payload,
            extra_headers={"Content-Type": "application/json"},
        )
        if status == 404:
            return 0
        if status < 200 or status >= 300:
            raise RuntimeError(f"Supabase RPC sync_guild_ticket_channel_presence failed with HTTP {status}")
        try:
            return int(json.loads(body)) if body.strip() else 0
        except Exception:
            return 0

    def _request(
        self,
        method: str,
        path_and_query: str,
        body: Optional[str] = None,
        extra_headers: Optional[Dict[str, str]] = None,
    ) -> tuple[int, str]:
        if not self.is_configured:
            raise RuntimeError("SupabaseWelcomeClient is not configured")

        parsed = urlparse(self._url)
        if parsed.scheme not in ("http", "https") or not parsed.hostname:
            raise ValueError("Invalid SUPABASE_URL scheme or hostname")

        base_path = parsed.path.rstrip("/")
        full_path = f"{base_path}{path_and_query}"

        conn_cls = http.client.HTTPSConnection if parsed.scheme == "https" else http.client.HTTPConnection
        port = parsed.port or (443 if parsed.scheme == "https" else 80)
        conn = conn_cls(parsed.hostname, port, timeout=self._timeout)
        try:
            headers = {
                "apikey": self._key,
                "Accept": "application/json",
                "User-Agent": "SuDoBotPython/1.0",
            }
            if not is_opaque_supabase_api_key(self._key):
                headers["Authorization"] = f"Bearer {self._key}"
            if extra_headers:
                headers.update(extra_headers)

            encoded_body = body.encode("utf-8") if body is not None else None
            conn.request(method, full_path, body=encoded_body, headers=headers)
            resp = conn.getresponse()
            raw = resp.read().decode("utf-8", errors="replace")
            return resp.status, raw
        finally:
            conn.close()


def build_supabase_row_from_legacy_entry(
    guild_id: str,
    entry: Dict[str, Any],
    updated_by: str = "json-import",
) -> Dict[str, Any]:
    join_ch = str(entry.get("member_join_channel", "") or "").strip()
    remove_ch = str(entry.get("member_remove_channel", "") or "").strip()

    if "welcome_enabled" in entry:
        enabled = bool(entry["welcome_enabled"]) and bool(join_ch)
    else:
        enabled = bool(join_ch)

    raw_msg = entry.get("welcome_message")
    welcome_msg = raw_msg.strip() if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE

    raw_ver = entry.get("applied_version")
    version = int(raw_ver) if (isinstance(raw_ver, int) and raw_ver >= 1) else 1
    now_iso = datetime.now(timezone.utc).isoformat()

    return {
        "guild_id": str(guild_id).strip(),
        "next_version": version + 1,
        "applied_version": version,
        "applied_enabled": enabled,
        "applied_channel_id": join_ch if enabled else "",
        "applied_welcome_message": welcome_msg,
        "applied_updated_at": now_iso,
        "applied_updated_by": updated_by,
        "member_remove_channel": remove_ch,
        "latest_version": version,
        "latest_enabled": enabled,
        "latest_channel_id": join_ch if enabled else "",
        "latest_welcome_message": welcome_msg,
        "latest_status": "Applied",
        "latest_failure_reason": None,
        "latest_updated_at": now_iso,
        "latest_updated_by": updated_by,
        "updated_at": now_iso,
    }


def import_legacy_welcome_json_to_supabase(
    json_path: str,
    client: SupabaseWelcomeClient,
    dry_run: bool = False,
    force: bool = False,
) -> Dict[str, List[str]]:
    """
    Imports legacy `member_welcome.json` into Supabase `public.welcome_guild_settings`.
    Idempotent & atomic by default (`seed_guild_welcome_if_absent` RPC): existing guilds with a
    welcome version in Supabase are never overwritten unless `force=True`.
    """
    if not os.path.exists(json_path):
        raise FileNotFoundError(f"JSON file not found: {json_path}")

    with open(json_path, "r", encoding="utf-8") as f:
        raw = json.load(f)

    if not isinstance(raw, dict):
        raise ValueError("Root of welcome JSON must be a JSON object mapping guild_id -> settings")

    existing_rows: Dict[str, Dict[str, Any]] = {}
    if not dry_run and not force:
        for row in client.fetch_all_guild_rows():
            gid = str(row.get("guild_id", "")).strip()
            if gid:
                existing_rows[gid] = row

    imported: List[str] = []
    skipped: List[str] = []

    for guild_id, entry in sorted(raw.items(), key=lambda kv: str(kv[0])):
        gid = str(guild_id).strip()
        if not gid.isdigit() or not isinstance(entry, dict):
            skipped.append(gid)
            continue

        row_to_write = build_supabase_row_from_legacy_entry(gid, entry)
        if dry_run:
            imported.append(gid)
            continue

        if force:
            client.force_upsert_guild_row(row_to_write)
            imported.append(gid)
            continue

        existing = existing_rows.get(gid)
        already_has_version = existing is not None and (
            existing.get("applied_version") is not None or existing.get("latest_version") is not None
        )
        needs_remove_backfill = (
            existing is not None
            and not str(existing.get("member_remove_channel", "") or "").strip()
            and bool(row_to_write["member_remove_channel"])
        )

        if already_has_version and not needs_remove_backfill:
            skipped.append(gid)
            continue

        # Atomic DB-side seed_guild_welcome_if_absent ensures even concurrent Web saves during import are never overwritten
        client.seed_guild_welcome_if_absent_atomic(
            guild_id=gid,
            enabled=bool(row_to_write["applied_enabled"]),
            channel_id=str(row_to_write["applied_channel_id"] or ""),
            remove_channel_id=str(row_to_write["member_remove_channel"] or ""),
            welcome_message=str(row_to_write["applied_welcome_message"] or DEFAULT_WELCOME_MESSAGE),
            version=int(row_to_write["applied_version"] or 1),
            updated_by="json-import",
        )
        imported.append(gid)

    return {"imported": imported, "skipped": skipped}


def build_message_log_supabase_row_from_legacy_entry(
    guild_id: str,
    entry: Dict[str, Any],
    updated_by: str = "json-import",
) -> Dict[str, Any]:
    edit_ch = str(entry.get("msg_edit_channel_id", "") or "").strip()
    del_ch = str(entry.get("msg_delete_channel_id", "") or "").strip()
    raw_ignored = entry.get("non-listening_channel")
    ignored: List[str] = []
    seen = set()
    if isinstance(raw_ignored, list):
        for item in raw_ignored:
            val = str(item or "").strip()
            if val and val not in seen:
                seen.add(val)
                ignored.append(val)

    raw_ver = entry.get("applied_version")
    version = int(raw_ver) if (isinstance(raw_ver, int) and raw_ver >= 1) else 1
    now_iso = datetime.now(timezone.utc).isoformat()

    return {
        "guild_id": str(guild_id).strip(),
        "next_version": version + 1,
        "applied_version": version,
        "applied_edit_channel_id": edit_ch,
        "applied_delete_channel_id": del_ch,
        "applied_ignored_channel_ids": ignored,
        "applied_updated_at": now_iso,
        "applied_updated_by": updated_by,
        "latest_version": version,
        "latest_edit_channel_id": edit_ch,
        "latest_delete_channel_id": del_ch,
        "latest_ignored_channel_ids": ignored,
        "latest_status": "Applied",
        "latest_failure_reason": None,
        "latest_updated_at": now_iso,
        "latest_updated_by": updated_by,
        "updated_at": now_iso,
    }


def import_legacy_msg_manage_json_to_supabase(
    json_path: str,
    client: SupabaseWelcomeClient,
    dry_run: bool = False,
    force: bool = False,
) -> Dict[str, List[str]]:
    """
    Imports legacy `msg_manage_setting.json` into Supabase `public.guild_message_log_settings`.
    Idempotent & atomic by default (`seed_guild_message_log_if_absent` RPC).
    """
    if not os.path.exists(json_path):
        raise FileNotFoundError(f"JSON file not found: {json_path}")

    with open(json_path, "r", encoding="utf-8") as f:
        raw = json.load(f)

    if not isinstance(raw, dict):
        raise ValueError("Root of msg_manage_setting.json must be a JSON object mapping guild_id -> settings")

    existing_rows: Dict[str, Dict[str, Any]] = {}
    if not dry_run and not force:
        for row in client.fetch_all_message_log_rows():
            gid = str(row.get("guild_id", "")).strip()
            if gid:
                existing_rows[gid] = row

    imported: List[str] = []
    skipped: List[str] = []

    for guild_id, entry in sorted(raw.items(), key=lambda kv: str(kv[0])):
        gid = str(guild_id).strip()
        if not gid.isdigit() or not isinstance(entry, dict):
            skipped.append(gid)
            continue

        row_to_write = build_message_log_supabase_row_from_legacy_entry(gid, entry)
        if dry_run:
            imported.append(gid)
            continue

        if force:
            client.force_upsert_message_log_row(row_to_write)
            imported.append(gid)
            continue

        existing = existing_rows.get(gid)
        already_has_version = existing is not None and (
            existing.get("applied_version") is not None or existing.get("latest_version") is not None
        )
        if already_has_version:
            skipped.append(gid)
            continue

        client.seed_guild_message_log_if_absent_atomic(
            guild_id=gid,
            edit_channel_id=str(row_to_write["applied_edit_channel_id"] or ""),
            delete_channel_id=str(row_to_write["applied_delete_channel_id"] or ""),
            ignored_channel_ids=list(row_to_write["applied_ignored_channel_ids"] or []),
            version=int(row_to_write["applied_version"] or 1),
            updated_by="json-import",
        )
        imported.append(gid)

    return {"imported": imported, "skipped": skipped}
