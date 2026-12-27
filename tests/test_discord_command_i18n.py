import asyncio
import json
import os
from pathlib import Path
import re
import tempfile
import time
from types import SimpleNamespace
import unicodedata
import unittest
from unittest.mock import AsyncMock, patch
import warnings

import disnake
from disnake.ext import commands
import disnake.ext.commands.errors as cmd_errors

from cogs.embed_help import EmbedHelp
from cogs.member import Member
from cogs.msg_manage import MsgManage
from tests.test_portal_welcome import FakeBot, FakeGuild, FakeTextChannel
from tests.test_supabase_persistence_and_restart import _start_mock_supabase_server
from util.i18n import (
    COMMAND_CATALOG_PATH,
    DEFAULT_LOCALE,
    ENGLISH_LOCALE,
    JAPANESE_LOCALE,
    LOCALES_DIR,
    I18nManager,
    get_i18n,
    load_bot_i18n,
    resolve_locale,
    t,
)
from util.msg_manage_store import MsgManageStore, set_msg_manage_store
from util.supabase_welcome import SupabaseWelcomeClient
from util.welcome_store import WelcomeStore, set_welcome_store

_PLACEHOLDER_RE = re.compile(r"\{([a-zA-Z0-9_]+)\}")
_DISCORD_OPT_NAME_RE = re.compile(r"^[-_\w]{1,32}$", re.UNICODE)


def _build_inter(guild=None, locale=None, author_id: int = 5001, author_name: str = "Tester"):
    done = False

    async def mark_done(*_a, **_kw):
        nonlocal done
        done = True

    send_message = AsyncMock(side_effect=mark_done)
    defer = AsyncMock(side_effect=mark_done)
    edit_message = AsyncMock(side_effect=mark_done)
    edit_orig = AsyncMock()
    followup_send = AsyncMock()
    avatar_mock = SimpleNamespace(
        url="https://cdn.discordapp.com/embed/avatars/0.png",
        to_file=AsyncMock(return_value="avatar-file"),
    )
    author = SimpleNamespace(
        id=author_id,
        name=author_name,
        avatar=avatar_mock,
        display_avatar=avatar_mock,
        voice=None,
        guild_permissions=SimpleNamespace(
            administrator=False,
            moderate_members=False,
            kick_members=False,
            ban_members=False,
        ),
        send=AsyncMock(),
        __str__=lambda self: author_name,
    )
    channel = SimpleNamespace(
        id=8801,
        purge=AsyncMock(return_value=["m1", "m2"]),
    )
    inter = SimpleNamespace(
        locale=locale,
        guild=guild,
        channel=channel,
        author=author,
        user=author,
        application_command=SimpleNamespace(name="test_cmd"),
        response=SimpleNamespace(
            is_done=lambda: done,
            defer=defer,
            send_message=send_message,
            edit_message=edit_message,
        ),
        edit_original_response=edit_orig,
        original_response=AsyncMock(return_value=SimpleNamespace(id=7001)),
        followup=SimpleNamespace(send=followup_send),
    )
    return inter


