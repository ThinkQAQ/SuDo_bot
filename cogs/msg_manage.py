import asyncio
from datetime import datetime, timedelta, timezone
import disnake
from disnake import Event, ui
from disnake.ext import commands, tasks
from core.any import CogExtension
from util.audit_var import AuditData
from util.msg_manage_store import MsgManageStore, get_msg_manage_store


class YesNoButton(ui.View):
    def __init__(self):
        super().__init__()
        self.value = None

    @ui.button(label="Yes", style=disnake.ButtonStyle.green, custom_id="y")
    async def yes_callback(self, button: ui.Button, interaction: disnake.Interaction):
        another_button = [x for x in self.children if x.custom_id == "n"][0]
        button.disabled = True
        another_button.disabled = True
        self.value = True
        await interaction.response.send_message("確認更改")

    @ui.button(label="No", style=disnake.ButtonStyle.red, custom_id="n")
    async def no_callback(self, button: ui.Button, interaction: disnake.Interaction):
        another_button = [x for x in self.children if x.custom_id == "y"][0]
        button.disabled = True
        another_button.disabled = True
        self.value = False
        await interaction.response.send_message("確認取消")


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

    @commands.slash_command(description="刪除N則訊息", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def clear(self, inter, num: int = commands.Param(name="n", ge=0)):
        self.bot_delete_edit = True
        try:
            await inter.channel.purge(limit=num + 1, bulk=True)
        finally:
            self.bot_delete_edit = False

    async def _send_reply(self, inter, text: str, deferred: bool = False):
        if deferred or inter.response.is_done():
            await inter.followup.send(text)
        else:
            await inter.response.send_message(text)

    @commands.slash_command(description="設定訊息刪除紀錄頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def set_msg_delete_ch(
        self,
        inter,
        channel_id: int = commands.Param(name="頻道id", description="輸入0以清除頻道設定", large=True),
    ):
        guild = inter.guild
        answer = YesNoButton()

        if channel_id == 0:
            deferred = False
            if not self.store.peek_is_ready() and not inter.response.is_done():
                await inter.response.defer()
                deferred = True
            result = await asyncio.to_thread(self.store.try_set_delete_channel, guild.id, "")
            reply = "已清除設定" if result.applied else (result.reason or "此次設定未套用，已保留原設定。")
            await self._send_reply(inter, reply, deferred=deferred)
            return

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message("找不到頻道")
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
            prompt_text = "此伺服器已經設定過刪除訊息通知頻道\n是否要重新設置(y/n)"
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
        reply = "設置成功" if result.applied else (result.reason or "此次設定未套用，已保留原設定。")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(description="設定訊息編輯紀錄頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def set_msg_edit_ch(
        self,
        inter,
        channel_id: int = commands.Param(name="頻道id", description="輸入0以清除頻道設定", large=True),
    ):
        guild = inter.guild
        answer = YesNoButton()

        if channel_id == 0:
            deferred = False
            if not self.store.peek_is_ready() and not inter.response.is_done():
                await inter.response.defer()
                deferred = True
            result = await asyncio.to_thread(self.store.try_set_edit_channel, guild.id, "")
            reply = "已清除設定" if result.applied else (result.reason or "此次設定未套用，已保留原設定。")
            await self._send_reply(inter, reply, deferred=deferred)
            return

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message("找不到頻道")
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
            prompt_text = "此伺服器已經設定過編輯訊息通知頻道\n是否要重新設置(y/n)"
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
        reply = "設置成功" if result.applied else (result.reason or "此次設定未套用，已保留原設定。")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(description="設定*不監聽訊息編輯/刪除*頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def set_non_listening_msg_ch(self, inter, channel_id: int = commands.Param(name="頻道id", large=True)):
        guild = inter.guild

        if guild.get_channel(channel_id) is None:
            await inter.response.send_message("找不到頻道")
            return

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_add_ignored_channel, guild.id, channel_id)
        reply = "設置成功" if result.applied else (result.reason or "此次設定未套用，已保留原設定。")
        await self._send_reply(inter, reply, deferred=deferred)

    @commands.slash_command(description="移除*不監聽訊息編輯/刪除*頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def remove_non_listening_msg_ch(self, inter, channel_id: int = commands.Param(name="頻道id", large=True)):
        guild = inter.guild

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        result = await asyncio.to_thread(self.store.try_remove_ignored_channel, guild.id, channel_id)
        if not result.applied:
            await self._send_reply(inter, result.reason or "此次設定未套用，已保留原設定。", deferred=deferred)
            return
        if not result.changed:
            await self._send_reply(inter, "頻道未被設定成不監聽", deferred=deferred)
            return
        await self._send_reply(inter, "移除成功", deferred=deferred)

    @commands.slash_command(description="列出訊息管理設定頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def list_msg_manage_setting(self, inter):
        guild = inter.guild

        deferred = False
        if not self.store.peek_is_ready() and not inter.response.is_done():
            await inter.response.defer()
            deferred = True

        cfg = await asyncio.to_thread(self.store.get_guild_config, guild.id)
        if cfg is None or (
            not cfg.edit_channel_id and not cfg.delete_channel_id and len(cfg.ignored_channel_ids) == 0
        ):
            await self._send_reply(inter, "伺服器沒有設定訊息管理", deferred=deferred)
            return

        edit_ch = "None" if not cfg.edit_channel_id else f"<#{cfg.edit_channel_id}>"
        del_ch = "None" if not cfg.delete_channel_id else f"<#{cfg.delete_channel_id}>"
        non_listen = (
            "None"
            if not cfg.ignored_channel_ids
            else "".join(f"<#{ch}>\n" for ch in cfg.ignored_channel_ids)
        )

        t = timezone(timedelta(hours=8))
        timestamp = datetime.now(t)

        embed = disnake.Embed(title="Message manage setting", color=0x00BFFF)
        avatar_obj = getattr(inter.author, "display_avatar", None) or getattr(inter.author, "avatar", None)
        icon_url = getattr(avatar_obj, "url", None)
        if icon_url:
            embed.set_author(name=str(inter.author), icon_url=icon_url)
        else:
            embed.set_author(name=str(inter.author))
        embed.add_field(name="Message edit channel", value=edit_ch, inline=True)
        embed.add_field(name="Message delete channel", value=del_ch, inline=False)
        embed.add_field(name="Non-listening channel", value=non_listen, inline=False)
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
