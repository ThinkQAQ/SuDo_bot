import copy
import json
import os
import re
import tempfile
from dataclasses import dataclass
from typing import Any, Dict, Optional

DEFAULT_WELCOME_MESSAGE = "Welcome {user}!"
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
    Preserves existing `member_join_channel` and `member_remove_channel` keys while supporting
    `welcome_enabled`, `welcome_message`, and `applied_version`.
    """

    def __init__(self, file_path: Optional[str] = None):
        self._file_path = file_path or os.getenv("WELCOME_CONFIG_PATH", "json/member_welcome.json")
        self._cache: Optional[Dict[str, Dict[str, Any]]] = None

    @property
    def file_path(self) -> str:
        return self._file_path

    def reload(self) -> Dict[str, Dict[str, Any]]:
        if not os.path.exists(self._file_path):
            self._cache = {}
            return self._cache

        with open(self._file_path, "r", encoding="utf-8") as f:
            content = f.read().strip()
            if not content:
                self._cache = {}
                return self._cache
            loaded = json.loads(content)
            if not isinstance(loaded, dict):
                raise ValueError("member_welcome.json root must be a JSON object")
            self._cache = loaded
            return self._cache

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
        entry["member_join_channel"] = str(channel_id)
        entry["welcome_enabled"] = bool(str(channel_id).strip())
        if "welcome_message" not in entry or not str(entry.get("welcome_message", "")).strip():
            entry["welcome_message"] = DEFAULT_WELCOME_MESSAGE
        data[key] = entry
        self._write_atomic(data)
        self._cache = data
        return self.get_guild_config(key)  # type: ignore[return-value]

    def set_remove_channel(self, guild_id: int | str, channel_id: int | str) -> GuildWelcomeConfig:
        data = copy.deepcopy(self._ensure_loaded())
        key = str(guild_id)
        entry = dict(data.get(key) or {"member_join_channel": "", "member_remove_channel": ""})
        entry["member_remove_channel"] = str(channel_id)
        data[key] = entry
        self._write_atomic(data)
        self._cache = data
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
