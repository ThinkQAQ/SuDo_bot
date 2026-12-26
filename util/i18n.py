import json
import logging
from pathlib import Path
from typing import Any, Dict, Mapping, Optional
import disnake
from disnake import Localized, ui

_log = logging.getLogger(__name__)

DEFAULT_LOCALE = "zh-TW"
ENGLISH_LOCALE = "en-US"
JAPANESE_LOCALE = "ja"
SAFE_FALLBACK_TEXT = "系統訊息暫時無法顯示，請稍後再試。"

REPO_ROOT = Path(__file__).resolve().parent.parent
I18N_DIR = REPO_ROOT / "i18n"
LOCALES_DIR = I18N_DIR / "locales"
COMMAND_CATALOG_PATH = I18N_DIR / "command_catalog.json"


class _SafeFormatDict(dict):
    def __missing__(self, key: str) -> str:
        return "{" + key + "}"


class I18nManager:
    """
    Shared translation & Discord native localization manager.
    - Supports Traditional Chinese (`zh-TW`), English (`en-US` / `en-GB`), and Japanese (`ja`).
    - Falls back cleanly to `zh-TW` on unsupported locales or missing keys without
      ever exposing raw translation keys or raising formatting exceptions.
    - Separates command identifiers (`command_catalog.json`) from translation keys
      for future Web Portal command-index integration.
    """

    def __init__(
        self,
        locales_dir: Path = LOCALES_DIR,
        catalog_path: Path = COMMAND_CATALOG_PATH,
    ):
        self._locales_dir = Path(locales_dir)
        self._catalog_path = Path(catalog_path)
        self._bundles: Dict[str, Dict[str, str]] = {}
        self._catalog: Dict[str, Any] = {}
        self.reload()

    @property
    def locales_dir(self) -> Path:
        return self._locales_dir

    @property
    def catalog_path(self) -> Path:
        return self._catalog_path

    def reload(self) -> None:
        bundles: Dict[str, Dict[str, str]] = {}
        if self._locales_dir.is_dir():
            for file_path in sorted(self._locales_dir.glob("*.json")):
                data = json.loads(file_path.read_text(encoding="utf-8"))
                if not isinstance(data, dict):
                    raise ValueError(f"Locale file {file_path} must contain a flat JSON object")
                bundles[file_path.stem] = {
                    str(k): str(v) for k, v in data.items() if v is not None
                }
        self._bundles = bundles

        if self._catalog_path.is_file():
            loaded_catalog = json.loads(self._catalog_path.read_text(encoding="utf-8"))
            if isinstance(loaded_catalog, dict):
                self._catalog = loaded_catalog

    def get_bundle(self, locale: str) -> Mapping[str, str]:
        normalized = self.resolve_locale(locale)
        return self._bundles.get(normalized, self._bundles.get(DEFAULT_LOCALE, {}))

    def get_command_catalog(self) -> Dict[str, Any]:
        return dict(self._catalog)

    def resolve_command_display(self, command_id: str, target: Any = None) -> Optional[Dict[str, Any]]:
        """
        Resolves localized command metadata by stable `commandId` (decoupled from translation keys)
        for Portal command-index or diagnostic consumers.
        """
        commands_map = self._catalog.get("commands")
        if not isinstance(commands_map, dict) or command_id not in commands_map:
            return None
        meta = commands_map[command_id]
        locale = self.resolve_locale(target)
        options_out = []
        for opt in meta.get("options") or []:
            choices_out = [
                {
                    "value": ch["value"],
                    "displayName": self.translate(locale, ch["nameId"]),
                }
                for ch in (opt.get("choices") or [])
            ]
            options_out.append(
                {
                    "parameterName": opt["parameterName"],
                    "registeredOptionName": opt["registeredOptionName"],
                    "displayName": self.translate(locale, opt["nameId"]),
                    "description": self.translate(locale, opt["descriptionId"]),
                    "choices": choices_out,
                }
            )
        return {
            "commandId": meta["commandId"],
            "registeredName": meta["registeredName"],
            "displayName": self.translate(locale, meta["nameId"], fallback=meta["registeredName"]),
            "category": meta["category"],
            "requiredPermissions": list(meta.get("requiredPermissions") or []),
            "locale": locale,
            "description": self.translate(locale, meta["descriptionId"]),
            "options": options_out,
        }

    @staticmethod
    def resolve_locale(target: Any = None) -> str:
        raw: Any = target
        if raw is not None and not isinstance(raw, (str, disnake.Locale)):
            raw = getattr(target, "locale", None)

        if isinstance(raw, disnake.Locale):
            code = raw.value
        elif isinstance(raw, str):
            code = raw.strip()
        else:
            return DEFAULT_LOCALE

        lowered = code.lower().replace("_", "-")
        if lowered in ("zh-tw", "zh-hant", "zh-hk", "zh-mo"):
            return DEFAULT_LOCALE
        if lowered == "en" or lowered.startswith("en-"):
            return ENGLISH_LOCALE
        if lowered == "ja" or lowered.startswith("ja-"):
            return JAPANESE_LOCALE
        return DEFAULT_LOCALE

    def translate(
        self,
        target: Any,
        key: Optional[str],
        *,
        fallback: Optional[str] = None,
        **kwargs: Any,
    ) -> str:
        locale = self.resolve_locale(target)
        zh_bundle = self._bundles.get(DEFAULT_LOCALE, {})
        active_bundle = self._bundles.get(locale, zh_bundle)

        template: Optional[str] = None
        if isinstance(key, str) and key:
            template = active_bundle.get(key)
            if not template:
                template = zh_bundle.get(key)

        if not template:
            if isinstance(key, str) and key:
                _log.warning("Missing translation key '%s' (locale=%s); falling back safely.", key, locale)
            if fallback:
                template = fallback
            else:
                template = active_bundle.get("fallback.unknown_message") or zh_bundle.get(
                    "fallback.unknown_message", SAFE_FALLBACK_TEXT
                )

        if not kwargs:
            return template

        try:
            return template.format_map(_SafeFormatDict(kwargs))
        except Exception:
            _log.warning("Placeholder formatting error for key '%s'; returning unformatted template.", key)
            return template

    def get_discord_localizations(self, key: str) -> Dict[str, str]:
        zh_bundle = self._bundles.get(DEFAULT_LOCALE, {})
        en_bundle = self._bundles.get(ENGLISH_LOCALE, {})
        ja_bundle = self._bundles.get(JAPANESE_LOCALE, {})

        zh_val = zh_bundle.get(key)
        if not zh_val:
            _log.warning("Missing default zh-TW localization for menu key '%s'.", key)
            zh_val = SAFE_FALLBACK_TEXT

        en_val = en_bundle.get(key) or zh_val
        ja_val = ja_bundle.get(key) or zh_val
        return {
            "zh-TW": zh_val,
            "en-US": en_val,
            "en-GB": en_val,
            "ja": ja_val,
        }

    def localized(self, key: str, *, default: Optional[str] = None) -> Localized:
        locs = self.get_discord_localizations(key)
        default_text = default if default is not None else locs["zh-TW"]
        return Localized(default_text, data=locs)

    def load_into_bot(self, bot: Any) -> None:
        i18n_store = getattr(bot, "i18n", None)
        if i18n_store is not None and self._locales_dir.is_dir():
            i18n_store.load(str(self._locales_dir))


