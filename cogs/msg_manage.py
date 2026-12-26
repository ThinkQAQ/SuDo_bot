import asyncio
from datetime import datetime, timedelta, timezone
import disnake
from disnake import Event
from disnake.ext import commands, tasks
from core.any import CogExtension
from util.audit_var import AuditData
from util.i18n import L, LocalizedConfirmView, resolve_locale, t
from util.msg_manage_store import MessageLogUpdateResult, MsgManageStore, get_msg_manage_store


class YesNoButton(LocalizedConfirmView):
    pass


class MsgManage(CogExtension):
    def __init__(
        self,
        bot,
        store: MsgManageStore | None = None,
        start_background_tasks: bool = True,
    ):
        super().__init__(bot)
        self._custom_store = store
        self.bot_delete_edit = False  # whether is bot delete/edit message
        if start_background_tasks:
            self.clean_audit_variable.start()

    @property
    def store(self) -> MsgManageStore:
        return self._custom_store or get_msg_manage_store()

    def cog_unload(self):
        if self.clean_audit_variable.is_running():
            self.clean_audit_variable.cancel()

    @commands.Cog.listener()
    async def on_message(self, message):
        if message.author == self.bot.user:
            return

    @commands.slash_command(
        name=L("cmd.clear.name", default="clear"),
        description=L("cmd.clear.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def clear(
        self,
        inter,
        num: int = commands.Param(
            name=L("opt.clear.num.name", default="n"),
            description=L("opt.clear.num.desc"),
            ge=0,
        ),
    ):
        locale = resolve_locale(inter)
        deferred = False
        if not inter.response.is_done():
            await inter.response.defer(ephemeral=True)
            deferred = True

        self.bot_delete_edit = True
        try:
            deleted = await inter.channel.purge(limit=num, bulk=True)
        finally:
            self.bot_delete_edit = False

        count = len(deleted) if isinstance(deleted, list) else num
        reply = t(locale, "reply.clear.done", count=count)
        if deferred or inter.response.is_done():
            await inter.followup.send(reply, ephemeral=True)
        else:
            await inter.response.send_message(reply, ephemeral=True)

    async def _send_reply(self, inter, text: str, deferred: bool = False):
        if deferred or inter.response.is_done():
            await inter.followup.send(text)
        else:
            await inter.response.send_message(text)

    @staticmethod
    def _format_store_result(locale: str, result: MessageLogUpdateResult, success_key: str) -> str:
        if result.applied:
            return t(locale, success_key)
        if result.reason_key:
            return t(locale, result.reason_key)
        return result.reason or t(locale, "reply.msg_manage.not_applied_fallback")

    @commands.slash_command(
        name=L("cmd.set_msg_delete_ch.name", default="set_msg_delete_ch"),
        description=L("cmd.set_msg_delete_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_msg_delete_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_msg_delete_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild
        answer = YesNoButton(locale, author_id=getattr(inter.author, "id", None))

        if channel_id == 0:
            deferred = False
            if not self.store.peek_is_ready() and not inter.response.is_done():
                await inter.response.defer()
                deferred = True
            result = await asyncio.to_thread(self.store.try_set_delete_channel, guild.id, "")
            reply = self._format_store_result(locale, result, "common.clear_success")
            await self._send_reply(inter, reply, deferred=deferred)
            return

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message(t(locale, "common.channel_not_found"))
            return

        cached_has = self.store.peek_has_delete_channel(guild.id)
        deferred = False
        if cached_has is None:
            await inter.response.defer()
            deferred = True
            has_existing = await asyncio.to_thread(self.store.has_delete_channel, guild.id)
        else:
            has_existing = cached_has

        if has_existing:
            prompt_text = t(locale, "reply.set_msg_delete_ch.confirm_overwrite")
            if deferred or inter.response.is_done():
                msg = await inter.followup.send(prompt_text, view=answer, wait=True)
            else:
                await inter.response.send_message(prompt_text, view=answer)
                msg = await inter.original_response()

            def check(i: disnake.MessageInteraction):
                return i.message.id == msg.id and i.author == inter.author

            await self.bot.wait_for(Event.button_click, check=check)
            if not answer.value:
                return
        elif not deferred and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_set_delete_channel, guild.id, channel_id)
        reply = self._format_store_result(locale, result, "common.setup_success")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(
        name=L("cmd.set_msg_edit_ch.name", default="set_msg_edit_ch"),
        description=L("cmd.set_msg_edit_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_msg_edit_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_msg_edit_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild
        answer = YesNoButton(locale, author_id=getattr(inter.author, "id", None))

        if channel_id == 0:
            deferred = False
            if not self.store.peek_is_ready() and not inter.response.is_done():
                await inter.response.defer()
                deferred = True
            result = await asyncio.to_thread(self.store.try_set_edit_channel, guild.id, "")
            reply = self._format_store_result(locale, result, "common.clear_success")
            await self._send_reply(inter, reply, deferred=deferred)
            return

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message(t(locale, "common.channel_not_found"))
            return

        cached_has = self.store.peek_has_edit_channel(guild.id)
        deferred = False
        if cached_has is None:
            await inter.response.defer()
            deferred = True
            has_existing = await asyncio.to_thread(self.store.has_edit_channel, guild.id)
        else:
            has_existing = cached_has

        if has_existing:
            prompt_text = t(locale, "reply.set_msg_edit_ch.confirm_overwrite")
            if deferred or inter.response.is_done():
                msg = await inter.followup.send(prompt_text, view=answer, wait=True)
            else:
                await inter.response.send_message(prompt_text, view=answer)
                msg = await inter.original_response()

            def check(i: disnake.MessageInteraction):
                return i.message.id == msg.id and i.author == inter.author

            await self.bot.wait_for(Event.button_click, check=check)
            if not answer.value:
                return
        elif not deferred and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_set_edit_channel, guild.id, channel_id)
        reply = self._format_store_result(locale, result, "common.setup_success")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(
        name=L("cmd.set_non_listening_msg_ch.name", default="set_non_listening_msg_ch"),
        description=L("cmd.set_non_listening_msg_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_non_listening_msg_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_non_listening_msg_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message(t(locale, "common.channel_not_found"))
            return

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_add_ignored_channel, guild.id, channel_id)
        reply = self._format_store_result(locale, result, "common.setup_success")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(
        name=L("cmd.remove_non_listening_msg_ch.name", default="remove_non_listening_msg_ch"),
        description=L("cmd.remove_non_listening_msg_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def remove_non_listening_msg_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.remove_non_listening_msg_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_remove_ignored_channel, guild.id, channel_id)
        if not result.applied:
            reply = (
                t(locale, result.reason_key)
                if result.reason_key
                else (result.reason or t(locale, "reply.msg_manage.not_applied_fallback"))
            )
            await self._send_reply(inter, reply, deferred=deferred)
            return
        if not result.changed:
            await self._send_reply(inter, t(locale, "reply.remove_non_listening_msg_ch.not_ignored"), deferred=deferred)
            return
        await self._send_reply(inter, t(locale, "common.remove_success"), deferred=deferred)

    @commands.slash_command(
        name=L("cmd.list_msg_manage_setting.name", default="list_msg_manage_setting"),
        description=L("cmd.list_msg_manage_setting.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def list_msg_manage_setting(self, inter):
        locale = resolve_locale(inter)
        guild = inter.guild

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        cfg = await asyncio.to_thread(self.store.get_guild_config, guild.id)
        if cfg is None or (
            not cfg.edit_channel_id and not cfg.delete_channel_id and len(cfg.ignored_channel_ids) == 0
        ):
            await self._send_reply(inter, t(locale, "reply.list_msg_manage_setting.empty"), deferred=deferred)
            return

        none_text = t(locale, "common.none")
        edit_ch = none_text if not cfg.edit_channel_id else f"<#{cfg.edit_channel_id}>"
        del_ch = none_text if not cfg.delete_channel_id else f"<#{cfg.delete_channel_id}>"
        non_listen = (
            none_text
            if not cfg.ignored_channel_ids
            else "".join(f"<#{ch}>\n" for ch in cfg.ignored_channel_ids)
        )

        tz = timezone(timedelta(hours=8))
        timestamp = datetime.now(tz)

        embed = disnake.Embed(title=t(locale, "reply.list_msg_manage_setting.title"), color=0x00BFFF)
        avatar_obj = getattr(inter.author, "display_avatar", None) or getattr(inter.author, "avatar", None)
        icon_url = getattr(avatar_obj, "url", None)
        if icon_url:
            embed.set_author(name=str(inter.author), icon_url=icon_url)
        else:
            embed.set_author(name=str(inter.author))
        embed.add_field(name=t(locale, "reply.list_msg_manage_setting.field_edit"), value=edit_ch, inline=True)
        embed.add_field(name=t(locale, "reply.list_msg_manage_setting.field_delete"), value=del_ch, inline=False)
        embed.add_field(name=t(locale, "reply.list_msg_manage_setting.field_ignored"), value=non_listen, inline=False)
        embed.set_footer(text="\u200b")
        embed.timestamp = timestamp

        if deferred or inter.response.is_done():
            await inter.followup.send(embed=embed)
        else:
            await inter.response.send_message(embed=embed)

    @commands.Cog.listener("on_raw_message_delete")
    async def msg_delete(self, payload: disnake.RawMessageDeleteEvent):
        if payload.guild_id is None:
            return
        cfg = self.store.get_guild_config(payload.guild_id)
        if cfg is None:
            return
        del_ch = cfg.delete_channel_id
        if not del_ch or del_ch == str(payload.channel_id):
            return
        if str(payload.channel_id) in cfg.ignored_channel_ids:
            return
        if self.bot_delete_edit:
            return

        guild = self.bot.get_guild(payload.guild_id)
        if guild is None:
            return
        channel_id = int(del_ch)
        channel = guild.get_channel(channel_id) or self.bot.get_channel(channel_id)
        if channel is None:
            return

        if payload.cached_message is None:
            await channel.send(f"Message {payload.message_id} was be deleted in channel <#{payload.channel_id}>")
            return

        trigger_user = payload.cached_message.author
        msg = payload.cached_message

        if hasattr(guild, "audit_logs"):
            async for entry in guild.audit_logs(
                action=disnake.AuditLogAction.message_delete,
                after=datetime.now(tz=timezone.utc) - timedelta(minutes=6),
            ):
                if str(entry.id) not in AuditData.audit_data:
                    AuditData.audit_data[str(entry.id)] = {
                        "count": entry.extra.count,
                        "created_at": entry.created_at,
                        "user": entry.user,
                    }
                    trigger_user = entry.user
                else:
                    if entry.extra.count != AuditData.audit_data[str(entry.id)]["count"]:
                        AuditData.audit_data[str(entry.id)]["count"] = entry.extra.count
                        trigger_user = AuditData.audit_data[str(entry.id)]["user"]

        if getattr(msg, "attachments", None):
            attachment = ""
            for e in msg.attachments:
                attachment = attachment + "filename: " + e.filename + "\nurl: " + e.url + "\n"
            await channel.send(
                f"Attachment `{msg.author}`({msg.author.id}) send "
                + f"was deleted by `{trigger_user}`({trigger_user.id}) "
                + f"in channel <#{payload.channel_id}>\n"
                + attachment
            )
        else:
            await channel.send(
                f"A message `{msg.author}`({msg.author.id}) send "
                + f"was deleted by `{trigger_user}`({trigger_user.id}) "
                + f"in channel <#{payload.channel_id}>\n"
                + f"```{msg.content}```"
            )

    @commands.Cog.listener("on_raw_message_edit")
    async def msg_edit(self, payload: disnake.RawMessageUpdateEvent):
        if payload.guild_id is None:
            return
        cfg = self.store.get_guild_config(payload.guild_id)
        if cfg is None:
            return
        edit_ch = cfg.edit_channel_id
        if not edit_ch or edit_ch == str(payload.channel_id):
            return
        if str(payload.channel_id) in cfg.ignored_channel_ids:
            return
        if self.bot_delete_edit:
            return
        if payload.cached_message is not None and payload.cached_message.author == getattr(self.bot, "user", None):
            return

        guild = self.bot.get_guild(payload.guild_id)
        if guild is None:
            return
        channel_id = int(edit_ch)
        channel = guild.get_channel(channel_id) or self.bot.get_channel(channel_id)
        if channel is None:
            return

        if payload.cached_message is None:
            src_ch = guild.get_channel(payload.channel_id)
            if src_ch is not None and hasattr(src_ch, "fetch_message"):
                try:
                    fetched = await src_ch.fetch_message(payload.message_id)
                    if fetched.author == getattr(self.bot, "user", None):
                        return
                except Exception:
                    pass
            await channel.send(f"Message {payload.message_id} was be edited in channel <#{payload.channel_id}>")
            return

        src_ch = guild.get_channel(payload.channel_id)
        if src_ch is None or not hasattr(src_ch, "fetch_message"):
            return
        origin_msg = await src_ch.fetch_message(payload.message_id)
        if origin_msg.author == getattr(self.bot, "user", None):
            return
        msg = payload.cached_message
        if msg.content == origin_msg.content:
            return
        await channel.send(
            f"A message `{msg.author}`({msg.author.id}) send "
            + f"was be edited in channel <#{payload.channel_id}>\n"
            + f"***before:***:\n```{msg.content}```"
            + f"***\nafter:***\n```{origin_msg.content}```"
        )

    @tasks.loop(minutes=10)
    async def clean_audit_variable(self):
        for key in list(AuditData.audit_data.keys()):
            if AuditData.audit_data[key]["created_at"] < datetime.now(tz=timezone.utc) - timedelta(minutes=6):
                AuditData.audit_data.pop(key)

    @commands.command()
    @commands.is_owner()
    async def print_audit_data(self, ctx):
        await ctx.send(str(AuditData.audit_data))


def setup(bot):
    bot.add_cog(MsgManage(bot))
