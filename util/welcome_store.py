import copy
import json
import os
import re
import tempfile
from dataclasses import dataclass
from typing import Any, Dict, List, Optional

from util.supabase_welcome import DEFAULT_WELCOME_MESSAGE, SupabaseWelcomeClient

_PLACEHOLDER_PATTERN = re.compile(r"\{(user|server)\}")


@dataclass(frozen=True)
class GuildWelcomeConfig:
    guild_id: str
    enabled: bool
    channel_id: str
    remove_channel_id: str
    welcome_message: str
    applied_version: Optional[int]


def format_welcome_message(template: str, member_id: int, guild_name: str) -> str:
    effective_template = template if (isinstance(template, str) and template.strip()) else DEFAULT_WELCOME_MESSAGE

    def _replace(match: re.Match) -> str:
        token = match.group(1)
        if token == "user":
            return f"<@{member_id}>"
        if token == "server":
            return guild_name
        return match.group(0)

    return _PLACEHOLDER_PATTERN.sub(_replace, effective_template)


class WelcomeStore:
    """
    Backward-compatible, per-guild isolated storage for welcome/leave settings.
    - `/set_remove_ch` ONLY updates `member_remove_channel` via atomic DB RPC `set_guild_remove_channel`.
    - `/set_join_ch` allocates its version atomically in DB via `apply_slash_join_channel` with stale-version guard.
    - Never writes full-row snapshots back to Supabase.
    """

    def __init__(
        self,
        file_path: Optional[str] = None,
        supabase_client: Optional[SupabaseWelcomeClient] = None,
    ):
        self._file_path = file_path or os.getenv("WELCOME_CONFIG_PATH", "json/member_welcome.json")
        self._supabase = supabase_client
        self._cache: Optional[Dict[str, Dict[str, Any]]] = None
        self._supabase_hydrated = False

    @property
    def file_path(self) -> str:
        return self._file_path

    @property
    def supabase_client(self) -> SupabaseWelcomeClient:
        if self._supabase is not None:
            return self._supabase
        return SupabaseWelcomeClient()

    def reload(self) -> Dict[str, Dict[str, Any]]:
        local_data: Dict[str, Dict[str, Any]] = {}
        if os.path.exists(self._file_path):
            with open(self._file_path, "r", encoding="utf-8") as f:
                content = f.read().strip()
                if content:
                    loaded = json.loads(content)
                    if not isinstance(loaded, dict):
                        raise ValueError("member_welcome.json root must be a JSON object")
                    local_data = loaded

        self._cache = local_data
        self.hydrate_from_supabase()
        return self._cache

    def hydrate_from_supabase(self) -> bool:
        """
        Loads authoritative applied welcome settings from Supabase `welcome_guild_settings` when configured,
        overriding any stale local ephemeral container file for guilds persisted in Supabase.
        """
        client = self.supabase_client
        if not client.is_configured:
            return False

        try:
            rows = client.fetch_all_guild_rows()
        except Exception:
            return False

        if self._cache is None:
            self._cache = {}

        merged = copy.deepcopy(self._cache)
        changed = False
        for row in rows:
            gid = str(row.get("guild_id", "") or "").strip()
            if not gid:
                continue

            existing = dict(merged.get(gid) or {"member_join_channel": "", "member_remove_channel": ""})
            if "member_remove_channel" in row and row["member_remove_channel"] is not None:
                existing["member_remove_channel"] = str(row.get("member_remove_channel", "") or "").strip()

            applied_ver = row.get("applied_version")
            if isinstance(applied_ver, int):
                enabled = bool(row.get("applied_enabled"))
                ch_id = str(row.get("applied_channel_id", "") or "").strip() if enabled else ""
                raw_msg = row.get("applied_welcome_message")
                msg = raw_msg if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE

                existing["welcome_enabled"] = enabled
                existing["member_join_channel"] = ch_id
                existing["welcome_message"] = msg
                existing["applied_version"] = applied_ver

            if merged.get(gid) != existing:
                merged[gid] = existing
                changed = True

        self._cache = merged
        self._supabase_hydrated = True
        if changed:
            try:
                self._write_atomic(merged)
            except OSError:
                pass
        return True

    def _ensure_loaded(self) -> Dict[str, Dict[str, Any]]:
        if self._cache is None:
            return self.reload()
        return self._cache

    def get_guild_config(self, guild_id: int | str) -> Optional[GuildWelcomeConfig]:
        data = self._ensure_loaded()
        key = str(guild_id)
        entry = data.get(key)
        if not isinstance(entry, dict):
            return None

        join_ch = str(entry.get("member_join_channel", "") or "").strip()
        remove_ch = str(entry.get("member_remove_channel", "") or "").strip()

        if "welcome_enabled" in entry:
            enabled = bool(entry["welcome_enabled"]) and bool(join_ch)
        else:
            enabled = bool(join_ch)

        raw_msg = entry.get("welcome_message")
        welcome_msg = raw_msg if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE

        raw_ver = entry.get("applied_version")
        applied_ver = int(raw_ver) if isinstance(raw_ver, int) else None

        return GuildWelcomeConfig(
            guild_id=key,
            enabled=enabled,
            channel_id=join_ch,
            remove_channel_id=remove_ch,
            welcome_message=welcome_msg,
            applied_version=applied_ver,
        )

    def has_join_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.channel_id)

    def has_remove_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.remove_channel_id)

    def set_join_channel(self, guild_id: int | str, channel_id: int | str) -> GuildWelcomeConfig:
        data = copy.deepcopy(self._ensure_loaded())
        key = str(guild_id)
        entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
        ch_str = str(channel_id).strip()
        prev_ver = entry.get("applied_version")
        base_version = int(prev_ver) if isinstance(prev_ver, int) else 0

        client = self.supabase_client
        db_row: Optional[Dict[str, Any]] = None
        if client.is_configured:
            try:
                db_row = client.apply_slash_join_channel_atomic(
                    guild_id=key,
                    channel_id=ch_str,
                    expected_base_version=base_version,
                )
            except Exception:
                db_row = None

        if db_row is not None:
            # If DB accepted the slash update, adopt the DB-allocated atomic version & row fields.
            # If DB refused because a newer Pending/Applied version existed in DB, avoid claiming a bogus local version
            # so PortalSync immediately applies the authoritative Web version on next sync.
            db_applied_ver = db_row.get("applied_version")
            if db_row.get("latest_status") != "Pending" and isinstance(db_applied_ver, int) and db_applied_ver > base_version:
                entry["member_join_channel"] = str(db_row.get("applied_channel_id", "") or "").strip()
                entry["welcome_enabled"] = bool(db_row.get("applied_enabled"))
                raw_msg = db_row.get("applied_welcome_message")
                entry["welcome_message"] = (
                    raw_msg if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE
                )
                entry["applied_version"] = db_applied_ver
                if "member_remove_channel" in db_row and db_row["member_remove_channel"] is not None:
                    entry["member_remove_channel"] = str(db_row.get("member_remove_channel", "") or "").strip()
            else:
                # Keep current applied_version <= DB version so next sync reconciles/applies Pending Web version
                entry["member_join_channel"] = ch_str
                entry["welcome_enabled"] = bool(ch_str)
                if "welcome_message" not in entry or not str(entry.get("welcome_message", "")).strip():
                    entry["welcome_message"] = DEFAULT_WELCOME_MESSAGE
                if isinstance(db_applied_ver, int):
                    entry["applied_version"] = db_applied_ver
        else:
            entry["member_join_channel"] = ch_str
            entry["welcome_enabled"] = bool(ch_str)
            if "welcome_message" not in entry or not str(entry.get("welcome_message", "")).strip():
                entry["welcome_message"] = DEFAULT_WELCOME_MESSAGE
            entry["applied_version"] = base_version + 1

        data[key] = entry
        self._write_atomic(data)
        self._cache = data
        return self.get_guild_config(key)  # type: ignore[return-value]

    def set_remove_channel(self, guild_id: int | str, channel_id: int | str) -> GuildWelcomeConfig:
        """
        Updates ONLY `member_remove_channel` locally and via atomic column-scoped RPC in Supabase.
        Never touches welcome versions, welcome message, join channel, or Pending/Applied status.
        """
        data = copy.deepcopy(self._ensure_loaded())
        key = str(guild_id)
        remove_ch = str(channel_id).strip()
        entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
        entry["member_remove_channel"] = remove_ch
        data[key] = entry
        self._write_atomic(data)
        self._cache = data

        client = self.supabase_client
        if client.is_configured:
            try:
                client.set_remove_channel_atomic(key, remove_ch)
            except Exception:
                pass

        return self.get_guild_config(key)  # type: ignore[return-value]

    def apply_portal_directive(
        self,
        guild_id: int | str,
        version: int,
        enabled: bool,
        channel_id: str,
        welcome_message: str,
    ) -> GuildWelcomeConfig:
        """
        Atomically applies a validated portal configuration for `guild_id` without altering other guilds
        or `member_remove_channel`. If disk write fails, in-memory cache remains unchanged.
        """
        data = copy.deepcopy(self._ensure_loaded())
        key = str(guild_id)
        existing = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})

        normalized_msg = welcome_message.strip() if welcome_message.strip() else DEFAULT_WELCOME_MESSAGE
        normalized_ch = str(channel_id).strip() if enabled else ""

        existing["welcome_enabled"] = bool(enabled)
        existing["member_join_channel"] = normalized_ch
        existing["welcome_message"] = normalized_msg
        existing["applied_version"] = int(version)
        if "member_remove_channel" not in existing:
            existing["member_remove_channel"] = ""

        data[key] = existing
        self._write_atomic(data)
        self._cache = data
        return self.get_guild_config(key)  # type: ignore[return-value]

    def reconcile_authoritative_applied(self, applied_items: List[Dict[str, Any]]) -> None:
        """
        Ensures a restarted Bot container adopts any newer `AppliedConfig` returned by the Web Portal's
        Supabase store without clobbering newer local versions or a newer local `member_remove_channel`.
        """
        if not applied_items:
            return

        data = copy.deepcopy(self._ensure_loaded())
        changed = False

        for item in applied_items:
            gid = str(item.get("guildId", "") or "").strip()
            if not gid.isdigit():
                continue

            remote_ver = int(item.get("version", 0) or 0)
            if remote_ver <= 0:
                continue

            existing = dict(data.get(gid) or {"member_join_channel": "", "member_remove_channel": ""})
            local_ver = existing.get("applied_version")
            rem_ch = str(item.get("removeChannelId", "") or "").strip()

            if rem_ch and not str(existing.get("member_remove_channel", "") or "").strip():
                existing["member_remove_channel"] = rem_ch
                data[gid] = existing
                changed = True

            if isinstance(local_ver, int) and local_ver >= remote_ver:
                continue

            enabled = bool(item.get("enabled", False))
            ch_id = str(item.get("channelId", "") or "").strip() if enabled else ""
            raw_msg = str(item.get("welcomeMessage", "") or "").strip()
            msg = raw_msg if raw_msg else DEFAULT_WELCOME_MESSAGE

            existing["welcome_enabled"] = enabled
            existing["member_join_channel"] = ch_id
            existing["welcome_message"] = msg
            existing["applied_version"] = remote_ver

            data[gid] = existing
            changed = True

        if changed:
            self._cache = data
            try:
                self._write_atomic(data)
            except OSError:
                pass

    def _write_atomic(self, data: Dict[str, Dict[str, Any]]) -> None:
        parent_dir = os.path.dirname(os.path.abspath(self._file_path))
        if parent_dir:
            os.makedirs(parent_dir, exist_ok=True)

        fd, tmp_path = tempfile.mkstemp(prefix=".welcome_", suffix=".tmp", dir=parent_dir or ".")
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as tmp_file:
                json.dump(data, tmp_file, indent=4, ensure_ascii=False)
                tmp_file.flush()
                os.fsync(tmp_file.fileno())
            os.replace(tmp_path, self._file_path)
        except Exception:
            if os.path.exists(tmp_path):
                try:
                    os.remove(tmp_path)
                except OSError:
                    pass
            raise


_default_store: Optional[WelcomeStore] = None


def get_welcome_store() -> WelcomeStore:
    global _default_store
    configured_path = os.getenv("WELCOME_CONFIG_PATH", "json/member_welcome.json")
    if _default_store is None or _default_store.file_path != configured_path:
        _default_store = WelcomeStore(configured_path)
    return _default_store


def set_welcome_store(store: Optional[WelcomeStore]) -> None:
    global _default_store
    _default_store = store
