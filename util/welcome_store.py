import copy
import json
import os
import re
import tempfile
import threading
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
    leave_applied_version: Optional[int] = None
    leave_updated_by: Optional[str] = None


@dataclass(frozen=True)
class JoinChannelUpdateResult:
    applied: bool
    reason: Optional[str]
    config: Optional[GuildWelcomeConfig]
    reason_key: Optional[str] = None


@dataclass(frozen=True)
class RemoveChannelUpdateResult:
    applied: bool
    reason: Optional[str]
    config: Optional[GuildWelcomeConfig]
    reason_key: Optional[str] = None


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
    Thread-safe, per-guild isolated storage for welcome/leave settings shared across
    `/set_join_ch`, `/set_remove_ch`, and `PortalSync`.
    - Tracks monotonic per-guild mutation epochs (`_remove_channel_epoch`, `_welcome_epoch`)
      so delayed reads (such as an in-flight `hydrate_from_supabase()` returning after a newer
      `/set_remove_ch` or welcome update has already succeeded) never overwrite newer values
      in memory or in the on-disk JSON file.
    """

    def __init__(
        self,
        file_path: Optional[str] = None,
        supabase_client: Optional[SupabaseWelcomeClient] = None,
    ):
        self._file_path = file_path or os.getenv("WELCOME_CONFIG_PATH", "json/member_welcome.json")
        self._supabase = supabase_client
        self._lock = threading.RLock()
        self._cache: Optional[Dict[str, Dict[str, Any]]] = None
        self._supabase_hydrated = False
        self._mutation_seq = 0
        self._remove_channel_epoch: Dict[str, int] = {}
        self._remove_db_version: Dict[str, int] = {}
        self._welcome_epoch: Dict[str, int] = {}

    @property
    def file_path(self) -> str:
        return self._file_path

    @property
    def supabase_client(self) -> SupabaseWelcomeClient:
        if self._supabase is not None:
            return self._supabase
        return SupabaseWelcomeClient()

    def get_mutation_seq(self) -> int:
        with self._lock:
            return self._mutation_seq

    def _bump_remove_epoch_unlocked(self, guild_key: str) -> int:
        self._mutation_seq += 1
        self._remove_channel_epoch[guild_key] = self._mutation_seq
        return self._mutation_seq

    def _bump_welcome_epoch_unlocked(self, guild_key: str) -> int:
        self._mutation_seq += 1
        self._welcome_epoch[guild_key] = self._mutation_seq
        return self._mutation_seq

    def _load_local_file_unlocked(self) -> Dict[str, Dict[str, Any]]:
        local_data: Dict[str, Dict[str, Any]] = {}
        if os.path.exists(self._file_path):
            with open(self._file_path, "r", encoding="utf-8") as f:
                content = f.read().strip()
                if content:
                    loaded = json.loads(content)
                    if not isinstance(loaded, dict):
                        raise ValueError("member_welcome.json root must be a JSON object")
                    local_data = loaded
        return local_data

    def _ensure_local_loaded_unlocked(self) -> Dict[str, Dict[str, Any]]:
        if self._cache is None:
            self._cache = self._load_local_file_unlocked()
        return self._cache

    def reload(self) -> Dict[str, Dict[str, Any]]:
        with self._lock:
            self._cache = self._load_local_file_unlocked()
            self._supabase_hydrated = False
        self.hydrate_from_supabase()
        with self._lock:
            return copy.deepcopy(self._ensure_local_loaded_unlocked())

    def hydrate_from_supabase(self) -> bool:
        """
        Loads authoritative applied welcome settings from Supabase `welcome_guild_settings` when configured.
        Captures `read_started_seq` BEFORE performing the network GET; if `/set_remove_ch` or a welcome
        mutation commits while the GET is in flight or before merge acquires `self._lock`, its per-guild
        epoch exceeds `read_started_seq` and the stale read value is skipped for both cache and JSON disk write.
        """
        client = self.supabase_client
        if not client.is_configured:
            return False

        with self._lock:
            read_started_seq = self._mutation_seq

        try:
            rows = client.fetch_all_guild_rows()
        except Exception:
            return False

        with self._lock:
            current = self._ensure_local_loaded_unlocked()
            merged = copy.deepcopy(current)
            changed = False

            seen_gids = set()
            for row in rows:
                gid = str(row.get("guild_id", "") or "").strip()
                if not gid:
                    continue
                seen_gids.add(gid)

                existing = dict(merged.get(gid) or {"member_join_channel": "", "member_remove_channel": ""})

                # Reconcile leave channel to Supabase authoritative applied state unless a concurrent
                # local `/set_remove_ch` mutated `gid` after `read_started_seq` was captured!
                raw_rem_ver = row.get("remove_channel_version")
                rem_ver_ok = (
                    not isinstance(raw_rem_ver, int)
                    or raw_rem_ver >= self._remove_db_version.get(gid, 0)
                )
                if self._remove_channel_epoch.get(gid, 0) <= read_started_seq and rem_ver_ok:
                    raw_leave_ver = row.get("leave_applied_version")
                    if isinstance(raw_leave_ver, int):
                        raw_leave_enabled = row.get("leave_applied_enabled")
                        raw_leave_ch = row.get("leave_applied_channel_id")
                        if raw_leave_enabled is None:
                            leave_enabled = bool(
                                str(raw_leave_ch if raw_leave_ch is not None else (row.get("member_remove_channel") or "")).strip()
                            )
                        else:
                            leave_enabled = bool(raw_leave_enabled)
                        effective_leave_ch = (
                            str(raw_leave_ch if raw_leave_ch is not None else (row.get("member_remove_channel") or "")).strip()
                            if leave_enabled
                            else ""
                        )
                        existing["member_remove_channel"] = effective_leave_ch
                        existing["leave_applied_version"] = raw_leave_ver
                        existing.pop("leave_updated_by", None)
                    elif "member_remove_channel" in row and row["member_remove_channel"] is not None:
                        existing["member_remove_channel"] = str(row.get("member_remove_channel", "") or "").strip()
                        existing.pop("leave_applied_version", None)
                        existing.pop("leave_updated_by", None)
                    if isinstance(raw_rem_ver, int) and raw_rem_ver > self._remove_db_version.get(gid, 0):
                        self._remove_db_version[gid] = raw_rem_ver

                applied_ver = row.get("applied_version")
                local_ver = existing.get("applied_version")
                if isinstance(applied_ver, int):
                    welcome_mutated_since_read = self._welcome_epoch.get(gid, 0) > read_started_seq
                    should_apply_welcome = (
                        not welcome_mutated_since_read
                    ) or (
                        welcome_mutated_since_read
                        and isinstance(local_ver, int)
                        and applied_ver > local_ver
                    )
                    if should_apply_welcome:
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

            for gid, raw_entry in list(merged.items()):
                if gid in seen_gids or not isinstance(raw_entry, dict):
                    continue
                if (
                    self._remove_channel_epoch.get(gid, 0) <= read_started_seq
                    and "leave_applied_version" in raw_entry
                    and raw_entry.get("leave_updated_by") != "discord-slash"
                ):
                    cleaned = dict(raw_entry)
                    cleaned["member_remove_channel"] = ""
                    cleaned.pop("leave_applied_version", None)
                    cleaned.pop("leave_updated_by", None)
                    merged[gid] = cleaned
                    changed = True

            self._cache = merged
            self._supabase_hydrated = True
            if changed:
                try:
                    self._write_atomic_unlocked(merged)
                except OSError:
                    pass
            return True

    def _ensure_loaded(self) -> Dict[str, Dict[str, Any]]:
        need_hydrate = False
        with self._lock:
            if self._cache is None:
                self._cache = self._load_local_file_unlocked()
                need_hydrate = self.supabase_client.is_configured and not self._supabase_hydrated
            elif self.supabase_client.is_configured and not self._supabase_hydrated:
                need_hydrate = True

        if need_hydrate:
            self.hydrate_from_supabase()

        with self._lock:
            return self._ensure_local_loaded_unlocked()

    def peek_has_join_channel(self, guild_id: int | str) -> Optional[bool]:
        """
        Non-blocking check used before acknowledging a Discord interaction:
        returns `None` if remote Supabase hydration has not occurred yet so the caller can
        `defer()` the Discord interaction first before performing network I/O.
        """
        with self._lock:
            if self.supabase_client.is_configured and not self._supabase_hydrated:
                return None
            data = self._ensure_local_loaded_unlocked()
            cfg = self._parse_guild_entry(str(guild_id), data.get(str(guild_id)))
            return bool(cfg and cfg.channel_id)

    def peek_has_remove_channel(self, guild_id: int | str) -> Optional[bool]:
        """
        Non-blocking check used before acknowledging a Discord interaction:
        returns `None` if remote Supabase hydration has not occurred yet.
        """
        with self._lock:
            if self.supabase_client.is_configured and not self._supabase_hydrated:
                return None
            data = self._ensure_local_loaded_unlocked()
            cfg = self._parse_guild_entry(str(guild_id), data.get(str(guild_id)))
            return bool(cfg and cfg.remove_channel_id)

    @staticmethod
    def _parse_guild_entry(key: str, entry: Any) -> Optional[GuildWelcomeConfig]:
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

        raw_leave_ver = entry.get("leave_applied_version")
        leave_applied_ver = int(raw_leave_ver) if isinstance(raw_leave_ver, int) else None
        raw_leave_by = entry.get("leave_updated_by")
        leave_updated_by = str(raw_leave_by).strip() if isinstance(raw_leave_by, str) and raw_leave_by.strip() else None

        return GuildWelcomeConfig(
            guild_id=key,
            enabled=enabled,
            channel_id=join_ch,
            remove_channel_id=remove_ch,
            welcome_message=welcome_msg,
            applied_version=applied_ver,
            leave_applied_version=leave_applied_ver,
            leave_updated_by=leave_updated_by,
        )

    def get_guild_config(self, guild_id: int | str) -> Optional[GuildWelcomeConfig]:
        data = self._ensure_loaded()
        with self._lock:
            key = str(guild_id)
            return self._parse_guild_entry(key, data.get(key))

    def has_join_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.channel_id)

    def has_remove_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.remove_channel_id)

    def try_set_join_channel(self, guild_id: int | str, channel_id: int | str) -> JoinChannelUpdateResult:
        """
        Attempts to update the join welcome channel via `/set_join_ch`.
        - Reads `base_version` under `_lock`, performs Supabase RPC outside `_lock`, then re-acquires `_lock`,
          bumps `_welcome_epoch[key]`, and updates ONLY `guild_id` on the latest cache.
        - If rejected (e.g. a Pending version exists on the Web Portal), preserves the confirmed `applied_*`
          channel and returns `applied=False` with a user-facing reason.
        """
        self._ensure_loaded()
        key = str(guild_id)
        ch_str = str(channel_id).strip()
        target_enabled = bool(ch_str)
        target_ch = ch_str if target_enabled else ""

        with self._lock:
            initial_cache = self._ensure_local_loaded_unlocked()
            prev_ver = (initial_cache.get(key) or {}).get("applied_version")
            base_version = int(prev_ver) if isinstance(prev_ver, int) else 0
            rpc_started_seq = self._mutation_seq

        client = self.supabase_client
        if client.is_configured:
            try:
                db_row = client.apply_slash_join_channel_atomic(
                    guild_id=key,
                    channel_id=ch_str,
                    expected_base_version=base_version,
                )
            except Exception:
                return JoinChannelUpdateResult(
                    applied=False,
                    reason="此次設定未套用：無法連線更新雲端歡迎設定，已保留原生效頻道。",
                    config=self.get_guild_config(key),
                    reason_key="store.join.network_error",
                )

            if db_row is None:
                return JoinChannelUpdateResult(
                    applied=False,
                    reason="此次設定未套用：雲端未回傳有效設定結果，已保留原生效頻道。",
                    config=self.get_guild_config(key),
                    reason_key="store.join.empty_response",
                )

            db_applied_ver = db_row.get("applied_version")
            db_latest_status = db_row.get("latest_status")
            db_applied_ch = str(db_row.get("applied_channel_id") or "").strip()
            db_applied_enabled = bool(db_row.get("applied_enabled"))

            accepted = (
                db_latest_status == "Applied"
                and isinstance(db_applied_ver, int)
                and db_applied_ver > base_version
                and db_applied_enabled == target_enabled
                and db_applied_ch == target_ch
            )

            with self._lock:
                latest_cache = self._ensure_local_loaded_unlocked()
                data = copy.deepcopy(latest_cache)
                existing_entry = data.get(key)
                entry = dict(existing_entry or {"member_join_channel": "", "member_remove_channel": ""})
                current_local_ver = entry.get("applied_version")

                if accepted:
                    if not isinstance(current_local_ver, int) or int(db_applied_ver) >= current_local_ver:
                        entry["member_join_channel"] = db_applied_ch if db_applied_enabled else ""
                        entry["welcome_enabled"] = db_applied_enabled
                        raw_msg = db_row.get("applied_welcome_message")
                        entry["welcome_message"] = (
                            raw_msg if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE
                        )
                        entry["applied_version"] = int(db_applied_ver)
                        self._bump_welcome_epoch_unlocked(key)
                    if (
                        not str(entry.get("member_remove_channel", "") or "").strip()
                        and self._remove_channel_epoch.get(key, 0) <= rpc_started_seq
                    ):
                        rem_from_db = str(db_row.get("member_remove_channel", "") or "").strip()
                        if rem_from_db:
                            entry["member_remove_channel"] = rem_from_db
                    data[key] = entry
                    if data != latest_cache:
                        self._write_atomic_unlocked(data)
                        self._cache = data
                    return JoinChannelUpdateResult(
                        applied=True,
                        reason=None,
                        config=self._parse_guild_entry(key, self._cache.get(key)),
                    )

                # Rejected by Supabase: keep/reconcile ONLY confirmed `applied_*` fields (never write `ch_str`!)
                if isinstance(db_applied_ver, int):
                    if not isinstance(current_local_ver, int) or db_applied_ver >= current_local_ver:
                        entry["welcome_enabled"] = db_applied_enabled
                        entry["member_join_channel"] = db_applied_ch if db_applied_enabled else ""
                        raw_msg = db_row.get("applied_welcome_message")
                        entry["welcome_message"] = (
                            raw_msg if (isinstance(raw_msg, str) and raw_msg.strip()) else DEFAULT_WELCOME_MESSAGE
                        )
                        entry["applied_version"] = db_applied_ver
                    if (
                        not str(entry.get("member_remove_channel", "") or "").strip()
                        and self._remove_channel_epoch.get(key, 0) <= rpc_started_seq
                    ):
                        rem_from_db = str(db_row.get("member_remove_channel", "") or "").strip()
                        if rem_from_db:
                            entry["member_remove_channel"] = rem_from_db
                    data[key] = entry
                elif existing_entry is not None and not isinstance(current_local_ver, int):
                    entry["welcome_enabled"] = False
                    entry["member_join_channel"] = ""
                    entry.pop("applied_version", None)
                    if (
                        not str(entry.get("member_remove_channel", "") or "").strip()
                        and self._remove_channel_epoch.get(key, 0) <= rpc_started_seq
                    ):
                        rem_from_db = str(db_row.get("member_remove_channel", "") or "").strip()
                        if rem_from_db:
                            entry["member_remove_channel"] = rem_from_db
                    data[key] = entry

                if data != latest_cache:
                    self._write_atomic_unlocked(data)
                    self._cache = data

                if db_latest_status == "Pending":
                    reject_reason = "此次設定未套用：管理頁目前有待套用的歡迎設定版本，已保留原生效頻道。"
                    reject_key = "store.join.pending_exists"
                else:
                    reject_reason = "此次設定未套用：雲端歡迎設定已有較新版本，已保留目前生效頻道，請重新確認後再試。"
                    reject_key = "store.join.newer_version"

                return JoinChannelUpdateResult(
                    applied=False,
                    reason=reject_reason,
                    config=self._parse_guild_entry(key, self._cache.get(key)),
                    reason_key=reject_key,
                )

        # Offline / local-JSON-only mode (Supabase not configured)
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
            local_prev = entry.get("applied_version")
            local_base = int(local_prev) if isinstance(local_prev, int) else 0

            entry["member_join_channel"] = target_ch
            entry["welcome_enabled"] = target_enabled
            if "welcome_message" not in entry or not str(entry.get("welcome_message", "")).strip():
                entry["welcome_message"] = DEFAULT_WELCOME_MESSAGE
            entry["applied_version"] = local_base + 1

            data[key] = entry
            self._bump_welcome_epoch_unlocked(key)
            self._write_atomic_unlocked(data)
            self._cache = data
            return JoinChannelUpdateResult(
                applied=True,
                reason=None,
                config=self._parse_guild_entry(key, self._cache.get(key)),
            )

    def set_join_channel(self, guild_id: int | str, channel_id: int | str) -> Optional[GuildWelcomeConfig]:
        return self.try_set_join_channel(guild_id, channel_id).config

    def try_set_remove_channel(self, guild_id: int | str, channel_id: int | str) -> RemoveChannelUpdateResult:
        """
        Updates ONLY `member_remove_channel` via atomic column-scoped RPC in Supabase (outside `_lock`),
        then validates the committed `remove_channel_version` (with a safe authoritative DB fallback for
        legacy 204/void RPC responses) under `_lock` so out-of-order responses from two concurrent
        `/set_remove_ch` calls on the same guild never overwrite the newer committed value in `_cache` or JSON.
        """
        key = str(guild_id)
        remove_ch = str(channel_id).strip()

        with self._lock:
            call_started_seq = self._mutation_seq
            call_started_remove_epoch = self._remove_channel_epoch.get(key, 0)

        client = self.supabase_client
        db_row: Optional[Dict[str, Any]] = None
        if client.is_configured:
            try:
                db_row = client.set_remove_channel_atomic(key, remove_ch)
            except Exception:
                return RemoveChannelUpdateResult(
                    applied=False,
                    reason="此次設定未套用：無法連線更新雲端離開通知頻道，已保留原設定。",
                    config=self.get_guild_config(key),
                    reason_key="store.remove.network_error",
                )

            if isinstance(db_row, dict) and db_row.get("leave_latest_status") == "Pending":
                with self._lock:
                    latest_cache = self._ensure_local_loaded_unlocked()
                    data = copy.deepcopy(latest_cache)
                    entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})

                    raw_lver = db_row.get("leave_applied_version")
                    raw_rem_ver = db_row.get("remove_channel_version")
                    current_local_lver = entry.get("leave_applied_version")
                    current_db_ver = self._remove_db_version.get(key, 0)
                    remove_mutated_in_flight = self._remove_channel_epoch.get(key, 0) > call_started_seq
                    rem_db_ver_ok = not isinstance(raw_rem_ver, int) or raw_rem_ver >= current_db_ver

                    if isinstance(raw_lver, int):
                        should_reconcile_rejected = rem_db_ver_ok and (
                            (
                                not remove_mutated_in_flight
                                and (not isinstance(current_local_lver, int) or raw_lver >= current_local_lver)
                            )
                            or (
                                isinstance(current_local_lver, int)
                                and raw_lver > current_local_lver
                            )
                        )
                    else:
                        should_reconcile_rejected = (
                            rem_db_ver_ok
                            and not remove_mutated_in_flight
                            and not isinstance(current_local_lver, int)
                        )

                    if should_reconcile_rejected:
                        if isinstance(raw_lver, int):
                            raw_leave_enabled = db_row.get("leave_applied_enabled")
                            raw_leave_ch = db_row.get("leave_applied_channel_id")
                            if raw_leave_enabled is None:
                                confirmed_rem = str(db_row.get("member_remove_channel", "") or "").strip()
                            else:
                                confirmed_rem = (
                                    str(
                                        raw_leave_ch
                                        if raw_leave_ch is not None
                                        else (db_row.get("member_remove_channel") or "")
                                    ).strip()
                                    if bool(raw_leave_enabled)
                                    else ""
                                )
                            entry["member_remove_channel"] = confirmed_rem
                            entry["leave_applied_version"] = raw_lver
                        else:
                            confirmed_rem = str(db_row.get("member_remove_channel", "") or "").strip()
                            entry["member_remove_channel"] = confirmed_rem
                        if isinstance(raw_rem_ver, int) and raw_rem_ver > current_db_ver:
                            self._remove_db_version[key] = raw_rem_ver
                        data[key] = entry
                        if data != latest_cache:
                            self._write_atomic_unlocked(data)
                            self._cache = data

                    return RemoveChannelUpdateResult(
                        applied=False,
                        reason="此次設定未套用：管理頁目前有待套用的離開通知設定版本，已保留原離開通知頻道。",
                        config=self._parse_guild_entry(key, self._ensure_local_loaded_unlocked().get(key)),
                        reason_key="store.remove.pending_exists",
                    )

            db_rem_ver = db_row.get("remove_channel_version") if isinstance(db_row, dict) else None
            if isinstance(db_rem_ver, int):
                with self._lock:
                    latest_cache = self._ensure_local_loaded_unlocked()
                    current_db_ver = self._remove_db_version.get(key, 0)
                    raw_lver = db_row.get("leave_applied_version")
                    current_local_lver = (latest_cache.get(key) or {}).get("leave_applied_version")
                    if db_rem_ver < current_db_ver or (
                        isinstance(raw_lver, int)
                        and isinstance(current_local_lver, int)
                        and raw_lver < current_local_lver
                    ):
                        return RemoveChannelUpdateResult(
                            applied=True,
                            reason=None,
                            config=self._parse_guild_entry(key, latest_cache.get(key)),
                        )

                    effective_rem = str(db_row.get("member_remove_channel", remove_ch) or "").strip()
                    data = copy.deepcopy(latest_cache)
                    entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
                    entry["member_remove_channel"] = effective_rem
                    raw_lver = db_row.get("leave_applied_version")
                    if isinstance(raw_lver, int):
                        entry["leave_applied_version"] = raw_lver
                    data[key] = entry
                    self._remove_db_version[key] = db_rem_ver
                    self._bump_remove_epoch_unlocked(key)
                    self._write_atomic_unlocked(data)
                    self._cache = data
                    return RemoveChannelUpdateResult(
                        applied=True,
                        reason=None,
                        config=self._parse_guild_entry(key, self._cache.get(key)),
                    )

            # Fallback for legacy 204/void RPC responses when another `/set_remove_ch` finished while we were in flight
            need_reconcile = False
            reconcile_epoch = 0
            with self._lock:
                current_epoch = self._remove_channel_epoch.get(key, 0)
                if current_epoch > call_started_remove_epoch:
                    need_reconcile = True
                    reconcile_epoch = current_epoch

            if need_reconcile:
                fresh_row: Optional[Dict[str, Any]] = None
                try:
                    fresh_row = client.fetch_guild_row(key)
                except Exception:
                    fresh_row = None

                with self._lock:
                    latest_cache = self._ensure_local_loaded_unlocked()
                    if fresh_row is not None and self._remove_channel_epoch.get(key, 0) == reconcile_epoch:
                        authoritative_rem = str(fresh_row.get("member_remove_channel", "") or "").strip()
                        fresh_ver = fresh_row.get("remove_channel_version")
                        if isinstance(fresh_ver, int) and fresh_ver > self._remove_db_version.get(key, 0):
                            self._remove_db_version[key] = fresh_ver
                        existing_rem = str((latest_cache.get(key) or {}).get("member_remove_channel", "") or "").strip()
                        if existing_rem != authoritative_rem:
                            data = copy.deepcopy(latest_cache)
                            entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
                            entry["member_remove_channel"] = authoritative_rem
                            data[key] = entry
                            self._bump_remove_epoch_unlocked(key)
                            self._write_atomic_unlocked(data)
                            self._cache = data
                    return RemoveChannelUpdateResult(
                        applied=True,
                        reason=None,
                        config=self._parse_guild_entry(key, self._ensure_local_loaded_unlocked().get(key)),
                    )

        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
            entry["member_remove_channel"] = remove_ch
            if not client.is_configured:
                prev_lver = entry.get("leave_applied_version")
                base_lver = int(prev_lver) if isinstance(prev_lver, int) else 0
                entry["leave_applied_version"] = base_lver + 1
                entry["leave_updated_by"] = "discord-slash"
            data[key] = entry
            self._bump_remove_epoch_unlocked(key)
            self._write_atomic_unlocked(data)
            self._cache = data
            return RemoveChannelUpdateResult(
                applied=True,
                reason=None,
                config=self._parse_guild_entry(key, self._cache.get(key)),
            )

    def set_remove_channel(self, guild_id: int | str, channel_id: int | str) -> Optional[GuildWelcomeConfig]:
        return self.try_set_remove_channel(guild_id, channel_id).config

    def apply_portal_directive(
        self,
        guild_id: int | str,
        version: int,
        enabled: bool,
        channel_id: str,
        welcome_message: str,
        ack_started_seq: Optional[int] = None,
    ) -> GuildWelcomeConfig:
        """
        Atomically applies a DB-confirmed portal configuration for `guild_id` under `self._lock`
        without altering other guilds or `member_remove_channel`.
        """
        self._ensure_loaded()
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            key = str(guild_id)
            existing = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})

            current_ver = existing.get("applied_version")
            if (
                ack_started_seq is not None
                and self._welcome_epoch.get(key, 0) > ack_started_seq
                and isinstance(current_ver, int)
                and current_ver > int(version)
            ):
                return self._parse_guild_entry(key, existing)  # type: ignore[return-value]

            normalized_msg = welcome_message.strip() if welcome_message.strip() else DEFAULT_WELCOME_MESSAGE
            normalized_ch = str(channel_id).strip() if enabled else ""

            existing["welcome_enabled"] = bool(enabled)
            existing["member_join_channel"] = normalized_ch
            existing["welcome_message"] = normalized_msg
            existing["applied_version"] = int(version)
            if "member_remove_channel" not in existing:
                existing["member_remove_channel"] = ""

            data[key] = existing
            self._bump_welcome_epoch_unlocked(key)
            if ack_started_seq is not None:
                self._cache = data
                try:
                    self._write_atomic_unlocked(data)
                except OSError:
                    pass
            else:
                self._write_atomic_unlocked(data)
                self._cache = data
            return self._parse_guild_entry(key, self._cache.get(key))  # type: ignore[return-value]

    def apply_portal_leave_directive(
        self,
        guild_id: int | str,
        version: int,
        enabled: bool,
        channel_id: str,
        ack_started_seq: Optional[int] = None,
    ) -> GuildWelcomeConfig:
        """
        Atomically applies a DB-confirmed portal leave-notification directive for `guild_id` under `self._lock`
        without altering other guilds or welcome message settings.
        """
        self._ensure_loaded()
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            key = str(guild_id)
            existing = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})

            current_ver = existing.get("leave_applied_version")
            if (
                ack_started_seq is not None
                and self._remove_channel_epoch.get(key, 0) > ack_started_seq
                and isinstance(current_ver, int)
                and current_ver > int(version)
            ):
                return self._parse_guild_entry(key, existing)  # type: ignore[return-value]

            normalized_ch = str(channel_id or "").strip() if enabled else ""
            existing["member_remove_channel"] = normalized_ch
            existing["leave_applied_version"] = int(version)
            existing.pop("leave_updated_by", None)

            data[key] = existing
            self._bump_remove_epoch_unlocked(key)
            if ack_started_seq is not None:
                self._cache = data
                try:
                    self._write_atomic_unlocked(data)
                except OSError:
                    pass
            else:
                self._write_atomic_unlocked(data)
                self._cache = data
            return self._parse_guild_entry(key, self._cache.get(key))  # type: ignore[return-value]

    def reconcile_authoritative_leave(
        self,
        leave_items: List[Dict[str, Any]],
        read_started_seq: Optional[int] = None,
    ) -> None:
        if not leave_items:
            return

        self._ensure_loaded()
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            changed = False

            for item in leave_items:
                gid = str(item.get("guildId", "") or "").strip()
                if not gid.isdigit():
                    continue

                has_applied = item.get("hasAppliedConfig")
                remote_ver = int(item.get("version", 0) or 0)
                if has_applied is None:
                    has_applied = remote_ver > 0

                existing = dict(data.get(gid) or {"member_join_channel": "", "member_remove_channel": ""})
                local_ver = existing.get("leave_applied_version")
                remove_mutated_since_read = (
                    read_started_seq is not None and self._remove_channel_epoch.get(gid, 0) > read_started_seq
                )

                if not has_applied:
                    if remove_mutated_since_read:
                        continue
                    cur_rem = str(existing.get("member_remove_channel", "") or "").strip()
                    if cur_rem or "leave_applied_version" in existing or "leave_updated_by" in existing:
                        existing["member_remove_channel"] = ""
                        existing.pop("leave_applied_version", None)
                        existing.pop("leave_updated_by", None)
                        self._bump_remove_epoch_unlocked(gid)
                        data[gid] = existing
                        changed = True
                    continue

                if remote_ver <= 0:
                    continue

                if remove_mutated_since_read and isinstance(local_ver, int) and local_ver >= remote_ver:
                    continue

                enabled = bool(item.get("enabled", False))
                ch_id = str(item.get("channelId", "") or "").strip() if enabled else ""
                cur_rem = str(existing.get("member_remove_channel", "") or "").strip()
                if cur_rem == ch_id and local_ver == remote_ver and existing.get("leave_updated_by") is None:
                    continue

                existing["member_remove_channel"] = ch_id
                existing["leave_applied_version"] = remote_ver
                existing.pop("leave_updated_by", None)
                self._bump_remove_epoch_unlocked(gid)
                data[gid] = existing
                changed = True

            if changed:
                self._cache = data
                try:
                    self._write_atomic_unlocked(data)
                except OSError:
                    pass

    def reconcile_authoritative_applied(
        self,
        applied_items: List[Dict[str, Any]],
        read_started_seq: Optional[int] = None,
    ) -> None:
        """
        Ensures a restarted Bot container adopts any newer `AppliedConfig` returned by the Web Portal's
        Supabase store under `self._lock` without clobbering newer local versions, concurrent
        `/set_remove_ch` updates, or other guilds.
        """
        if not applied_items:
            return

        self._ensure_loaded()
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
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

                remove_mutated_since_read = (
                    read_started_seq is not None and self._remove_channel_epoch.get(gid, 0) > read_started_seq
                )
                if (
                    not remove_mutated_since_read
                    and rem_ch
                    and not str(existing.get("member_remove_channel", "") or "").strip()
                ):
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
                self._bump_welcome_epoch_unlocked(gid)

                data[gid] = existing
                changed = True

            if changed:
                self._cache = data
                try:
                    self._write_atomic_unlocked(data)
                except OSError:
                    pass

    def _write_atomic_unlocked(self, data: Dict[str, Dict[str, Any]]) -> None:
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
