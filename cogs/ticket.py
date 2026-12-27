import asyncio
import logging
from dataclasses import replace
from datetime import datetime, timedelta
from weakref import WeakValueDictionary
from typing import Any, Dict, List, Optional, Tuple
import disnake
from disnake import ui
from disnake.ext import commands, tasks
from core.any import CogExtension
from util.i18n import L, resolve_locale, t
from util.ticket_store import GuildTicketSettings, TicketCategoryConfig, TicketRecord, TicketStore, get_ticket_store


log = logging.getLogger(__name__)


def format_ticket_number(num: int) -> str:
    return f"{int(num):04d}"


def build_ticket_channel_name(num: int) -> str:
    return f"ticket-{format_ticket_number(num)}"


def build_ticket_channel_topic(guild_id: int | str, num: int) -> str:
    return f"sudo-ticket:{guild_id}:{int(num)}"


def sanitize_issue_text(raw: str) -> str:
    cleaned = str(raw or "").strip()
    if len(cleaned) > 1000:
        cleaned = cleaned[:1000]
    cleaned = cleaned.replace("@everyone", "@\u200beveryone").replace("@here", "@\u200bhere")
    return cleaned


def status_key_for_ticket(status: str) -> str:
    mapping = {
        "Creating": "ticket.status.creating",
        "Open": "ticket.status.open",
        "Claimed": "ticket.status.claimed",
        "Archiving": "ticket.status.archiving",
        "ArchiveFailed": "ticket.status.archive_failed",
        "Closed": "ticket.status.closed",
    }
    return mapping.get(status, "ticket.status.open")