_default_manager = I18nManager()


def get_i18n() -> I18nManager:
    return _default_manager


def resolve_locale(target: Any = None) -> str:
    return _default_manager.resolve_locale(target)


def t(target: Any, key: Optional[str], *, fallback: Optional[str] = None, **kwargs: Any) -> str:
    return _default_manager.translate(target, key, fallback=fallback, **kwargs)


def L(key: str, *, default: Optional[str] = None) -> Localized:
    return _default_manager.localized(key, default=default)


def load_bot_i18n(bot: Any) -> None:
    _default_manager.load_into_bot(bot)


class LocalizedConfirmView(ui.View):
    """
    Confirmation view (`Yes`/`No` / `確認`/`取消`) locked to the initial command invoker's
    resolved locale so prompts, button labels, and button-click acknowledgements remain
    in one consistent language throughout the interaction lifecycle.
    """

    def __init__(self, target: Any = None, author_id: Optional[int] = None):
        super().__init__()
        self.locale = resolve_locale(target)
        self.author_id = author_id
        self.value: Optional[bool] = None

        for child in self.children:
            if isinstance(child, ui.Button):
                if child.custom_id == "y":
                    child.label = t(self.locale, "common.confirm.yes_btn")
                elif child.custom_id == "n":
                    child.label = t(self.locale, "common.confirm.no_btn")

    def _is_authorized(self, interaction: disnake.Interaction) -> bool:
        if self.author_id is None:
            return True
        actor = getattr(interaction, "author", None) or getattr(interaction, "user", None)
        actor_id = getattr(actor, "id", None)
        return actor_id is None or actor_id == self.author_id

    async def _finish(self, interaction: disnake.Interaction, accepted: bool) -> None:
        if not self._is_authorized(interaction):
            await interaction.response.send_message(
                t(interaction, "common.confirm.not_invoker"),
                ephemeral=True,
            )
            return

        for child in self.children:
            if isinstance(child, ui.Button):
                child.disabled = True
        self.value = accepted
        reply_key = "common.confirm.accepted" if accepted else "common.confirm.cancelled"
        await interaction.response.send_message(t(self.locale, reply_key))
        msg = getattr(interaction, "message", None)
        if msg is not None and hasattr(msg, "edit"):
            try:
                await msg.edit(view=self)
            except Exception:
                pass

    @ui.button(label="確認", style=disnake.ButtonStyle.green, custom_id="y")
    async def yes_callback(self, button: ui.Button, interaction: disnake.Interaction):
        await self._finish(interaction, True)

    @ui.button(label="取消", style=disnake.ButtonStyle.red, custom_id="n")
    async def no_callback(self, button: ui.Button, interaction: disnake.Interaction):
        await self._finish(interaction, False)