class DiscordCommandI18nTests(unittest.IsolatedAsyncioTestCase):
    def test_bundle_parity_placeholders_and_safe_fallback(self):
        zh_data = json.loads((LOCALES_DIR / "zh-TW.json").read_text(encoding="utf-8"))
        en_data = json.loads((LOCALES_DIR / "en-US.json").read_text(encoding="utf-8"))
        ja_data = json.loads((LOCALES_DIR / "ja.json").read_text(encoding="utf-8"))

        self.assertEqual(set(zh_data.keys()), set(en_data.keys()), "zh-TW and en-US keys must match 1:1")
        self.assertEqual(set(zh_data.keys()), set(ja_data.keys()), "zh-TW and ja keys must match 1:1")
        for key, zh_val in zh_data.items():
            en_val = en_data[key]
            ja_val = ja_data[key]
            self.assertTrue(isinstance(zh_val, str) and zh_val.strip(), f"Empty zh-TW value for {key}")
            self.assertTrue(isinstance(en_val, str) and en_val.strip(), f"Empty en-US value for {key}")
            self.assertTrue(isinstance(ja_val, str) and ja_val.strip(), f"Empty ja value for {key}")
            zh_vars = set(_PLACEHOLDER_RE.findall(zh_val))
            en_vars = set(_PLACEHOLDER_RE.findall(en_val))
            ja_vars = set(_PLACEHOLDER_RE.findall(ja_val))
            self.assertEqual(zh_vars, en_vars, f"Placeholder mismatch on {key}: {zh_vars} vs {en_vars}")
            self.assertEqual(zh_vars, ja_vars, f"Placeholder mismatch on {key} (ja): {zh_vars} vs {ja_vars}")

        # Locale resolution: zh-TW, en-US/en-GB, and ja supported; all others fall back to zh-TW
        self.assertEqual(resolve_locale(disnake.Locale.zh_TW), DEFAULT_LOCALE)
        self.assertEqual(resolve_locale("zh-TW"), DEFAULT_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.en_US), ENGLISH_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.en_GB), ENGLISH_LOCALE)
        self.assertEqual(resolve_locale("en-GB"), ENGLISH_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.ja), JAPANESE_LOCALE)
        self.assertEqual(resolve_locale("ja"), JAPANESE_LOCALE)
        self.assertEqual(resolve_locale("ja-JP"), JAPANESE_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.ko), DEFAULT_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.fr), DEFAULT_LOCALE)
        self.assertEqual(resolve_locale(disnake.Locale.zh_CN), DEFAULT_LOCALE)
        self.assertEqual(resolve_locale(None), DEFAULT_LOCALE)

        # Missing key in en-US/ja falls back to zh-TW; completely unknown key never returns raw key or crashes
        with tempfile.TemporaryDirectory() as td:
            loc_dir = os.path.join(td, "locales")
            os.makedirs(loc_dir)
            with open(os.path.join(loc_dir, "zh-TW.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "fallback.unknown_message": "預設回退訊息",
                        "sample.only_zh": "僅繁中 {user}",
                    },
                    f,
                    ensure_ascii=False,
                )
            with open(os.path.join(loc_dir, "en-US.json"), "w", encoding="utf-8") as f:
                json.dump({"fallback.unknown_message": "Default fallback"}, f)
            with open(os.path.join(loc_dir, "ja.json"), "w", encoding="utf-8") as f:
                json.dump({"fallback.unknown_message": "既定メッセージ"}, f, ensure_ascii=False)

            mgr = I18nManager(locales_dir=loc_dir, catalog_path=COMMAND_CATALOG_PATH)
            self.assertEqual(mgr.translate("en-US", "sample.only_zh", user="Alice"), "僅繁中 Alice")
            self.assertEqual(mgr.translate("ja", "sample.only_zh", user="Alice"), "僅繁中 Alice")
            unknown_ko = mgr.translate("ko", "nonexistent.raw.key")
            self.assertNotIn("nonexistent.raw.key", unknown_ko)
            self.assertEqual(unknown_ko, "預設回退訊息")
            # Missing placeholder argument must not raise KeyError
            self.assertEqual(mgr.translate("zh-TW", "sample.only_zh"), "僅繁中 {user}")

    def test_all_31_registered_slash_commands_discord_payloads_and_catalog_decoupling(self):
        repo_root = os.path.abspath(os.getcwd())
        cogs_dir = os.path.join(repo_root, "cogs")
        catalog = json.loads(COMMAND_CATALOG_PATH.read_text(encoding="utf-8"))
        catalog_cmds = catalog["commands"]

        expected_32 = {
            "helping",
            "avatar",
            "set_join_ch",
            "set_remove_ch",
            "clear",
            "set_msg_delete_ch",
            "set_msg_edit_ch",
            "set_non_listening_msg_ch",
            "remove_non_listening_msg_ch",
            "list_msg_manage_setting",
            "set_debug_ch",
            "slots",
            "a",
            "mute",
            "kick",
            "ban",
            "unban",
            "play",
            "money",
            "market",
            "beg",
            "withdraw",
            "deposit",
            "remit",
            "bag",
            "buy",
            "set_reminder",
            "list_reminder",
            "remove_reminder",
            "set_role",
            "list_role_msg",
            "my_ticket",
        }
        self.assertEqual(set(catalog_cmds.keys()), expected_32)

        with tempfile.TemporaryDirectory() as tmp_dir:
            tmp_json_dir = os.path.join(tmp_dir, "json")
            os.makedirs(tmp_json_dir, exist_ok=True)
            for fname, payload in {
                "bank.json": {},
                "item.json": {"A": "./img/gura_a.jpg"},
                "member_welcome.json": {},
                "msg_manage_setting.json": {},
                "reminder.json": [],
                "role_msg.json": {},
                "setting.json": {},
            }.items():
                with open(os.path.join(tmp_json_dir, fname), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            prev_w = os.environ.get("WELCOME_CONFIG_PATH")
            prev_m = os.environ.get("MSG_MANAGE_CONFIG_PATH")
            os.environ["WELCOME_CONFIG_PATH"] = os.path.join(tmp_json_dir, "member_welcome.json")
            os.environ["MSG_MANAGE_CONFIG_PATH"] = os.path.join(tmp_json_dir, "msg_manage_setting.json")
            set_welcome_store(None)
            set_msg_manage_store(None)
            try:
                os.chdir(tmp_dir)
                with warnings.catch_warnings():
                    warnings.simplefilter("error", disnake.LocalizationWarning)
                    bot = commands.Bot(
                        command_prefix="sudo! ",
                        intents=disnake.Intents.all(),
                        owner_id=123456789012345678,
                    )
                    load_bot_i18n(bot)
                    with patch("atexit.register"):
                        for filename in sorted(os.listdir(cogs_dir)):
                            if filename.endswith(".py"):
                                bot.load_extension(f"cogs.{filename[:-3]}")

                    msg_cog = bot.get_cog("MsgManage")
                    if msg_cog is not None and hasattr(msg_cog, "clean_audit_variable"):
                        msg_cog.clean_audit_variable.cancel()

                    registered_names = {cmd.name for cmd in bot.slash_commands}
                    self.assertEqual(registered_names, expected_32)
                    seen_cmd_names_by_locale = {loc: set() for loc in ("zh-TW", "en-US", "en-GB", "ja")}

                    for cmd in bot.slash_commands:
                        cmd.body.localize(bot.i18n)
                        payload = cmd.body.to_dict()
                        meta = catalog_cmds[cmd.name]

                        self.assertEqual(payload["name"], meta["registeredName"])
                        cmd_name_locs = payload.get("name_localizations") or {}
                        for loc_code in ("zh-TW", "en-US", "en-GB", "ja"):
                            self.assertIn(loc_code, cmd_name_locs, f"Missing {loc_code} name on {cmd.name}")
                            loc_cmd_name = cmd_name_locs[loc_code]
                            self.assertTrue(
                                _DISCORD_OPT_NAME_RE.match(loc_cmd_name)
                                and all(
                                    ch in ("-", "_") or unicodedata.category(ch)[0] in ("L", "N")
                                    for ch in loc_cmd_name
                                )
                                and not any("A" <= ch <= "Z" for ch in loc_cmd_name)
                                and " " not in loc_cmd_name,
                                f"Invalid Discord command name '{loc_cmd_name}' ({loc_code}) on {cmd.name}",
                            )
                            self.assertNotIn(
                                loc_cmd_name,
                                seen_cmd_names_by_locale[loc_code],
                                f"Duplicate localized command name '{loc_cmd_name}' in {loc_code}",
                            )
                            seen_cmd_names_by_locale[loc_code].add(loc_cmd_name)

                        self.assertTrue(1 <= len(payload["description"]) <= 100, f"Invalid desc len on {cmd.name}")
                        desc_locs = payload.get("description_localizations") or {}
                        for loc_code in ("zh-TW", "en-US", "en-GB", "ja"):
                            self.assertIn(loc_code, desc_locs, f"Missing {loc_code} desc on {cmd.name}")
                            self.assertTrue(1 <= len(desc_locs[loc_code]) <= 100)

                        opts = payload.get("options") or []
                        self.assertEqual(len(opts), len(meta["options"]), f"Option count mismatch on {cmd.name}")
                        for opt_payload, opt_meta in zip(opts, meta["options"]):
                            # Registered default option name preserved
                            self.assertEqual(opt_payload["name"], opt_meta["registeredOptionName"])
                            name_locs = opt_payload.get("name_localizations") or {}
                            opt_desc_locs = opt_payload.get("description_localizations") or {}
                            for loc_code in ("zh-TW", "en-US", "en-GB", "ja"):
                                loc_opt_name = name_locs.get(loc_code, "")
                                self.assertTrue(
                                    _DISCORD_OPT_NAME_RE.match(loc_opt_name)
                                    and all(
                                        ch in ("-", "_") or unicodedata.category(ch)[0] in ("L", "N")
                                        for ch in loc_opt_name
                                    )
                                    and not any("A" <= ch <= "Z" for ch in loc_opt_name)
                                    and " " not in loc_opt_name,
                                    f"Invalid Discord option name '{loc_opt_name}' ({loc_code}) on {cmd.name}",
                                )
                                loc_opt_desc = opt_desc_locs.get(loc_code, "")
                                self.assertTrue(
                                    1 <= len(loc_opt_desc) <= 100,
                                    f"Invalid option desc len on {cmd.name}.{opt_payload['name']} ({loc_code})",
                                )

                            if "choices" in opt_meta:
                                raw_choices = opt_payload.get("choices") or []
                                self.assertEqual(
                                    [c["value"] for c in raw_choices],
                                    [c["value"] for c in opt_meta["choices"]],
                                    f"Choice values must remain unchanged on {cmd.name}",
                                )
                                for ch_payload in raw_choices:
                                    ch_locs = ch_payload.get("name_localizations") or {}
                                    self.assertIn("zh-TW", ch_locs)
                                    self.assertIn("en-US", ch_locs)
                                    self.assertIn("ja", ch_locs)

                        # Portal command-index lookup by commandId + responseIds coverage
                        zh_display = get_i18n().resolve_command_display(cmd.name, "zh-TW")
                        en_display = get_i18n().resolve_command_display(cmd.name, "en-US")
                        ja_display = get_i18n().resolve_command_display(cmd.name, "ja")
                        self.assertIsNotNone(zh_display)
                        self.assertIsNotNone(en_display)
                        self.assertIsNotNone(ja_display)
                        self.assertEqual(zh_display["displayName"], cmd_name_locs["zh-TW"])
                        self.assertEqual(en_display["displayName"], cmd_name_locs["en-US"])
                        self.assertEqual(ja_display["displayName"], cmd_name_locs["ja"])
                        self.assertEqual(zh_display["description"], desc_locs["zh-TW"])
                        self.assertEqual(en_display["description"], desc_locs["en-US"])
                        self.assertEqual(ja_display["description"], desc_locs["ja"])
                        if cmd.name != "a":
                            self.assertTrue(len(meta.get("responseIds") or []) >= 1)
                        for resp_id in meta.get("responseIds") or []:
                            self.assertIn(resp_id, get_i18n().get_bundle("zh-TW"))
                            self.assertIn(resp_id, get_i18n().get_bundle("en-US"))
                            self.assertIn(resp_id, get_i18n().get_bundle("ja"))

                    for loc_code in ("zh-TW", "en-US", "en-GB", "ja"):
                        self.assertEqual(len(seen_cmd_names_by_locale[loc_code]), 32)
            finally:
                os.chdir(repo_root)
                set_welcome_store(None)
                set_msg_manage_store(None)
                if prev_w is None:
                    os.environ.pop("WELCOME_CONFIG_PATH", None)
                else:
                    os.environ["WELCOME_CONFIG_PATH"] = prev_w
                if prev_m is None:
                    os.environ.pop("MSG_MANAGE_CONFIG_PATH", None)
                else:
                    os.environ["MSG_MANAGE_CONFIG_PATH"] = prev_m

    async def test_pilot_commands_helping_welcome_leave_and_message_logs_across_locales(self):
        sb_key = "sb_secret_dddddddddddd"
        server, _db_state, sb_url = _start_mock_supabase_server(sb_key)
        try:
            sb_client = SupabaseWelcomeClient(sb_url, sb_key)
            with tempfile.TemporaryDirectory() as td:
                w_store = WelcomeStore(os.path.join(td, "welcome.json"), supabase_client=sb_client)
                m_store = MsgManageStore(os.path.join(td, "msg.json"), supabase_client=sb_client)

                ch1 = FakeTextChannel(1101, "general")
                ch2 = FakeTextChannel(1102, "logs")
                ch3 = FakeTextChannel(1103, "ignored-ch")
                guild = FakeGuild(1001, "Alpha", [ch1, ch2, ch3])
                bot = FakeBot([guild])

                help_cog = EmbedHelp(bot)
                member_cog = Member(bot, store=w_store)
                msg_cog = MsgManage(bot, store=m_store, start_background_tasks=False)

                # 1. `/helping` in zh-TW, en-US, en-GB, ja, and unsupported `ko` (falls back to zh-TW)
                for loc, expected_title in (
                    (disnake.Locale.zh_TW, "SuDo 指令說明"),
                    (disnake.Locale.en_US, "SuDo Command Help"),
                    (disnake.Locale.en_GB, "SuDo Command Help"),
                    (disnake.Locale.ja, "SuDo コマンドガイド"),
                    (disnake.Locale.ko, "SuDo 指令說明"),
                ):
                    ih = _build_inter(guild=guild, locale=loc)
                    await help_cog.helping.callback(help_cog, ih)
                    emb = ih.response.send_message.await_args.kwargs["embed"]
                    self.assertEqual(emb.title, expected_title)

                # 2. Same-guild bilingual `/set_join_ch` & `/set_remove_ch` + confirmation button language consistency
                inter_zh = _build_inter(guild=guild, locale=disnake.Locale.zh_TW, author_id=101, author_name="AdminZH")
                await member_cog.set_join_ch.callback(member_cog, inter_zh, channel_id=1101)
                inter_zh.followup.send.assert_awaited_once_with("設置成功")

                # Second call by English admin triggers overwrite prompt + English Yes/No buttons
                captured_prompt = {}
                inter_en = _build_inter(guild=guild, locale=disnake.Locale.en_US, author_id=102, author_name="AdminEN")
                orig_mark = inter_en.response.send_message.side_effect

                async def capture_prompt(text=None, view=None, **kw):
                    await orig_mark()
                    captured_prompt["text"] = text
                    captured_prompt["view"] = view

                inter_en.response.send_message = AsyncMock(side_effect=capture_prompt)

                async def simulate_button_flow(_ev, check=None):
                    view = captured_prompt["view"]
                    self.assertEqual({c.custom_id: c.label for c in view.children}, {"y": "Yes", "n": "No"})

                    # Non-invoker clicking Yes must be rejected ephemerally without changing view.value
                    outsider_click = _build_inter(guild=guild, locale=disnake.Locale.zh_TW, author_id=999)
                    yes_btn = [c for c in view.children if c.custom_id == "y"][0]
                    await yes_btn.callback(outsider_click)
                    self.assertIsNone(view.value)
                    outsider_click.response.send_message.assert_awaited_once()
                    self.assertTrue(outsider_click.response.send_message.await_args.kwargs.get("ephemeral"))

                    # Invoker clicking Yes confirms in locked English even if button payload lacked locale
                    invoker_click = _build_inter(guild=guild, locale=None, author_id=102)
                    await yes_btn.callback(invoker_click)
                    invoker_click.response.send_message.assert_awaited_once_with("Change confirmed.")
                    self.assertTrue(view.value)

                bot.wait_for = simulate_button_flow
                await member_cog.set_join_ch.callback(member_cog, inter_en, channel_id=1102)
                self.assertIn("already configured", captured_prompt["text"])
                inter_en.followup.send.assert_awaited_once_with("Configuration saved successfully.")

                # Pending Web directive failure reply in English, Japanese, and unsupported Korean fallback
                sb_client._request(
                    "POST",
                    "/rest/v1/rpc/save_pending_leave_setting",
                    body=json.dumps(
                        {"p_guild_id": "1001", "p_enabled": True, "p_channel_id": "1101", "p_updated_by": "web"}
                    ),
                    extra_headers={"Content-Type": "application/json"},
                )
                inter_rem_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await member_cog.set_remove_ch.callback(member_cog, inter_rem_en, channel_id=1102)
                self.assertIn("Change not applied", inter_rem_en.followup.send.await_args.args[0])

                inter_rem_ja = _build_inter(guild=guild, locale=disnake.Locale.ja)
                await member_cog.set_remove_ch.callback(member_cog, inter_rem_ja, channel_id=1102)
                self.assertIn("変更は適用されませんでした", inter_rem_ja.followup.send.await_args.args[0])

                inter_rem_ko = _build_inter(guild=guild, locale=disnake.Locale.ko)
                await member_cog.set_remove_ch.callback(member_cog, inter_rem_ko, channel_id=1102)
                self.assertIn("此次設定未套用", inter_rem_ko.followup.send.await_args.args[0])

                # Settle leave Pending -> test English `/set_remove_ch 0` clear & verify non-interactive messages stay untouched
                sb_client._request(
                    "POST",
                    "/rest/v1/rpc/ack_leave_setting_version",
                    body=json.dumps({"p_guild_id": "1001", "p_version": 1, "p_success": True}),
                    extra_headers={"Content-Type": "application/json"},
                )
                w_store.hydrate_from_supabase()
                await member_cog.on_member_join(SimpleNamespace(id=321, guild=guild))
                await member_cog.on_member_remove(SimpleNamespace(id=321, guild=guild))
                self.assertEqual(ch2.sent_messages, ["Welcome <@321>!"])
                self.assertEqual(ch1.sent_messages, ["Bye <@321>!"])

                inter_clear_lv_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await member_cog.set_remove_ch.callback(member_cog, inter_clear_lv_en, channel_id=0)
                inter_clear_lv_en.followup.send.assert_awaited_once_with("Configuration cleared.")

                # 3. Message log commands in English & Traditional Chinese
                inter_edit_bad_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await msg_cog.set_msg_edit_ch.callback(msg_cog, inter_edit_bad_en, channel_id=9999)
                inter_edit_bad_en.response.send_message.assert_awaited_once_with("Channel not found.")

                inter_edit_ok_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await msg_cog.set_msg_edit_ch.callback(msg_cog, inter_edit_ok_en, channel_id=1102)
                inter_edit_ok_en.followup.send.assert_awaited_once_with("Configuration saved successfully.")

                inter_ign_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await msg_cog.set_non_listening_msg_ch.callback(msg_cog, inter_ign_en, channel_id=1103)
                inter_ign_en.response.send_message.assert_awaited_once_with("Configuration saved successfully.")

                inter_rem_not_ign_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await msg_cog.remove_non_listening_msg_ch.callback(msg_cog, inter_rem_not_ign_en, channel_id=1101)
                inter_rem_not_ign_en.response.send_message.assert_awaited_once_with(
                    "This channel is not in the exclusion list."
                )

                inter_list_zh = _build_inter(guild=guild, locale=disnake.Locale.zh_TW)
                await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list_zh)
                emb_zh = inter_list_zh.response.send_message.await_args.kwargs["embed"]
                self.assertEqual(emb_zh.title, "訊息紀錄設定")

                inter_list_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list_en)
                emb_en = inter_list_en.response.send_message.await_args.kwargs["embed"]
                self.assertEqual(emb_en.title, "Message Log Settings")

                inter_list_ja = _build_inter(guild=guild, locale=disnake.Locale.ja)
                await msg_cog.list_msg_manage_setting.callback(msg_cog, inter_list_ja)
                emb_ja = inter_list_ja.response.send_message.await_args.kwargs["embed"]
                self.assertEqual(emb_ja.title, "メッセージログ設定")

                # Japanese overwrite confirmation prompt & `確認`/`キャンセル` buttons
                captured_ja_prompt = {}
                inter_edit_ja = _build_inter(guild=guild, locale=disnake.Locale.ja, author_id=103, author_name="AdminJA")
                orig_ja_mark = inter_edit_ja.response.send_message.side_effect

                async def capture_ja_prompt(text=None, view=None, **kw):
                    await orig_ja_mark()
                    captured_ja_prompt["text"] = text
                    captured_ja_prompt["view"] = view

                inter_edit_ja.response.send_message = AsyncMock(side_effect=capture_ja_prompt)

                async def simulate_ja_cancel(_ev, check=None):
                    view = captured_ja_prompt["view"]
                    self.assertEqual({c.custom_id: c.label for c in view.children}, {"y": "確認", "n": "キャンセル"})
                    no_btn = [c for c in view.children if c.custom_id == "n"][0]
                    ja_click = _build_inter(guild=guild, locale=None, author_id=103)
                    await no_btn.callback(ja_click)
                    ja_click.response.send_message.assert_awaited_once_with("変更をキャンセルしました。")

                bot.wait_for = simulate_ja_cancel
                await msg_cog.set_msg_edit_ch.callback(msg_cog, inter_edit_ja, channel_id=1101)
                self.assertIn("上書きしますか？", captured_ja_prompt["text"])
        finally:
            server.shutdown()
            server.server_close()

    async def test_expanded_commands_and_shared_slash_error_handler_bilingual(self):
        repo_root = os.path.abspath(os.getcwd())
        with tempfile.TemporaryDirectory() as tmp_dir:
            tmp_json_dir = os.path.join(tmp_dir, "json")
            os.makedirs(tmp_json_dir, exist_ok=True)
            for fname, payload in {
                "bank.json": {},
                "item.json": {"A": os.path.join(repo_root, "img", "gura_a.jpg")},
                "member_welcome.json": {},
                "msg_manage_setting.json": {},
                "reminder.json": [],
                "role_msg.json": {
                    "1001": [
                        {
                            "msg_channel": "1101",
                            "msg_id": "9001",
                            "emoji_name": " guinea",
                            "emoji_id": "77777",
                            "role_id": "3333",
                        },
                        {
                            "msg_channel": "1101",
                            "msg_id": "9002",
                            "emoji_name": "star",
                            "emoji_id": "77778",
                            "role_id": "3334",
                        },
                    ]
                },
                "setting.json": {},
            }.items():
                with open(os.path.join(tmp_json_dir, fname), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            os.chdir(tmp_dir)
            try:
                from cogs.error_handle import ErrorHandle
                from cogs.game import Game
                from cogs.mem_manage import MemManage
                from cogs.music import Music
                from cogs.property import Money
                import cogs.reminder as reminder_mod
                import cogs.role as role_mod

                guild = FakeGuild(1001, "Alpha", [FakeTextChannel(1101, "general")])
                guild.timeout = AsyncMock()
                guild.kick = AsyncMock()
                guild.ban = AsyncMock()
                guild.unban = AsyncMock()

                async def empty_bans():
                    if False:
                        yield None

                guild.bans = empty_bans
                bot = FakeBot([guild])
                bot.voice_clients = []

                # 1. Shared slash error handler (`ErrorHandle.on_slash_command_error`)
                err_cog = ErrorHandle(bot)
                for loc, err_obj, expected_substr in (
                    (disnake.Locale.en_US, cmd_errors.MissingPermissions(["administrator"]), "do not have permission"),
                    (disnake.Locale.zh_TW, cmd_errors.MissingPermissions(["administrator"]), "沒有權限"),
                    (disnake.Locale.ja, cmd_errors.MissingPermissions(["administrator"]), "権限がありません"),
                    (disnake.Locale.en_US, cmd_errors.NotOwner("not owner"), "only be used by the bot owner"),
                    (disnake.Locale.en_US, cmd_errors.BadArgument("bad"), "Invalid argument"),
                    (disnake.Locale.fr, cmd_errors.BadArgument("bad"), "輸入參數有誤"),
                ):
                    ie = _build_inter(guild=guild, locale=loc)
                    await err_cog.on_slash_command_error(ie, err_obj)
                    self.assertIn(expected_substr, ie.response.send_message.await_args.args[0])

                # `/set_debug_ch`
                idbg = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await err_cog.set_debug_ch.callback(err_cog, idbg, guild_id=9999, channel_id=1101)
                idbg.response.send_message.assert_awaited_once_with("Server not found.")

                # 2. Economy (`/beg`, `/money`, `/deposit`, `/withdraw`, `/buy`, `/bag`, `/market`)
                money_cog = Money(bot)
                ibeg = _build_inter(guild=guild, locale=disnake.Locale.en_US, author_id=601, author_name="Buyer")
                with patch("random.randint", return_value=50):
                    await money_cog.beg.callback(money_cog, ibeg)
                ibeg.response.send_message.assert_awaited_once_with("Someone gave you $50!")

                # Insufficient funds on `/buy` (Cat costs $1000 > $50)
                ibuy_fail = _build_inter(guild=guild, locale=disnake.Locale.en_US, author_id=601, author_name="Buyer")
                await money_cog.buy.callback(money_cog, ibuy_fail, item="Cat", amount=1)
                self.assertIn("don't have enough money", ibuy_fail.response.send_message.await_args.args[0])

                # Valid purchase on `/buy` (Watch costs $8) in zh-TW & ja displays localized name while storing value "Watch"
                ibuy_zh = _build_inter(guild=guild, locale=disnake.Locale.zh_TW, author_id=601, author_name="Buyer")
                await money_cog.buy.callback(money_cog, ibuy_zh, item="Watch", amount=2)
                ibuy_zh.response.send_message.assert_awaited_once_with("你購買了 2 個 手錶")
                ibuy_ja = _build_inter(guild=guild, locale=disnake.Locale.ja, author_id=601, author_name="Buyer")
                await money_cog.buy.callback(money_cog, ibuy_ja, item="Watch", amount=1)
                ibuy_ja.response.send_message.assert_awaited_once_with("腕時計 を 1 個購入しました。")
                saved_bank = json.loads(Path("json/bank.json").read_text(encoding="utf-8"))
                self.assertEqual(saved_bank["601"]["bag"], [{"item": "Watch", "amount": 3}])

                # `/slots` bet validation in English
                game_cog = Game(bot)
                islots = _build_inter(guild=guild, locale=disnake.Locale.en_US, author_id=601)
                await game_cog.slots.callback(game_cog, islots, amount=10, mul=300)
                self.assertIn("Maximum amount * multiplier is 2000", islots.response.send_message.await_args.args[0])

                # 3. Moderation (`/mute`, `/unban`) & Music (`/play` voice check)
                mod_cog = MemManage(bot)
                target_member = SimpleNamespace(
                    id=702,
                    guild_permissions=SimpleNamespace(
                        administrator=False, moderate_members=False, kick_members=False, ban_members=False
                    ),
                    send=AsyncMock(),
                )
                imute = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await mod_cog.mute.callback(
                    mod_cog, imute, member=target_member, days=0, hours=1, minutes=0, seconds=0, reason=None
                )
                self.assertIn("No reason provided", imute.response.send_message.await_args.args[0])

                iunban = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await mod_cog.unban.callback(mod_cog, iunban, user_id=702, reason=None)
                iunban.response.send_message.assert_awaited_once_with("Member not found.")

                music_cog = Music(bot)
                iplay = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await music_cog.play.callback(music_cog, iplay, query="lofi")
                iplay.response.send_message.assert_awaited_once_with(
                    "Please join a voice channel first.", ephemeral=True
                )

                # 4. Reminders (`/set_reminder`, `/list_reminder`, `/remove_reminder`)
                reminder_mod.qu.clear()
                rem_cog = reminder_mod.Reminder(bot)
                try:
                    irem_bad = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                    await rem_cog.set_reminder.callback(rem_cog, irem_bad, descrip="Tea", t_time="not-a-ts")
                    self.assertIn("Invalid timestamp", irem_bad.response.send_message.await_args.args[0])

                    future_ts = str(int(time.time()) + 3600)
                    irem_ok = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                    await rem_cog.set_reminder.callback(rem_cog, irem_ok, descrip="Standup", t_time=future_ts)
                    irem_ok.response.send_message.assert_awaited_once_with("Configuration saved successfully.")

                    irem_list = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                    await rem_cog.list_reminder.callback(rem_cog, irem_list)
                    self.assertEqual(
                        irem_list.response.send_message.await_args.kwargs["embed"].title, "SuDo Reminders"
                    )

                    irem_del = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                    await rem_cog.remove_reminder.callback(rem_cog, irem_del, name="Standup")
                    irem_del.response.send_message.assert_awaited_once_with("Deleted successfully.")
                finally:
                    if rem_cog.time_check.is_running():
                        rem_cog.time_check.cancel()

                # 5. Reaction Role list (`/list_role_msg`) pagination buttons in English & Japanese
                role_cog = role_mod.Role(bot)
                irole_en = _build_inter(guild=guild, locale=disnake.Locale.en_US)
                await role_cog.list_role_msg.callback(role_cog, irole_en)
                view_en = irole_en.response.send_message.await_args.kwargs["view"]
                self.assertEqual([b.label for b in view_en.children], ["Previous", "Next"])
                self.assertEqual(
                    irole_en.response.send_message.await_args.kwargs["embed"].title, "Reaction Role List"
                )
                irole_ja = _build_inter(guild=guild, locale=disnake.Locale.ja)
                await role_cog.list_role_msg.callback(role_cog, irole_ja)
                view_ja = irole_ja.response.send_message.await_args.kwargs["view"]
                self.assertEqual([b.label for b in view_ja.children], ["前へ", "次へ"])
                self.assertEqual(
                    irole_ja.response.send_message.await_args.kwargs["embed"].title, "リアクションロール一覧"
                )
            finally:
                os.chdir(repo_root)

    async def test_reminder_time_check_retains_undelivered_on_cache_miss_and_removes_only_after_delivery(self):
        repo_root = os.path.abspath(os.getcwd())
        with tempfile.TemporaryDirectory() as tmp_dir:
            tmp_json_dir = os.path.join(tmp_dir, "json")
            os.makedirs(tmp_json_dir, exist_ok=True)
            with open(os.path.join(tmp_json_dir, "reminder.json"), "w", encoding="utf-8") as f:
                json.dump([], f)

            os.chdir(tmp_dir)
            try:
                import cogs.reminder as reminder_mod

                due_ts = str(int(time.time()) - 5)
                due_item = ["Deploy review", due_ts, 1101, 5001]
                reminder_mod.qu.clear()
                reminder_mod.qu.append(due_item)
                reminder_mod.Reminder.store_timer_data()

                delivered_payloads = []
                target_channel = SimpleNamespace(
                    id=1101,
                    send=AsyncMock(side_effect=lambda **kw: delivered_payloads.append(kw)),
                )
                cached_channels = {}
                bot = SimpleNamespace(get_channel=lambda cid: cached_channels.get(cid))
                rem_cog = reminder_mod.Reminder(bot)
                try:
                    # 1. Channel cache miss (`get_channel` returns None): reminder MUST remain in `qu` & `reminder.json`
                    await rem_cog.time_check.coro(rem_cog)
                    self.assertEqual(len(delivered_payloads), 0)
                    self.assertEqual(reminder_mod.qu, [due_item])
                    persisted_after_miss = json.loads(Path("json/reminder.json").read_text(encoding="utf-8"))
                    self.assertEqual(persisted_after_miss, [due_item])

                    # 2. Channel cached, but `send` fails transiently: reminder MUST STILL remain
                    failing_channel = SimpleNamespace(
                        id=1101,
                        send=AsyncMock(side_effect=RuntimeError("Transient Discord HTTP error")),
                    )
                    cached_channels[1101] = failing_channel
                    await rem_cog.time_check.coro(rem_cog)
                    self.assertEqual(reminder_mod.qu, [due_item])
                    persisted_after_send_err = json.loads(Path("json/reminder.json").read_text(encoding="utf-8"))
                    self.assertEqual(persisted_after_send_err, [due_item])

                    # 3. Channel cached and `send` succeeds: reminder is delivered AND removed from `qu` & `reminder.json`
                    cached_channels[1101] = target_channel
                    await rem_cog.time_check.coro(rem_cog)
                    self.assertEqual(len(delivered_payloads), 1)
                    self.assertEqual(delivered_payloads[0]["content"], "<@5001>")
                    self.assertEqual(delivered_payloads[0]["embed"].title, "SuDo Reminder")
                    self.assertEqual(delivered_payloads[0]["embed"].fields[0].value, "Deploy review")
                    self.assertEqual(reminder_mod.qu, [])
                    persisted_after_delivery = json.loads(Path("json/reminder.json").read_text(encoding="utf-8"))
                    self.assertEqual(persisted_after_delivery, [])
                finally:
                    reminder_mod.qu.clear()
                    if rem_cog.time_check.is_running():
                        rem_cog.time_check.cancel()
            finally:
                os.chdir(repo_root)


if __name__ == "__main__":
    unittest.main()