class Ticket(CogExtension):
    """
    Ticket Center Discord Cog:
    - Publishes / updates / replaces the guild's single authoritative open-ticket panel.
    - Opens private ticket channels (`ticket-0001`) via category buttons/select + modal with
      strict permission isolation (requester + configured support roles + Bot only), mention
      sanitization, duplicate-open prevention, and lost-response / partial-failure recovery.
    - Handles concurrent single-winner staff claim and Discord-first archive & close with
      retryable partial-failure protection.
    - Survives Bot & Portal restarts via stateless `sudo_tkt:*` component IDs and Supabase RPCs.
    """

    def __init__(self, bot, store: Optional[TicketStore] = None):
        super().__init__(bot)
        self._custom_store = store
        self._user_create_locks = WeakValueDictionary()
        self._control_locks = WeakValueDictionary()

    @property
    def store(self) -> TicketStore:
        return self._custom_store or get_ticket_store()

    def _get_user_lock(self, guild_id: int | str, user_id: int | str) -> asyncio.Lock:
        key = (str(guild_id), str(user_id))
        lock = self._user_create_locks.get(key)
        if lock is None:
            lock = asyncio.Lock()
            self._user_create_locks[key] = lock
        return lock

    @staticmethod
    def _get_bot_member(guild: Any, bot_user: Any) -> Any:
        me = getattr(guild, "me", None)
        if me is None and bot_user is not None and hasattr(guild, "get_member"):
            me = guild.get_member(bot_user.id)
        return me

    @staticmethod
    def is_authorized_ticket_staff(guild: Any, member: Any, settings: Optional[GuildTicketSettings]) -> bool:
        if guild is None or member is None:
            return False
        actor = member
        if getattr(guild, "owner_id", None) == getattr(actor, "id", None):
            return True
        g_perms = getattr(actor, "guild_permissions", None)
        if bool(getattr(g_perms, "administrator", False)):
            return True
        if settings is None or not settings.support_role_ids:
            return False
        allowed_role_ids = {str(rid).strip() for rid in settings.support_role_ids if str(rid).strip()}
        for role in getattr(actor, "roles", []) or []:
            if role.id != guild.id and str(role.id) in allowed_role_ids and guild.get_role(role.id):
                return True
        return False

    @staticmethod
    def build_panel_embed_and_components(
        guild_id: str,
        panel_locale: str,
        panel_title: str,
        panel_description: str,
        categories: List[TicketCategoryConfig],
        publish_version: int,
    ) -> Tuple[disnake.Embed, List[Any]]:
        loc = panel_locale if panel_locale in ("zh-TW", "en-US", "ja") else "zh-TW"
        title = panel_title.strip() if panel_title and panel_title.strip() else t(loc, "ticket.panel.default_title")
        desc = (
            panel_description.strip()
            if panel_description and panel_description.strip()
            else t(loc, "ticket.panel.default_desc")
        )
        enabled_cats = [c for c in categories if c.enabled]

        embed = disnake.Embed(title=title[:256], description=desc[:2000], color=0x2B90D9)
        if enabled_cats:
            lines = []
            for c in enabled_cats[:25]:
                if c.description:
                    lines.append(f"• **{c.name}** — {c.description}")
                else:
                    lines.append(f"• **{c.name}**")
            embed.add_field(
                name=t(loc, "ticket.panel.categories_field"),
                value="\n".join(lines)[:1024],
                inline=False,
            )
        embed.set_footer(text=f"SuDo Ticket Center · pv{int(publish_version)}")

        components: List[Any] = []
        if 1 <= len(enabled_cats) <= 5:
            cat_buttons = [
                ui.Button(
                    style=disnake.ButtonStyle.primary,
                    label=cat.name[:80],
                    custom_id=f"sudo_tkt:open:{guild_id}:{cat.category_id}",
                )
                for cat in enabled_cats
            ]
            components.append(cat_buttons)
        elif len(enabled_cats) > 5:
            options = [
                disnake.SelectOption(
                    label=cat.name[:80],
                    value=cat.category_id,
                    description=cat.description[:100] if cat.description else None,
                )
                for cat in enabled_cats[:25]
            ]
            components.append(
                [
                    ui.StringSelect(
                        custom_id=f"sudo_tkt:select:{guild_id}",
                        placeholder=t(loc, "ticket.panel.select_placeholder")[:150],
                        min_values=1,
                        max_values=1,
                        options=options,
                    )
                ]
            )

        components.append(
            [
                ui.Button(
                    style=disnake.ButtonStyle.secondary,
                    label=t(loc, "ticket.panel.my_ticket_btn")[:80],
                    custom_id=f"sudo_tkt:mine:{guild_id}",
                )
            ]
        )
        return embed, components

    @staticmethod
    def build_ticket_control_embed_and_components(
        guild_id: str,
        panel_locale: str,
        ticket: TicketRecord,
        issue_text: str,
        *,
        disable_all: bool = False,
    ) -> Tuple[disnake.Embed, List[Any]]:
        loc = panel_locale if panel_locale in ("zh-TW", "en-US", "ja") else "zh-TW"
        num_str = format_ticket_number(ticket.ticket_number)
        color = (
            0x64748B
            if ticket.status == "Closed"
            else (0x10B981 if ticket.status == "Claimed" else 0x3B82F6)
        )
        embed = disnake.Embed(
            title=t(loc, "ticket.channel.card_title", number=num_str),
            color=color,
        )
        embed.add_field(
            name=t(loc, "ticket.channel.field_requester"),
            value=f"<@{ticket.requester_user_id}>",
            inline=True,
        )
        embed.add_field(
            name=t(loc, "ticket.channel.field_category"),
            value=ticket.category_name or ticket.category_id,
            inline=True,
        )
        embed.add_field(
            name=t(loc, "ticket.channel.field_status"),
            value=t(loc, status_key_for_ticket(ticket.status)),
            inline=True,
        )
        assignee_val = (
            f"<@{ticket.claimed_by_user_id}>"
            if ticket.claimed_by_user_id
            else t(loc, "ticket.channel.unassigned")
        )
        embed.add_field(
            name=t(loc, "ticket.channel.field_assignee"),
            value=assignee_val,
            inline=True,
        )
        embed.add_field(
            name=t(loc, "ticket.channel.field_issue"),
            value=issue_text[:1024] if issue_text else "-",
            inline=False,
        )
        embed.set_footer(text=f"Ticket ID: {ticket.id}")

        claim_disabled = disable_all or ticket.status != "Open" or bool(ticket.claimed_by_user_id)
        close_disabled = disable_all or ticket.status == "Closed"
        buttons = [
            ui.Button(
                style=disnake.ButtonStyle.success,
                label=t(loc, "ticket.btn.claim")[:80],
                custom_id=f"sudo_tkt:claim:{guild_id}:{ticket.id}",
                disabled=claim_disabled,
            ),
            ui.Button(
                style=disnake.ButtonStyle.danger,
                label=t(loc, "ticket.btn.close")[:80],
                custom_id=f"sudo_tkt:close:{guild_id}:{ticket.id}",
                disabled=close_disabled,
            ),
        ]
        return embed, [buttons]

    def _validate_guild_ticket_environment(
        self,
        guild: Any,
        panel_channel_id: str,
        open_category_id: str,
        archive_category_id: str,
        support_role_ids: List[str],
        categories: List[TicketCategoryConfig],
        *,
        require_panel_channel: bool = True,
    ) -> Tuple[bool, Optional[str], Dict[str, Any]]:
        if guild is None:
            return False, "Bot 目前不在目標伺服器中。", {}

        me = self._get_bot_member(guild, getattr(self.bot, "user", None))
        if me is None:
            return False, "無法取得 Bot 在此伺服器的成員與權限資訊。", {}

        guild_perms = getattr(me, "guild_permissions", None)
        is_admin = bool(getattr(guild_perms, "administrator", False))
        can_manage_ch = is_admin or bool(getattr(guild_perms, "manage_channels", False))
        can_manage_roles = is_admin or bool(getattr(guild_perms, "manage_roles", False))
        if not can_manage_ch:
            return False, "Bot 缺少「管理頻道（Manage Channels）」權限，請於伺服器身分組為 SuDo 開啟此權限。", {}
        if not can_manage_roles:
            return False, "Bot 缺少「管理權限／身分組（Manage Roles）」權限，無法設定私人工單頻道權限覆寫。", {}

        panel_ch = None
        if require_panel_channel:
            if not panel_channel_id.isdigit():
                return False, "未設定有效的面板發布文字頻道。", {}
            panel_ch = guild.get_channel(int(panel_channel_id))
            text_channels = list(getattr(guild, "text_channels", []))
            if panel_ch is None or (panel_ch not in text_channels and not isinstance(panel_ch, disnake.TextChannel)):
                return False, f"面板發布頻道（{panel_channel_id}）不存在、不屬於此伺服器或不是文字頻道。", {}
            if hasattr(panel_ch, "permissions_for"):
                p_perms = panel_ch.permissions_for(me)
                if not (
                    getattr(p_perms, "view_channel", False)
                    and getattr(p_perms, "send_messages", False)
                    and getattr(p_perms, "embed_links", True)
                    and getattr(p_perms, "read_message_history", True)
                ):
                    return (
                        False,
                        f"Bot 在面板頻道 #{getattr(panel_ch, 'name', panel_channel_id)} 缺少檢視、讀取歷史、發送訊息或嵌入連結權限。",
                        {},
                    )

        guild_categories = list(getattr(guild, "categories", []))

        def _find_category(cat_id: str, label: str):
            if not cat_id.isdigit():
                return None, f"未設定有效的{label} Discord 頻道分類。"
            ch_obj = guild.get_channel(int(cat_id))
            if ch_obj is None:
                ch_obj = next((c for c in guild_categories if int(c.id) == int(cat_id)), None)
            is_cat = (
                ch_obj is not None
                and (
                    ch_obj in guild_categories
                    or isinstance(ch_obj, disnake.CategoryChannel)
                    or getattr(getattr(ch_obj, "type", None), "value", getattr(ch_obj, "type", None)) == 4
                )
            )
            if not is_cat:
                return None, f"{label}（{cat_id}）不存在、不屬於此伺服器或不是 Discord 頻道分類。"
            if hasattr(ch_obj, "permissions_for"):
                c_perms = ch_obj.permissions_for(me)
                if not (getattr(c_perms, "view_channel", True) and getattr(c_perms, "manage_channels", True)):
                    return None, f"Bot 在{label}「{getattr(ch_obj, 'name', cat_id)}」缺少檢視或管理頻道權限。"
            return ch_obj, None

        open_cat, open_err = _find_category(open_category_id, "工單建立分類")
        if open_err:
            return False, open_err, {}

        archive_cat, arch_err = _find_category(archive_category_id, "工單封存分類")
        if arch_err:
            return False, arch_err, {}

        support_roles = []
        guild_roles = {str(r.id): r for r in (getattr(guild, "roles", []) or [])}
        for rid in support_role_ids:
            cleaned_rid = str(rid or "").strip()
            if not cleaned_rid or cleaned_rid == str(guild.id):
                continue
            r_obj = guild.get_role(int(cleaned_rid)) if hasattr(guild, "get_role") and cleaned_rid.isdigit() else None
            if r_obj is None:
                r_obj = guild_roles.get(cleaned_rid)
            if r_obj is None or r_obj.is_bot_managed():
                return False, f"客服身分組（{cleaned_rid}）不存在或不屬於此伺服器。", {}
            support_roles.append(r_obj)

        if not support_roles:
            return False, "請至少設定一個有效的客服身分組。", {}

        if require_panel_channel and not any(c.enabled for c in categories):
            return False, "請至少啟用一個工單分類後再發布面板。", {}

        return True, None, {
            "me": me,
            "panel_channel": panel_ch,
            "open_category": open_cat,
            "archive_category": archive_cat,
            "support_roles": support_roles,
        }

    async def execute_panel_publish_directive(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        guild_id_str = str(directive.get("guildId") or "").strip()
        publish_version = int(directive.get("publishVersion") or directive.get("version") or 0)
        panel_locale = str(directive.get("panelLocale") or "zh-TW").strip()
        panel_title = str(directive.get("panelTitle") or "").strip()
        panel_desc = str(directive.get("panelDescription") or "").strip()
        panel_channel_id = str(directive.get("panelChannelId") or "").strip()
        open_category_id = str(directive.get("openCategoryId") or "").strip()
        archive_category_id = str(directive.get("archiveCategoryId") or "").strip()
        support_role_ids = [str(r).strip() for r in (directive.get("supportRoleIds") or []) if str(r).strip()]
        raw_cats = directive.get("categories") or []
        categories = [
            TicketCategoryConfig(
                category_id=str(c.get("categoryId") or c.get("category_id") or "").strip(),
                name=str(c.get("name") or "").strip(),
                description=str(c.get("description") or "").strip(),
                enabled=bool(c.get("enabled", True)),
                sort_order=int(c.get("sortOrder") or c.get("sort_order") or idx),
            )
            for idx, c in enumerate(raw_cats, 1)
            if isinstance(c, dict) and str(c.get("categoryId") or c.get("category_id") or "").strip()
        ]
        prev_channel_id = str(directive.get("publishedChannelId") or "").strip()
        prev_message_id = str(directive.get("publishedMessageId") or "").strip()

        if not guild_id_str.isdigit():
            return {
                "kind": "ticket_panel",
                "guildId": guild_id_str,
                "version": publish_version,
                "success": False,
                "channelId": "",
                "messageId": "",
                "reason": "無效的目標伺服器 ID。",
            }

        guild = self.bot.get_guild(int(guild_id_str))
        ok, err_reason, env = self._validate_guild_ticket_environment(
            guild=guild,
            panel_channel_id=panel_channel_id,
            open_category_id=open_category_id,
            archive_category_id=archive_category_id,
            support_role_ids=support_role_ids,
            categories=categories,
            require_panel_channel=True,
        )
        if not ok:
            return {
                "kind": "ticket_panel",
                "guildId": guild_id_str,
                "version": publish_version,
                "success": False,
                "channelId": "",
                "messageId": "",
                "reason": err_reason,
            }

        panel_ch = env["panel_channel"]
        embed, components = self.build_panel_embed_and_components(
            guild_id=guild_id_str,
            panel_locale=panel_locale,
            panel_title=panel_title,
            panel_description=panel_desc,
            categories=categories,
            publish_version=publish_version,
        )

        try:
            # 1. Same channel update: edit existing panel message in place if it still exists
            if prev_channel_id == panel_channel_id and prev_message_id.isdigit() and hasattr(panel_ch, "fetch_message"):
                try:
                    existing_msg = await panel_ch.fetch_message(int(prev_message_id))
                    if existing_msg is not None:
                        await existing_msg.edit(
                            embed=embed,
                            components=components,
                            allowed_mentions=disnake.AllowedMentions.none(),
                        )
                        return {
                            "kind": "ticket_panel",
                            "guildId": guild_id_str,
                            "version": publish_version,
                            "success": True,
                            "channelId": panel_channel_id,
                            "messageId": str(existing_msg.id),
                            "reason": None,
                        }
                except disnake.NotFound:
                    pass
                except LookupError:
                    pass

            # 2. Lost-ACK / retry idempotency: check if a message with footer `pv{publish_version}` was already sent
            footer_marker = embed.footer.text
            if hasattr(panel_ch, "history"):
                requested = directive.get("requestedAtUtc")
                after = datetime.fromisoformat(requested.replace("Z", "+00:00")) - timedelta(seconds=30) if requested else None
                async for recent in panel_ch.history(limit=None, after=after):
                    if recent.author.id == self.bot.user.id:
                        for emb in getattr(recent, "embeds", []) or []:
                            f_txt = getattr(getattr(emb, "footer", None), "text", "") or ""
                            if f_txt == footer_marker:
                                return {
                                    "kind": "ticket_panel",
                                    "guildId": guild_id_str,
                                    "version": publish_version,
                                    "success": True,
                                    "channelId": panel_channel_id,
                                    "messageId": str(recent.id),
                                    "reason": None,
                                }

            # 3. Send new panel message
            sent_msg = await panel_ch.send(
                embed=embed,
                components=components,
                allowed_mentions=disnake.AllowedMentions.none(),
            )

            # 4. Best-effort disable old panel message if switching channels so users visually see it was superseded
            if (
                prev_channel_id
                and prev_message_id.isdigit()
                and (prev_channel_id != panel_channel_id or prev_message_id != str(sent_msg.id))
            ):
                old_ch = guild.get_channel(int(prev_channel_id)) if prev_channel_id.isdigit() else None
                if old_ch is not None and hasattr(old_ch, "fetch_message"):
                    try:
                        old_msg = await old_ch.fetch_message(int(prev_message_id))
                        if old_msg is not None:
                            loc = panel_locale if panel_locale in ("zh-TW", "en-US", "ja") else "zh-TW"
                            disabled_btn = ui.Button(
                                style=disnake.ButtonStyle.secondary,
                                label=t(loc, "ticket.panel.default_title")[:80],
                                custom_id=f"sudo_tkt:expired:{guild_id_str}",
                                disabled=True,
                            )
                            await old_msg.edit(components=[[disabled_btn]])
                    except (disnake.HTTPException, LookupError, OSError) as exc:
                        log.warning("Ticket old panel cleanup failed: %s", type(exc).__name__)

            return {
                "kind": "ticket_panel",
                "guildId": guild_id_str,
                "version": publish_version,
                "success": True,
                "channelId": panel_channel_id,
                "messageId": str(sent_msg.id),
                "reason": None,
            }
        except Exception as exc:
            if isinstance(exc, (asyncio.TimeoutError, OSError)) or (isinstance(exc, disnake.HTTPException) and exc.status >= 500):
                # Preserve the same publish version so the next sync can identify a lost send.
                log.warning("Ticket panel pending reconciliation: %s", type(exc).__name__)
                return {"retry": True}
            return {
                "kind": "ticket_panel",
                "guildId": guild_id_str,
                "version": publish_version,
                "success": False,
                "channelId": "",
                "messageId": "",
                "reason": f"Discord 面板發布失敗（{type(exc).__name__}）。請確認 Bot 頻道權限後重試。",
            }

    def _format_my_ticket_reply(self, locale: str, guild: Any, active: Optional[TicketRecord]) -> str:
        if active is None or active.status == "Creating" and not active.channel_id:
            if active is not None and active.status == "Creating":
                return t(locale, "ticket.reply.creating_in_progress")
            return t(locale, "ticket.reply.no_active_ticket")

        num_str = format_ticket_number(active.ticket_number)
        ch_obj = guild.get_channel(int(active.channel_id)) if active.channel_id.isdigit() else None
        ch_ref = (
            f"<#{active.channel_id}>"
            if (ch_obj is not None and active.channel_exists)
            else t(locale, "ticket.reply.channel_missing_inline")
        )
        assignee = (
            f"<@{active.claimed_by_user_id}>"
            if active.claimed_by_user_id
            else t(locale, "ticket.channel.unassigned")
        )
        return t(
            locale,
            "ticket.reply.my_ticket_info",
            number=num_str,
            category=active.category_name or active.category_id,
            status=t(locale, status_key_for_ticket(active.status)),
            assignee=assignee,
            channel_ref=ch_ref,
        )

    @commands.slash_command(
        name=L("cmd.my_ticket.name", default="my_ticket"),
        description=L("cmd.my_ticket.desc"),
        dm_permission=False,
    )
    async def my_ticket(self, inter):
        locale = resolve_locale(inter)
        if inter.guild is None:
            await inter.response.send_message(t(locale, "ticket.reply.guild_only"), ephemeral=True)
            return
        actor = getattr(inter, "author", None) or getattr(inter, "user", None)
        active = await asyncio.to_thread(self.store.get_active_user_ticket, inter.guild.id, actor.id)
        reply = self._format_my_ticket_reply(locale, inter.guild, active)
        await inter.response.send_message(reply, ephemeral=True)

    @commands.Cog.listener("on_button_click")
    async def handle_ticket_button_click(self, inter: disnake.MessageInteraction):
        cid = getattr(getattr(inter, "component", None), "custom_id", None) or getattr(inter, "custom_id", "") or ""
        if not cid.startswith("sudo_tkt:"):
            return
        parts = cid.split(":")
        action = parts[1] if len(parts) >= 2 else ""

        if action == "expired":
            locale = resolve_locale(inter)
            await inter.response.send_message(t(locale, "ticket.reply.panel_invalid"), ephemeral=True)
            return

        if action == "mine" and len(parts) >= 3:
            await self._handle_view_my_ticket_button(inter, parts[2])
            return

        if action == "open" and len(parts) >= 4:
            await self._handle_panel_open_trigger(inter, parts[2], parts[3])
            return

        if action in ("claim", "close") and len(parts) == 4:
            if inter.guild is None or parts[2] != str(inter.guild.id) or not parts[3].isdigit():
                await inter.response.send_message(t(inter, "ticket.reply.cross_guild_denied"), ephemeral=True)
                return
            key = (inter.guild.id, int(parts[3]))
            lock = self._control_locks.setdefault(key, asyncio.Lock())
            async with lock:
                try:
                    await self._handle_control(inter, action, key[1])
                except (RuntimeError, asyncio.TimeoutError, OSError, disnake.HTTPException, LookupError) as exc:
                    log.warning("Ticket control failed: %s", type(exc).__name__)
                    respond = inter.followup.send if inter.response.is_done() else inter.response.send_message
                    await respond(t(inter, "ticket.reply.unconfirmed"), ephemeral=True)

    @commands.Cog.listener("on_dropdown")
    async def handle_ticket_dropdown(self, inter: disnake.MessageInteraction):
        cid = getattr(getattr(inter, "component", None), "custom_id", None) or getattr(inter, "custom_id", "") or ""
        if not cid.startswith("sudo_tkt:select:"):
            return
        parts = cid.split(":")
        guild_id_str = parts[2] if len(parts) >= 3 else ""
        values = list(getattr(inter, "values", []) or [])
        if not values:
            return
        await self._handle_panel_open_trigger(inter, guild_id_str, str(values[0]))

    @commands.Cog.listener("on_modal_submit")
    async def handle_ticket_modal_submit(self, inter: disnake.ModalInteraction):
        cid = getattr(inter, "custom_id", "") or ""
        if not cid.startswith("sudo_tkt:modal:"):
            return
        parts = cid.split(":")
        if len(parts) < 5:
            return
        guild_id_str, category_id, panel_msg_id = parts[2], parts[3], parts[4]
        try:
            await self._process_ticket_creation_modal(inter, guild_id_str, category_id, panel_msg_id)
        except (RuntimeError, asyncio.TimeoutError, OSError, disnake.HTTPException) as exc:
            log.warning("Ticket modal processing interrupted (%s)", type(exc).__name__)
            respond = inter.followup.send if inter.response.is_done() else inter.response.send_message
            await respond(t(resolve_locale(inter), "ticket.reply.unconfirmed"), ephemeral=True)

    async def _handle_view_my_ticket_button(self, inter: disnake.MessageInteraction, panel_guild_id: str):
        locale = resolve_locale(inter)
        if inter.guild is None or str(inter.guild.id) != str(panel_guild_id):
            await inter.response.send_message(t(locale, "ticket.reply.cross_guild_denied"), ephemeral=True)
            return
        actor = getattr(inter, "author", None) or getattr(inter, "user", None)
        active = await asyncio.to_thread(self.store.get_active_user_ticket, inter.guild.id, actor.id)
        await inter.response.send_message(self._format_my_ticket_reply(locale, inter.guild, active), ephemeral=True)

    async def _handle_panel_open_trigger(
        self,
        inter: disnake.MessageInteraction,
        panel_guild_id: str,
        category_id: str,
    ):
        locale = resolve_locale(inter)
        if inter.guild is None or str(inter.guild.id) != str(panel_guild_id):
            await inter.response.send_message(t(locale, "ticket.reply.cross_guild_denied"), ephemeral=True)
            return

        settings = await asyncio.to_thread(self.store.get_guild_settings, inter.guild.id, force_refresh=True)
        msg_id_str = str(getattr(getattr(inter, "message", None), "id", "") or "")
        ch_id_str = str(getattr(getattr(inter, "channel", None), "id", "") or "")
        if (
            settings is None
            or not settings.published_message_id
            or msg_id_str != settings.published_message_id
            or ch_id_str != settings.published_channel_id
        ):
            await inter.response.send_message(t(locale, "ticket.reply.panel_invalid"), ephemeral=True)
            return

        cat = next((c for c in settings.categories if c.category_id == category_id and c.enabled), None)
        if cat is None:
            await inter.response.send_message(t(locale, "ticket.reply.category_disabled"), ephemeral=True)
            return

        actor = getattr(inter, "author", None) or getattr(inter, "user", None)
        user_lock = self._get_user_lock(inter.guild.id, actor.id)
        if user_lock.locked():
            await inter.response.send_message(t(locale, "ticket.reply.creating_in_progress"), ephemeral=True)
            return

        existing = await asyncio.to_thread(self.store.get_active_user_ticket, inter.guild.id, actor.id)
        if existing is not None and existing.status != "Creating":
            ch_obj = inter.guild.get_channel(int(existing.channel_id)) if existing.channel_id.isdigit() else None
            ch_ref = (
                f"<#{existing.channel_id}>"
                if ch_obj is not None
                else t(locale, "ticket.reply.channel_missing_inline")
            )
            await inter.response.send_message(
                t(
                    locale,
                    "ticket.reply.already_open",
                    number=format_ticket_number(existing.ticket_number),
                    channel_ref=ch_ref,
                ),
                ephemeral=True,
            )
            return

        modal_title = t(locale, "ticket.modal.title", category=cat.name)[:45]
        issue_input = ui.TextInput(
            label=t(locale, "ticket.modal.issue_label")[:45],
            custom_id="issue_summary",
            style=disnake.TextInputStyle.paragraph,
            placeholder=t(locale, "ticket.modal.issue_placeholder")[:100],
            required=True,
            min_length=2,
            max_length=1000,
        )
        modal = ui.Modal(
            title=modal_title,
            custom_id=f"sudo_tkt:modal:{inter.guild.id}:{cat.category_id}:{msg_id_str}",
            components=[issue_input],
        )
        await inter.response.send_modal(modal)

    async def _process_ticket_creation_modal(
        self,
        inter: disnake.ModalInteraction,
        guild_id_str: str,
        category_id: str,
        panel_msg_id: str,
    ):
        locale = resolve_locale(inter)
        if inter.guild is None or str(inter.guild.id) != str(guild_id_str):
            await inter.response.send_message(t(locale, "ticket.reply.cross_guild_denied"), ephemeral=True)
            return

        raw_values = getattr(inter, "text_values", None) or {}
        raw_issue = raw_values.get("issue_summary", "")
        issue_text = sanitize_issue_text(raw_issue)
        if not issue_text:
            await inter.response.send_message(t(locale, "ticket.reply.issue_empty"), ephemeral=True)
            return

        actor = getattr(inter, "author", None) or getattr(inter, "user", None)
        user_lock = self._get_user_lock(inter.guild.id, actor.id)
        if user_lock.locked():
            await inter.response.send_message(t(locale, "ticket.reply.creating_in_progress"), ephemeral=True)
            return

        async with user_lock:
            if not inter.response.is_done():
                await inter.response.defer(ephemeral=True)

            settings = await asyncio.to_thread(self.store.get_guild_settings, inter.guild.id, force_refresh=True)
            if (settings is None or not settings.published_channel_id.isdigit()
                    or not panel_msg_id.isdigit() or panel_msg_id != settings.published_message_id):
                await inter.followup.send(t(locale, "ticket.reply.panel_invalid"), ephemeral=True)
                return

            # The panel may disappear while the member is filling in the modal.
            panel_channel = inter.guild.get_channel(int(settings.published_channel_id))
            try:
                panel = await panel_channel.fetch_message(int(panel_msg_id)) if panel_channel else None
            except (disnake.NotFound, LookupError):
                panel = None
            if panel is None or panel.author.id != self.bot.user.id:
                await inter.followup.send(t(locale, "ticket.reply.panel_invalid"), ephemeral=True)
                return

            cat = next((c for c in settings.categories if c.category_id == category_id and c.enabled), None)
            if cat is None:
                await inter.followup.send(t(locale, "ticket.reply.category_disabled"), ephemeral=True)
                return

            ok, _, env = self._validate_guild_ticket_environment(
                guild=inter.guild,
                panel_channel_id=settings.panel_channel_id,
                open_category_id=settings.open_category_id,
                archive_category_id=settings.archive_category_id,
                support_role_ids=settings.support_role_ids,
                categories=settings.categories,
                require_panel_channel=False,
            )
            if not ok:
                await inter.followup.send(
                    t(locale, "ticket.reply.create_failed", reason=t(locale, "ticket.reply.check_permissions")),
                    ephemeral=True,
                )
                return

            outcome, ticket = await asyncio.to_thread(
                self.store.begin_ticket_creation,
                inter.guild.id,
                actor.id,
                str(getattr(actor, "display_name", None) or getattr(actor, "name", actor.id)),
                category_id,
            )
            if outcome == "not_configured":
                await inter.followup.send(t(locale, "ticket.reply.panel_invalid"), ephemeral=True)
                return
            if outcome == "category_disabled" or ticket is None:
                await inter.followup.send(t(locale, "ticket.reply.category_disabled"), ephemeral=True)
                return
            if outcome == "existing_active":
                ch_obj = inter.guild.get_channel(int(ticket.channel_id)) if ticket.channel_id.isdigit() else None
                ch_ref = (
                    f"<#{ticket.channel_id}>"
                    if ch_obj is not None
                    else t(locale, "ticket.reply.channel_missing_inline")
                )
                await inter.followup.send(
                    t(
                        locale,
                        "ticket.reply.already_open",
                        number=format_ticket_number(ticket.ticket_number),
                        channel_ref=ch_ref,
                    ),
                    ephemeral=True,
                )
                return

            # `outcome` is either `created` or `resume_creating` (e.g. retry after lost Discord create response!)
            expected_name = build_ticket_channel_name(ticket.ticket_number)
            expected_topic = build_ticket_channel_topic(inter.guild.id, ticket.ticket_number)
            bot_member = env["me"]
            open_category = env["open_category"]
            support_roles = env["support_roles"]
            live_requester = (
                inter.guild.get_member(actor.id) if hasattr(inter.guild, "get_member") else None
            ) or actor

            created_channel_id = ticket.channel_id
            try:
                ticket_channel = None
                if outcome == "resume_creating":
                    # Gateway caches may lag a successful Discord POST whose response was lost.
                    channels = await inter.guild.fetch_channels()
                    ticket_channel = next((ch for ch in channels if
                        (created_channel_id and str(ch.id) == created_channel_id) or
                        (not created_channel_id and getattr(ch, "topic", None) == expected_topic
                         and ch.name == expected_name and ch.category == open_category)), None)
                    if created_channel_id and ticket_channel is None:
                        raise LookupError("Ticket channel unavailable")
                overwrites = {
                    inter.guild.default_role: disnake.PermissionOverwrite(
                        view_channel=False, send_messages=False
                    ),
                    live_requester: disnake.PermissionOverwrite(
                        view_channel=True,
                        send_messages=True,
                        read_message_history=True,
                        attach_files=True,
                        embed_links=True,
                    ),
                    bot_member: disnake.PermissionOverwrite(
                        view_channel=True,
                        send_messages=True,
                        read_message_history=True,
                        manage_channels=True,
                        manage_roles=True,
                        embed_links=True,
                    ),
                }
                for role in support_roles:
                    overwrites[role] = disnake.PermissionOverwrite(
                        view_channel=True,
                        send_messages=True,
                        read_message_history=True,
                        attach_files=True,
                        embed_links=True,
                    )
                if ticket_channel is not None:
                    created_channel_id = str(ticket_channel.id)
                    # Never post the issue until the recovered channel has the exact private ACL.
                    await ticket_channel.edit(overwrites=overwrites)
                else:
                    ticket_channel = await inter.guild.create_text_channel(
                        name=expected_name,
                        category=open_category,
                        topic=expected_topic,
                        overwrites=overwrites,
                    )
                    created_channel_id = str(ticket_channel.id)

                # Check if control message already exists (retry idempotency)
                ctrl_msg = None
                if ticket.control_message_id.isdigit() and hasattr(ticket_channel, "fetch_message"):
                    try:
                        ctrl_msg = await ticket_channel.fetch_message(int(ticket.control_message_id))
                    except (disnake.NotFound, LookupError):
                        ctrl_msg = None

                if ctrl_msg is None and outcome == "resume_creating":
                    async for m in ticket_channel.history(limit=None):
                        if m.author.id == self.bot.user.id:
                            for emb in getattr(m, "embeds", []) or []:
                                f_txt = getattr(getattr(emb, "footer", None), "text", "") or ""
                                if f_txt == f"Ticket ID: {ticket.id}":
                                    ctrl_msg = m
                                    break
                        if ctrl_msg is not None:
                            break

                if ctrl_msg is None:
                    preview_ticket = TicketRecord(
                        id=ticket.id,
                        guild_id=ticket.guild_id,
                        ticket_number=ticket.ticket_number,
                        requester_user_id=ticket.requester_user_id,
                        requester_display_name=ticket.requester_display_name,
                        category_id=ticket.category_id,
                        category_name=ticket.category_name,
                        status="Open",
                        channel_id=created_channel_id,
                    )
                    card_embed, card_components = self.build_ticket_control_embed_and_components(
                        guild_id=str(inter.guild.id),
                        panel_locale=settings.panel_locale,
                        ticket=preview_ticket,
                        issue_text=issue_text,
                    )
                    ping_text = t(
                        settings.panel_locale,
                        "ticket.channel.welcome_ping",
                        user_id=actor.id,
                    )
                    ctrl_msg = await ticket_channel.send(
                        content=ping_text,
                        embed=card_embed,
                        components=card_components,
                        allowed_mentions=disnake.AllowedMentions(
                            everyone=False,
                            roles=False,
                            users=[live_requester],
                        ),
                    )

                result, finalized = await asyncio.to_thread(
                    self.store.complete_ticket_creation,
                    inter.guild.id,
                    ticket.id,
                    True,
                    created_channel_id,
                    str(ctrl_msg.id),
                    None,
                )
                if result != "opened" or not finalized or finalized.status != "Open":
                    raise RuntimeError("Creation not confirmed")
            except Exception as exc:
                err_summary = f"Discord 建立工單頻道或貼文失敗（{type(exc).__name__}）"
                await asyncio.to_thread(
                    self.store.complete_ticket_creation,
                    inter.guild.id,
                    ticket.id,
                    False,
                    created_channel_id,
                    "",
                    err_summary,
                    not isinstance(exc, disnake.HTTPException) or exc.status >= 500,
                )
                await inter.followup.send(
                    t(locale, "ticket.reply.create_failed", reason=t(locale, "ticket.reply.check_permissions")),
                    ephemeral=True,
                )
                return

            await inter.followup.send(
                t(locale, "ticket.reply.created", number=format_ticket_number(finalized.ticket_number),
                  channel_id=created_channel_id), ephemeral=True,
            )

    @staticmethod
    def _extract_existing_issue_text_from_message(msg: Any, panel_locale: str) -> str:
        embeds = getattr(msg, "embeds", None) or []
        if embeds:
            fields = getattr(embeds[0], "fields", None) or []
            if len(fields) >= 5:
                return str(getattr(fields[-1], "value", "") or "-")
            issue_labels = {
                t("zh-TW", "ticket.channel.field_issue"),
                t("en-US", "ticket.channel.field_issue"),
                t("ja", "ticket.channel.field_issue"),
            }
            for fld in fields:
                if getattr(fld, "name", "") in issue_labels:
                    return str(getattr(fld, "value", "") or "-")
        return "-"

    async def _handle_control(self, inter, action, ticket_id):
        locale = resolve_locale(inter)
        actor = await inter.guild.fetch_member(inter.author.id)
        settings = await asyncio.to_thread(self.store.get_guild_settings, inter.guild.id, force_refresh=True)
        if not settings or not self.is_authorized_ticket_staff(inter.guild, actor, settings):
            await inter.response.send_message(t(locale, "ticket.reply.not_staff"), ephemeral=True)
            return

        existing = await asyncio.to_thread(self.store.get_ticket_by_id, inter.guild.id, ticket_id)
        if existing is None:
            await inter.response.send_message(t(locale, "ticket.reply.ticket_not_found"), ephemeral=True)
            return

        ticket_channel = inter.guild.get_channel(int(existing.channel_id)) if existing.channel_id.isdigit() else None
        if ticket_channel is None:
            await inter.response.send_message(t(locale, "ticket.reply.channel_deleted"), ephemeral=True)
            return

        if not inter.response.is_done():
            await inter.response.defer(ephemeral=True)

        if (str(inter.channel.id) != existing.channel_id
                or str(inter.message.id) != existing.control_message_id
                or inter.message.author.id != self.bot.user.id):
            await inter.followup.send(t(locale, "ticket.reply.ticket_not_found"), ephemeral=True)
            return

        if action == "close":
            await self._handle_close_button(inter, ticket_id, actor, settings)
            return

        if existing.status == "Claimed":
            outcome, updated = "already_claimed", existing
        else:
            staff_name = str(getattr(actor, "display_name", None) or getattr(actor, "name", actor.id))
            outcome, updated = await asyncio.to_thread(
                self.store.claim_ticket,
                inter.guild.id,
                ticket_id,
                actor.id,
                staff_name,
            )

        if outcome == "not_found" or updated is None:
            await inter.followup.send(t(locale, "ticket.reply.ticket_not_found"), ephemeral=True)
            return
        if outcome == "already_closed":
            await inter.followup.send(t(locale, "ticket.reply.already_closed"), ephemeral=True)
            return
        if outcome not in ("claimed", "already_claimed"):
            await inter.followup.send(t(locale, "ticket.reply.archive_in_progress"), ephemeral=True)
            return

        synced = await self._sync_claim(inter.guild, updated, settings, fresh=outcome == "claimed")
        if outcome == "already_claimed":
            reply = t(locale, "ticket.reply.already_claimed", staff_id=updated.claimed_by_user_id)
        elif not synced:
            reply = t(locale, "ticket.reply.claim_refresh_failed")
        else:
            reply = t(locale, "ticket.reply.claim_success", number=format_ticket_number(updated.ticket_number))
        await inter.followup.send(reply, ephemeral=True)

    async def _sync_claim(self, guild, ticket, settings, *, fresh=False):
        """Caller holds the ticket lock. Only the committed winner may appear on Discord."""
        if ticket.status != "Claimed" or ticket.claim_synced:
            return ticket.claim_synced
        winner = ticket.claimed_by_user_id
        if not winner or not settings or not ticket.channel_id.isdigit() or not ticket.control_message_id.isdigit():
            return False
        channel = guild.get_channel(int(ticket.channel_id))
        if not channel:
            return False

        try:
            card = await channel.fetch_message(int(ticket.control_message_id))
            if card.author.id != self.bot.user.id or not card.embeds:
                return False
            locale = settings.panel_locale
            embed, buttons = self.build_ticket_control_embed_and_components(
                guild_id=str(guild.id), panel_locale=locale, ticket=ticket,
                issue_text=self._extract_existing_issue_text_from_message(card, locale),
            )
            fields = card.embeds[0].fields
            row = card.components[0] if card.components else []
            controls = getattr(row, "children", row)
            if (len(fields) < 4 or fields[3].value != f"<@{winner}>"
                    or not controls or not controls[0].disabled):
                await card.edit(embed=embed, components=buttons, allowed_mentions=disnake.AllowedMentions.none())

            # A timeout may mean the notice arrived but its response or DB acknowledgement was lost.
            # One private channel per ticket. Match only our own notice, even after a locale change.
            sent = False
            if not fresh:
                notices = {t(loc, "ticket.channel.claimed_notice", staff_id=winner)
                           for loc in ("zh-TW", "en-US", "ja")}
                async for message in channel.history(limit=None, after=card):
                    if message.author.id == self.bot.user.id and message.content in notices:
                        sent = True
                        break
            if not sent:
                await channel.send(t(locale, "ticket.channel.claimed_notice", staff_id=winner),
                                   allowed_mentions=disnake.AllowedMentions.none())
            return await asyncio.to_thread(self.store.confirm_claim_sync, ticket)
        except (RuntimeError, asyncio.TimeoutError, OSError, disnake.HTTPException, LookupError) as exc:
            log.warning("Ticket %s claim sync pending (%s)", ticket.id, type(exc).__name__)
            return False

    async def _handle_close_button(self, inter, ticket_id, actor, settings):
        locale = resolve_locale(inter)
        begin_outcome, ticket = await asyncio.to_thread(
            self.store.begin_ticket_archive,
            inter.guild.id,
            ticket_id,
            actor.id,
        )
        if begin_outcome == "not_found" or ticket is None:
            await inter.followup.send(t(locale, "ticket.reply.ticket_not_found"), ephemeral=True)
            return
        if begin_outcome == "already_closed":
            await inter.followup.send(t(locale, "ticket.reply.already_closed"), ephemeral=True)
            return
        if begin_outcome == "in_progress":
            await inter.followup.send(t(locale, "ticket.reply.archive_in_progress"), ephemeral=True)
            return
        if begin_outcome != "started":
            await inter.followup.send(t(locale, "ticket.reply.ticket_not_found"), ephemeral=True)
            return

        closed = await self._archive(inter.guild, ticket, actor, settings)
        if closed:
            await inter.followup.send(t(locale, "ticket.reply.close_success",
                                        number=format_ticket_number(ticket.ticket_number)), ephemeral=True)
        else:
            await inter.followup.send(t(locale, "ticket.reply.close_failed",
                                        reason=t(locale, "ticket.reply.check_permissions")), ephemeral=True)

    async def _archive(self, guild, ticket, actor, settings):
        """Move and lock first. Editing the card is the final required Discord operation."""
        channel = guild.get_channel(int(ticket.channel_id)) if ticket.channel_id.isdigit() else None
        error = None
        try:
            if channel is None:
                raise LookupError("channel")
            if not settings or not self.is_authorized_ticket_staff(guild, actor, settings):
                raise PermissionError("staff")
            ok, reason, env = self._validate_guild_ticket_environment(
                guild, settings.panel_channel_id, settings.open_category_id,
                settings.archive_category_id, settings.support_role_ids,
                settings.categories, require_panel_channel=False,
            )
            if not ok:
                raise PermissionError(reason)
            card = await channel.fetch_message(int(ticket.control_message_id))
            if card.author.id != self.bot.user.id:
                raise PermissionError("card")
            deny = disnake.PermissionOverwrite(view_channel=False, send_messages=False)
            requester = guild.get_member(int(ticket.requester_user_id)) or disnake.Object(id=int(ticket.requester_user_id))
            overwrites = {
                guild.default_role: deny,
                requester: deny,
                env["me"]: disnake.PermissionOverwrite(
                    view_channel=True, send_messages=True, read_message_history=True,
                    manage_channels=True, manage_roles=True, embed_links=True,
                ),
            }
            # A newly configured role must not gain access to existing private conversations.
            previous = channel.overwrites
            for role in env["support_roles"]:
                if role in previous and previous[role].view_channel is True:
                    overwrites[role] = disnake.PermissionOverwrite(
                        view_channel=True, send_messages=True, read_message_history=True,
                    )
            await channel.edit(category=env["archive_category"], overwrites=overwrites)
            embed, buttons = self.build_ticket_control_embed_and_components(
                guild_id=str(guild.id), panel_locale=settings.panel_locale,
                ticket=replace(ticket, status="Closed"),
                issue_text=self._extract_existing_issue_text_from_message(card, settings.panel_locale),
                disable_all=True,
            )
            await card.edit(embed=embed, components=buttons, allowed_mentions=disnake.AllowedMentions.none())
        except (asyncio.TimeoutError, OSError, disnake.HTTPException, LookupError, ValueError) as exc:
            error = f"封存未完成（{type(exc).__name__}）"
            if isinstance(exc, PermissionError):
                error = str(exc)
        result, updated = await asyncio.to_thread(
            self.store.complete_ticket_archive, guild.id, ticket.id, error is None, ticket.archive_actor_id,
            getattr(actor, "display_name", ""), channel is not None, error,
        )
        return result == "closed" and updated is not None and updated.status == "Closed"

    @commands.Cog.listener()
    async def on_ready(self):
        if self.store.supabase_client.is_configured and not self.recover_archives.is_running():
            self.recover_archives.start()

    def cog_unload(self):
        self.recover_archives.cancel()

    @tasks.loop(seconds=60)
    async def recover_archives(self):
        # Single gateway instance. Reconcile interrupted writes even if buttons are already disabled.
        for guild in self.bot.guilds:
            if getattr(guild, "unavailable", False):
                continue
            try:
                rows = await asyncio.to_thread(self.store.pending_discord_updates, guild.id)
                for row in rows:
                    lock = self._control_locks.setdefault((guild.id, row.id), asyncio.Lock())
                    async with lock:
                        ticket = await asyncio.to_thread(self.store.get_ticket_by_id, guild.id, row.id)
                        if not ticket or ticket.status not in ("Archiving", "Claimed"):
                            continue
                        settings = await asyncio.to_thread(self.store.get_guild_settings, guild.id, force_refresh=True)
                        if ticket.status == "Claimed":
                            await self._sync_claim(guild, ticket, settings)
                            continue
                        if not ticket.archive_actor_id:
                            continue
                        try:
                            actor = await guild.fetch_member(int(ticket.archive_actor_id))
                        except (disnake.NotFound, LookupError):
                            actor = None
                        await self._archive(guild, ticket, actor, settings)
            except Exception as exc:
                log.warning("Ticket reconciliation failed: %s", type(exc).__name__)


def setup(bot):
    bot.add_cog(Ticket(bot))
