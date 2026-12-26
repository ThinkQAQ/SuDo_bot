import asyncio
import disnake
from disnake import Event
from disnake.ext import commands
from core.any import CogExtension
from util.i18n import L, LocalizedConfirmView, resolve_locale, t
from util.welcome_store import WelcomeStore, format_welcome_message, get_welcome_store


class YesNoButton(LocalizedConfirmView):
    pass


class Member(CogExtension):
    def __init__(self, bot, store: WelcomeStore | None = None):
        super().__init__(bot)
        self._custom_store = store

    @property
    def store(self) -> WelcomeStore:
        return self._custom_store or get_welcome_store()

    @commands.slash_command(
        name=L("cmd.avatar.name", default="avatar"),
        description=L("cmd.avatar.desc"),
    )
    async def avatar(
        self,
        inter,
        user: disnake.Member = commands.Param(
            name=L("opt.common.member.name", default="成員"),
            description=L("opt.avatar.user.desc"),
            default=None,
        ),
    ):
        locale = resolve_locale(inter)
        target = user or inter.author
        avatar_imgs = []
        base_avatar = getattr(target, "avatar", None)
        disp_avatar = getattr(target, "display_avatar", None) or base_avatar
        if base_avatar is not None:
            avatar_imgs.append(await base_avatar.to_file())
            if disp_avatar is not None and getattr(base_avatar, "url", None) != getattr(disp_avatar, "url", None):
                avatar_imgs.append(await disp_avatar.to_file())
        elif disp_avatar is not None:
            avatar_imgs.append(await disp_avatar.to_file())
        await inter.response.send_message(
            t(locale, "reply.avatar.header", name=target.name),
            files=avatar_imgs,
        )

    @commands.slash_command(
        name=L("cmd.set_join_ch.name", default="set_join_ch"),
        description=L("cmd.set_join_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_join_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_join_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild
        answer = YesNoButton(locale, author_id=getattr(inter.author, "id", None))

        cached_has = self.store.peek_has_join_channel(guild.id)
        deferred = False
        if cached_has is None:
            await inter.response.defer()
            deferred = True
            has_existing = await asyncio.to_thread(self.store.has_join_channel, guild.id)
        else:
            has_existing = cached_has

        if has_existing:
            prompt_text = t(locale, "reply.set_join_ch.confirm_overwrite")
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

        result = await asyncio.to_thread(self.store.try_set_join_channel, guild.id, channel_id)
        if result.applied:
            reply_text = t(locale, "common.setup_success")
        elif result.reason_key:
            reply_text = t(locale, result.reason_key)
        else:
            reply_text = result.reason or t(locale, "reply.set_join_ch.not_applied_fallback")

        if deferred or inter.response.is_done():
            await inter.followup.send(reply_text)
        else:
            await inter.response.send_message(reply_text)

    @commands.slash_command(
        name=L("cmd.set_remove_ch.name", default="set_remove_ch"),
        description=L("cmd.set_remove_ch.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_remove_ch(
        self,
        inter,
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_remove_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = inter.guild
        answer = YesNoButton(locale, author_id=getattr(inter.author, "id", None))

        if channel_id == 0:
            if not inter.response.is_done():
                await inter.response.defer()
            result = await asyncio.to_thread(self.store.try_set_remove_channel, guild.id, "")
            if result.applied:
                reply_text = t(locale, "common.clear_success")
            elif result.reason_key:
                reply_text = t(locale, result.reason_key)
            else:
                reply_text = result.reason or t(locale, "reply.set_remove_ch.not_applied_fallback")
            if inter.response.is_done():
                await inter.followup.send(reply_text)
            else:
                await inter.response.send_message(reply_text)
            return

        cached_has = self.store.peek_has_remove_channel(guild.id)
        deferred = False
        if cached_has is None:
            await inter.response.defer()
            deferred = True
            has_existing = await asyncio.to_thread(self.store.has_remove_channel, guild.id)
        else:
            has_existing = cached_has

        if has_existing:
            prompt_text = t(locale, "reply.set_remove_ch.confirm_overwrite")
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

        result = await asyncio.to_thread(self.store.try_set_remove_channel, guild.id, channel_id)
        if result.applied:
            reply_text = t(locale, "common.setup_success")
        elif result.reason_key:
            reply_text = t(locale, result.reason_key)
        else:
            reply_text = result.reason or t(locale, "reply.set_remove_ch.not_applied_fallback")

        if deferred or inter.response.is_done():
            await inter.followup.send(reply_text)
        else:
            await inter.response.send_message(reply_text)

    @commands.Cog.listener()
    async def on_member_join(self, member):
        guild = member.guild
        cfg = self.store.get_guild_config(guild.id)
        if cfg is None or not cfg.enabled or not cfg.channel_id:
            return

        channel_id = int(cfg.channel_id)
        channel = guild.get_channel(channel_id) or self.bot.get_channel(channel_id)
        if channel is None:
            return

        content = format_welcome_message(cfg.welcome_message, member.id, guild.name)
        await channel.send(content)

    @commands.Cog.listener()
    async def on_member_remove(self, member):
        guild = member.guild
        cfg = self.store.get_guild_config(guild.id)
        if cfg is None or not cfg.remove_channel_id:
            return

        channel_id = int(cfg.remove_channel_id)
        channel = guild.get_channel(channel_id) or self.bot.get_channel(channel_id)
        if channel is None:
            return

        await channel.send(f"Bye <@{member.id}>!")


def setup(bot):
    bot.add_cog(Member(bot))
