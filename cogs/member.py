import asyncio
import disnake
from disnake import ui, Event
from disnake.ext import commands
from core.any import CogExtension
from util.welcome_store import WelcomeStore, format_welcome_message, get_welcome_store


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


class Member(CogExtension):
    def __init__(self, bot, store: WelcomeStore | None = None):
        super().__init__(bot)
        self._custom_store = store

    @property
    def store(self) -> WelcomeStore:
        return self._custom_store or get_welcome_store()

    @commands.slash_command(description="取得成員頭像")
    async def avatar(self, inter, user: disnake.Member = commands.Param(name="成員", default=None)):
        avatar_imgs = []
        if user is None:
            avatar_imgs.append(await inter.author.avatar.to_file())
            if inter.author.avatar.url != inter.author.display_avatar.url:
                avatar_imgs.append(await inter.author.display_avatar.to_file())
            await inter.response.send_message(f"{inter.author.name}的頭貼:", files=avatar_imgs)
        else:
            avatar_imgs.append(await user.avatar.to_file())
            if user.avatar.url != user.display_avatar.url:
                avatar_imgs.append(await user.display_avatar.to_file())
            await inter.response.send_message(f"{user.name}的頭貼:", files=avatar_imgs)

    @commands.slash_command(description="設定成員加入訊息頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def set_join_ch(self, inter, channel_id: int = commands.Param(name="頻道id", large=True)):
        guild = inter.guild
        answer = YesNoButton()

        cached_has = self.store.peek_has_join_channel(guild.id)
        deferred = False
        if cached_has is None:
            await inter.response.defer()
            deferred = True
            has_existing = await asyncio.to_thread(self.store.has_join_channel, guild.id)
        else:
            has_existing = cached_has

        if has_existing:
            prompt_text = "此伺服器已經設定過成員加入通知頻道\n是否要重新設置(y/n)"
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
        reply_text = "設置成功" if result.applied else (result.reason or "此次設定未套用，已保留原生效頻道。")
        if deferred or inter.response.is_done():
            await inter.followup.send(reply_text)
        else:
            await inter.response.send_message(reply_text)

    @commands.slash_command(description="設定成員離開訊息頻道", dm_permission=False)
    @commands.default_member_permissions(administrator=True)
    async def set_remove_ch(
        self,
        inter,
        channel_id: int = commands.Param(name="頻道id", description="輸入0以清除離開通知頻道", large=True),
    ):
        guild = inter.guild
        answer = YesNoButton()

        if channel_id == 0:
            if self.store.peek_has_remove_channel(guild.id) is None and not inter.response.is_done():
                await inter.response.defer()
            elif not inter.response.is_done():
                await inter.response.defer()
            result = await asyncio.to_thread(self.store.try_set_remove_channel, guild.id, "")
            reply_text = "已清除設定" if result.applied else (result.reason or "此次設定未套用，已保留原離開通知頻道。")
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
            prompt_text = "此伺服器已經設定過成員離開通知頻道\n是否要重新設置(y/n)"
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
        reply_text = "設置成功" if result.applied else (result.reason or "此次設定未套用，已保留原離開通知頻道。")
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
