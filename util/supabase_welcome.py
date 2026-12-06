from datetime import datetime, timezone
import http.client
import json
import os
from typing import Any, Dict, List, Optional
from urllib.parse import quote, urlparse

DEFAULT_WELCOME_MESSAGE = "Welcome {user}!"


class SupabaseWelcomeClient:
    """
    Lightweight PostgREST client for `public.welcome_guild_settings` using Python's built-in
    `http.client` (no extra third-party packages required; IPv4/HTTPS friendly on Render).
    """

    def __init__(self, supabase_url: Optional[str] = None, service_role_key: Optional[str] = None, timeout: float = 8.0):
        self._url = (supabase_url if supabase_url is not None else os.getenv("SUPABASE_URL", "")).strip().rstrip("/")
        self._key = (
            service_role_key if service_role_key is not None else os.getenv("SUPABASE_SERVICE_ROLE_KEY", "")
        ).strip()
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

    def upsert_guild_row(self, row: Dict[str, Any]) -> None:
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
            raise RuntimeError(f"Supabase UPSERT guild {row.get('guild_id')} failed with HTTP {status}")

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
                "Authorization": f"Bearer {self._key}",
                "Accept": "application/json",
                "User-Agent": "SuDoBotPython/1.0",
            }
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
    Idempotent by default: existing guilds with an `applied_version` in Supabase are skipped
    unless `force=True` (except backfilling missing `member_remove_channel`).
    """
    if not os.path.exists(json_path):
        raise FileNotFoundError(f"JSON file not found: {json_path}")

    with open(json_path, "r", encoding="utf-8") as f:
        raw = json.load(f)

    if not isinstance(raw, dict):
        raise ValueError("Root of welcome JSON must be a JSON object mapping guild_id -> settings")

    existing_rows: Dict[str, Dict[str, Any]] = {}
    if not dry_run:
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

        existing = existing_rows.get(gid)
        if existing is not None and existing.get("applied_version") is not None and not force:
            # Backfill member_remove_channel if empty in DB and present in JSON, without touching applied config!
            existing_remove = str(existing.get("member_remove_channel", "") or "").strip()
            new_remove = row_to_write["member_remove_channel"]
            if not existing_remove and new_remove:
                patched = dict(existing)
                patched["member_remove_channel"] = new_remove
                patched["updated_at"] = datetime.now(timezone.utc).isoformat()
                client.upsert_guild_row(patched)
                imported.append(gid)
            else:
                skipped.append(gid)
            continue

        client.upsert_guild_row(row_to_write)
        imported.append(gid)

    return {"imported": imported, "skipped": skipped}
