import copy
import json
import os
import tempfile
import threading
from dataclasses import dataclass
from typing import Any, Dict, List, Optional

from util.supabase_welcome import SupabaseWelcomeClient


@dataclass(frozen=True)
class GuildMessageLogConfig:
    guild_id: str
    edit_channel_id: str
    delete_channel_id: str
    ignored_channel_ids: tuple[str, ...]
    applied_version: Optional[int]
    updated_by: Optional[str] = None


@dataclass(frozen=True)
class MessageLogUpdateResult:
    applied: bool
    reason: Optional[str]
    changed: bool
    config: Optional[GuildMessageLogConfig]
    reason_key: Optional[str] = None


def _normalize_channel_list(raw: Any) -> List[str]:
    result: List[str] = []
    seen = set()
    if isinstance(raw, (list, tuple)):
        for item in raw:
            val = str(item or "").strip()
            if val and val not in seen:
                seen.add(val)
                result.append(val)
    return result


class MsgManageStore:
    """
    Thread-safe, per-guild isolated storage for message edit/delete log settings shared across
    Discord slash commands (`/set_msg_edit_ch`, `/set_msg_delete_ch`, `/set_non_listening_msg_ch`,
    `/remove_non_listening_msg_ch`, `/list_msg_manage_setting`), message event listeners, and `PortalSync`.
    """

    def __init__(
        self,
        file_path: Optional[str] = None,
        supabase_client: Optional[SupabaseWelcomeClient] = None,
    ):
        self._file_path = file_path or os.getenv("MSG_MANAGE_CONFIG_PATH", "json/msg_manage_setting.json")
        self._supabase = supabase_client
        self._lock = threading.RLock()
        self._cache: Optional[Dict[str, Dict[str, Any]]] = None
        self._supabase_hydrated = False
        self._mutation_seq = 0
        self._guild_epoch: Dict[str, int] = {}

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

    def _bump_epoch_unlocked(self, guild_key: str) -> int:
        self._mutation_seq += 1
        self._guild_epoch[guild_key] = self._mutation_seq
        return self._mutation_seq

    def _load_local_file_unlocked(self) -> Dict[str, Dict[str, Any]]:
        local_data: Dict[str, Dict[str, Any]] = {}
        if os.path.exists(self._file_path):
            with open(self._file_path, "r", encoding="utf-8") as f:
                content = f.read().strip()
                if content:
                    loaded = json.loads(content)
                    if not isinstance(loaded, dict):
                        raise ValueError("msg_manage_setting.json root must be a JSON object")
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
        client = self.supabase_client
        if not client.is_configured:
            return False

        with self._lock:
            read_started_seq = self._mutation_seq

        try:
            rows = client.fetch_all_message_log_rows()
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

                existing = dict(
                    merged.get(gid)
                    or {
                        "msg_edit_channel_id": "",
                        "msg_delete_channel_id": "",
                        "non-listening_channel": [],
                    }
                )
                local_ver = existing.get("applied_version")
                mutated_since_read = self._guild_epoch.get(gid, 0) > read_started_seq
                applied_ver = row.get("applied_version")

                if isinstance(applied_ver, int):
                    should_apply = (not mutated_since_read) or (
                        isinstance(local_ver, int) and applied_ver > local_ver
                    )
                    if should_apply:
                        existing["msg_edit_channel_id"] = str(row.get("applied_edit_channel_id", "") or "").strip()
                        existing["msg_delete_channel_id"] = str(row.get("applied_delete_channel_id", "") or "").strip()
                        existing["non-listening_channel"] = _normalize_channel_list(
                            row.get("applied_ignored_channel_ids")
                        )
                        existing["applied_version"] = applied_ver
                        existing.pop("updated_by", None)
                elif not mutated_since_read:
                    existing["msg_edit_channel_id"] = ""
                    existing["msg_delete_channel_id"] = ""
                    existing["non-listening_channel"] = []
                    existing.pop("applied_version", None)
                    existing.pop("updated_by", None)

                if merged.get(gid) != existing:
                    merged[gid] = existing
                    changed = True

            for gid, raw_entry in list(merged.items()):
                if gid in seen_gids or not isinstance(raw_entry, dict):
                    continue
                if (
                    self._guild_epoch.get(gid, 0) <= read_started_seq
                    and "applied_version" in raw_entry
                    and raw_entry.get("updated_by") != "discord-slash"
                ):
                    cleaned = {
                        "msg_edit_channel_id": "",
                        "msg_delete_channel_id": "",
                        "non-listening_channel": [],
                    }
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

    def peek_is_ready(self) -> bool:
        with self._lock:
            if self.supabase_client.is_configured and not self._supabase_hydrated:
                return False
            return True

    def peek_has_edit_channel(self, guild_id: int | str) -> Optional[bool]:
        with self._lock:
            if self.supabase_client.is_configured and not self._supabase_hydrated:
                return None
            data = self._ensure_local_loaded_unlocked()
            cfg = self._parse_guild_entry(str(guild_id), data.get(str(guild_id)))
            return bool(cfg and cfg.edit_channel_id)

    def peek_has_delete_channel(self, guild_id: int | str) -> Optional[bool]:
        with self._lock:
            if self.supabase_client.is_configured and not self._supabase_hydrated:
                return None
            data = self._ensure_local_loaded_unlocked()
            cfg = self._parse_guild_entry(str(guild_id), data.get(str(guild_id)))
            return bool(cfg and cfg.delete_channel_id)

    @staticmethod
    def _parse_guild_entry(key: str, entry: Any) -> Optional[GuildMessageLogConfig]:
        if not isinstance(entry, dict):
            return None

        edit_ch = str(entry.get("msg_edit_channel_id", "") or "").strip()
        del_ch = str(entry.get("msg_delete_channel_id", "") or "").strip()
        ignored = tuple(_normalize_channel_list(entry.get("non-listening_channel")))
        raw_ver = entry.get("applied_version")
        applied_ver = int(raw_ver) if isinstance(raw_ver, int) else None
        raw_by = entry.get("updated_by")
        updated_by = str(raw_by).strip() if isinstance(raw_by, str) and raw_by.strip() else None

        return GuildMessageLogConfig(
            guild_id=key,
            edit_channel_id=edit_ch,
            delete_channel_id=del_ch,
            ignored_channel_ids=ignored,
            applied_version=applied_ver,
            updated_by=updated_by,
        )

    def get_guild_config(self, guild_id: int | str) -> Optional[GuildMessageLogConfig]:
        data = self._ensure_loaded()
        with self._lock:
            key = str(guild_id)
            return self._parse_guild_entry(key, data.get(key))

    def has_edit_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.edit_channel_id)

    def has_delete_channel(self, guild_id: int | str) -> bool:
        cfg = self.get_guild_config(guild_id)
        return bool(cfg and cfg.delete_channel_id)

    def _apply_slash_mutation(self, guild_id: int | str, op: str, channel_id: int | str) -> MessageLogUpdateResult:
        self._ensure_loaded()
        key = str(guild_id)
        ch_str = str(channel_id or "").strip()

        with self._lock:
            call_started_seq = self._mutation_seq
            before_cache = self._ensure_local_loaded_unlocked()
            before_entry = before_cache.get(key) or {}
            before_ver = before_entry.get("applied_version")
            base_version = int(before_ver) if isinstance(before_ver, int) else 0
            before_ignored = set(_normalize_channel_list(before_entry.get("non-listening_channel")))

        if op == "remove_ignored" and not self.supabase_client.is_configured and ch_str not in before_ignored:
            return MessageLogUpdateResult(
                applied=True,
                reason=None,
                changed=False,
                config=self.get_guild_config(key),
            )

        client = self.supabase_client
        if client.is_configured:
            if op == "remove_ignored":
                try:
                    current_row = client.fetch_message_log_row(key)
                except Exception:
                    return MessageLogUpdateResult(
                        applied=False,
                        reason="此次設定未套用：無法連線讀取雲端訊息紀錄設定，請稍後再試。",
                        changed=False,
                        config=self.get_guild_config(key),
                        reason_key="store.msg_log.read_error",
                    )
                remote_ignored = set(
                    _normalize_channel_list((current_row or {}).get("applied_ignored_channel_ids"))
                )
                if ch_str not in remote_ignored:
                    return MessageLogUpdateResult(
                        applied=True,
                        reason=None,
                        changed=False,
                        config=self.get_guild_config(key),
                    )

            try:
                db_row = client.apply_slash_message_log_mutation_atomic(
                    guild_id=key,
                    op=op,
                    channel_id=ch_str,
                )
            except Exception:
                return MessageLogUpdateResult(
                    applied=False,
                    reason="此次設定未套用：無法連線更新雲端訊息紀錄設定，已保留原設定。",
                    changed=False,
                    config=self.get_guild_config(key),
                    reason_key="store.msg_log.network_error",
                )

            if db_row is None:
                return MessageLogUpdateResult(
                    applied=False,
                    reason="此次設定未套用：雲端未回傳有效設定結果，已保留原設定。",
                    changed=False,
                    config=self.get_guild_config(key),
                    reason_key="store.msg_log.empty_response",
                )

            db_latest_status = db_row.get("latest_status")
            db_applied_ver = db_row.get("applied_version")
            accepted = (
                db_latest_status == "Applied"
                and isinstance(db_applied_ver, int)
                and db_applied_ver > base_version
            )

            with self._lock:
                latest_cache = self._ensure_local_loaded_unlocked()
                data = copy.deepcopy(latest_cache)
                existing_entry = data.get(key)
                entry = dict(
                    existing_entry
                    or {
                        "msg_edit_channel_id": "",
                        "msg_delete_channel_id": "",
                        "non-listening_channel": [],
                    }
                )
                current_local_ver = entry.get("applied_version")
                mutated_in_flight = self._guild_epoch.get(key, 0) > call_started_seq

                should_update_entry = isinstance(db_applied_ver, int) and (
                    (
                        (accepted or not mutated_in_flight)
                        and (not isinstance(current_local_ver, int) or db_applied_ver >= current_local_ver)
                    )
                    or (
                        isinstance(current_local_ver, int)
                        and db_applied_ver > current_local_ver
                    )
                )
                if should_update_entry:
                    entry["msg_edit_channel_id"] = str(db_row.get("applied_edit_channel_id", "") or "").strip()
                    entry["msg_delete_channel_id"] = str(db_row.get("applied_delete_channel_id", "") or "").strip()
                    entry["non-listening_channel"] = _normalize_channel_list(
                        db_row.get("applied_ignored_channel_ids")
                    )
                    entry["applied_version"] = int(db_applied_ver)
                    if accepted:
                        self._bump_epoch_unlocked(key)
                    data[key] = entry

                if data != latest_cache:
                    self._write_atomic_unlocked(data)
                    self._cache = data

                if accepted:
                    return MessageLogUpdateResult(
                        applied=True,
                        reason=None,
                        changed=True,
                        config=self._parse_guild_entry(key, self._ensure_local_loaded_unlocked().get(key)),
                    )

                if db_latest_status == "Pending":
                    reject_reason = "此次設定未套用：管理頁目前有待套用的訊息紀錄設定版本，已保留原生效設定。"
                    reject_key = "store.msg_log.pending_exists"
                else:
                    reject_reason = "此次設定未套用：雲端訊息紀錄設定已有較新版本，請重新確認後再試。"
                    reject_key = "store.msg_log.newer_version"
                return MessageLogUpdateResult(
                    applied=False,
                    reason=reject_reason,
                    changed=False,
                    config=self._parse_guild_entry(key, self._ensure_local_loaded_unlocked().get(key)),
                    reason_key=reject_key,
                )

        # Offline / local-JSON-only mode
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            entry = dict(
                data.get(key)
                or {
                    "msg_edit_channel_id": "",
                    "msg_delete_channel_id": "",
                    "non-listening_channel": [],
                }
            )
            local_prev = entry.get("applied_version")
            local_base = int(local_prev) if isinstance(local_prev, int) else 0
            ignored_list = _normalize_channel_list(entry.get("non-listening_channel"))
            changed = True

            if op == "set_edit":
                entry["msg_edit_channel_id"] = ch_str
            elif op == "set_delete":
                entry["msg_delete_channel_id"] = ch_str
            elif op == "add_ignored":
                if ch_str and ch_str not in ignored_list:
                    ignored_list.append(ch_str)
                entry["non-listening_channel"] = ignored_list
            elif op == "remove_ignored":
                if ch_str in ignored_list:
                    ignored_list.remove(ch_str)
                    entry["non-listening_channel"] = ignored_list
                else:
                    changed = False

            if changed:
                entry["non-listening_channel"] = _normalize_channel_list(entry.get("non-listening_channel"))
                entry["applied_version"] = local_base + 1
                entry["updated_by"] = "discord-slash"
                data[key] = entry
                self._bump_epoch_unlocked(key)
                self._write_atomic_unlocked(data)
                self._cache = data

            return MessageLogUpdateResult(
                applied=True,
                reason=None,
                changed=changed,
                config=self._parse_guild_entry(key, self._ensure_local_loaded_unlocked().get(key)),
            )

    def try_set_edit_channel(self, guild_id: int | str, channel_id: int | str) -> MessageLogUpdateResult:
        return self._apply_slash_mutation(guild_id, "set_edit", channel_id)

    def try_set_delete_channel(self, guild_id: int | str, channel_id: int | str) -> MessageLogUpdateResult:
        return self._apply_slash_mutation(guild_id, "set_delete", channel_id)

    def try_add_ignored_channel(self, guild_id: int | str, channel_id: int | str) -> MessageLogUpdateResult:
        return self._apply_slash_mutation(guild_id, "add_ignored", channel_id)

    def try_remove_ignored_channel(self, guild_id: int | str, channel_id: int | str) -> MessageLogUpdateResult:
        return self._apply_slash_mutation(guild_id, "remove_ignored", channel_id)

    def apply_portal_directive(
        self,
        guild_id: int | str,
        version: int,
        edit_channel_id: str,
        delete_channel_id: str,
        ignored_channel_ids: List[str],
        ack_started_seq: Optional[int] = None,
    ) -> GuildMessageLogConfig:
        self._ensure_loaded()
        with self._lock:
            latest_cache = self._ensure_local_loaded_unlocked()
            data = copy.deepcopy(latest_cache)
            key = str(guild_id)
            existing = data.get(key) or {}
            current_ver = existing.get("applied_version")
            if (
                ack_started_seq is not None
                and self._guild_epoch.get(key, 0) > ack_started_seq
                and isinstance(current_ver, int)
                and current_ver > int(version)
            ):
                return self._parse_guild_entry(key, existing)  # type: ignore[return-value]

            entry = {
                "msg_edit_channel_id": str(edit_channel_id or "").strip(),
                "msg_delete_channel_id": str(delete_channel_id or "").strip(),
                "non-listening_channel": _normalize_channel_list(ignored_channel_ids),
                "applied_version": int(version),
            }
            data[key] = entry
            self._bump_epoch_unlocked(key)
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

    def reconcile_authoritative_applied(
        self,
        applied_items: List[Dict[str, Any]],
        read_started_seq: Optional[int] = None,
    ) -> None:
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

                has_applied = item.get("hasAppliedConfig")
                remote_ver = int(item.get("version", 0) or 0)
                if has_applied is None:
                    has_applied = remote_ver > 0

                existing = dict(
                    data.get(gid)
                    or {
                        "msg_edit_channel_id": "",
                        "msg_delete_channel_id": "",
                        "non-listening_channel": [],
                    }
                )
                local_ver = existing.get("applied_version")
                mutated_since_read = (
                    read_started_seq is not None and self._guild_epoch.get(gid, 0) > read_started_seq
                )

                if not has_applied:
                    if mutated_since_read:
                        continue
                    cur_edit = str(existing.get("msg_edit_channel_id", "") or "").strip()
                    cur_del = str(existing.get("msg_delete_channel_id", "") or "").strip()
                    cur_ign = _normalize_channel_list(existing.get("non-listening_channel"))
                    if cur_edit or cur_del or cur_ign or "applied_version" in existing or "updated_by" in existing:
                        existing["msg_edit_channel_id"] = ""
                        existing["msg_delete_channel_id"] = ""
                        existing["non-listening_channel"] = []
                        existing.pop("applied_version", None)
                        existing.pop("updated_by", None)
                        self._bump_epoch_unlocked(gid)
                        data[gid] = existing
                        changed = True
                    continue

                if remote_ver <= 0:
                    continue

                if mutated_since_read and isinstance(local_ver, int) and local_ver >= remote_ver:
                    continue

                new_edit = str(item.get("editChannelId", "") or "").strip()
                new_del = str(item.get("deleteChannelId", "") or "").strip()
                new_ign = _normalize_channel_list(item.get("ignoredChannelIds"))

                cur_edit = str(existing.get("msg_edit_channel_id", "") or "").strip()
                cur_del = str(existing.get("msg_delete_channel_id", "") or "").strip()
                cur_ign = _normalize_channel_list(existing.get("non-listening_channel"))
                if (
                    cur_edit == new_edit
                    and cur_del == new_del
                    and cur_ign == new_ign
                    and local_ver == remote_ver
                    and existing.get("updated_by") is None
                ):
                    continue

                existing["msg_edit_channel_id"] = new_edit
                existing["msg_delete_channel_id"] = new_del
                existing["non-listening_channel"] = new_ign
                existing["applied_version"] = remote_ver
                existing.pop("updated_by", None)
                self._bump_epoch_unlocked(gid)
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

        fd, tmp_path = tempfile.mkstemp(prefix=".msg_manage_", suffix=".tmp", dir=parent_dir or ".")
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


_default_msg_store: Optional[MsgManageStore] = None


def get_msg_manage_store() -> MsgManageStore:
    global _default_msg_store
    configured_path = os.getenv("MSG_MANAGE_CONFIG_PATH", "json/msg_manage_setting.json")
    if _default_msg_store is None or _default_msg_store.file_path != configured_path:
        _default_msg_store = MsgManageStore(configured_path)
    return _default_msg_store


def set_msg_manage_store(store: Optional[MsgManageStore]) -> None:
    global _default_msg_store
    _default_msg_store = store
