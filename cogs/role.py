import asyncio
import atexit
import datetime
import json
import disnake
from disnake import Event, ui
from disnake.ext import commands
from core.any import CogExtension
from util.i18n import L, resolve_locale, t

role_msg_data = {}

with open("json/role_msg.json", "r", encoding="utf-8") as f:
    role_msg_data = json.load(f)


class Role(CogExtension):
    @staticmethod
    def store_reaction_roles():
        with open("json/role_msg.json", "w", encoding="utf-8") as file:
            json.dump(role_msg_data, file, indent=4, ensure_ascii=False)

    @commands.slash_command(
        name=L("cmd.set_role.name", default="set_role"),
        description=L("cmd.set_role.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(administrator=True)
    async def set_role(self, inter):
        locale = resolve_locale(inter)
        author = inter.author
        channel = inter.channel
        guild = inter.guild

        def check(m):
            return m.channel == channel and m.author == author

        try:
            await inter.response.send_message(t(locale, "reply.set_role.prompt_channel"))
            channel_msg = await self.bot.wait_for(Event.message, check=check, timeout=60)
            await inter.followup.send(t(locale, "reply.set_role.prompt_message"))
            msg_id_msg = await self.bot.wait_for(Event.message, check=check, timeout=60)
            await inter.followup.send(t(locale, "reply.set_role.prompt_emoji"))
            emoji_msg = await self.bot.wait_for(Event.message, check=check, timeout=60)
            await inter.followup.send(t(locale, "reply.set_role.prompt_role"))
            role_id_msg = await self.bot.wait_for(Event.message, check=check, timeout=60)
        except asyncio.TimeoutError:
            await inter.followup.send(t(locale, "reply.set_role.timeout"))
            return

        channel_id = channel_msg.content.strip()
        if not channel_id.isdigit():
            await inter.followup.send(t(locale, "reply.set_role.channel_not_found"))
            return
        msg_channel = guild.get_channel(int(channel_id))
        if msg_channel is None:
            await inter.followup.send(t(locale, "reply.set_role.channel_not_found"))
            return

        msg_id = msg_id_msg.content.strip()
        if not msg_id.isdigit():
            await inter.followup.send(t(locale, "reply.set_role.message_not_found"))
            return
        try:
            await msg_channel.fetch_message(int(msg_id))
        except disnake.NotFound:
            await inter.followup.send(t(locale, "reply.set_role.message_not_found"))
            return
        except disnake.Forbidden:
            await inter.followup.send(t(locale, "reply.set_role.message_forbidden"))
            return
        except disnake.HTTPException:
            await inter.followup.send(t(locale, "reply.set_role.message_http_error"))
            return

        emoji_parts = emoji_msg.content.strip().split(":")
        if len(emoji_parts) < 3 or not emoji_parts[2].endswith(">"):
            await inter.followup.send(t(locale, "reply.set_role.invalid_emoji"))
            return
        emoji_id = emoji_parts[2][:-1]
        emoji_name = emoji_parts[1]
        if not emoji_id.isdigit() or not emoji_name:
            await inter.followup.send(t(locale, "reply.set_role.invalid_emoji"))
            return

        role_id = role_id_msg.content.strip()
        if not role_id.isdigit():
            await inter.followup.send(t(locale, "reply.set_role.role_not_found"))
            return
        role = guild.get_role(int(role_id))
        if role is None:
            await inter.followup.send(t(locale, "reply.set_role.role_not_found"))
            return

        if str(guild.id) not in role_msg_data:
            role_msg_data[str(guild.id)] = []
        role_msg_data[str(guild.id)].append(
            {
                "msg_channel": channel_id,
                "msg_id": msg_id,
                "emoji_name": emoji_name,
                "emoji_id": emoji_id,
                "role_id": role_id,
            }
        )
        self.store_reaction_roles()
        await inter.followup.send(t(locale, "common.add_success"))

    @commands.slash_command(
        name=L("cmd.list_role_msg.name", default="list_role_msg"),
        description=L("cmd.list_role_msg.desc"),
    )
    async def list_role_msg(self, inter):
        locale = resolve_locale(inter)
        guild = inter.guild
        with open("json/role_msg.json", "r", encoding="utf-8") as f:
            data = json.load(f)
        if guild is None or str(guild.id) not in data or len(data[str(guild.id)]) == 0:
            await inter.response.send_message(t(locale, "reply.list_role_msg.empty"))
            return
        entries = data[str(guild.id)]
        max_page = len(entries)
        now_page = 0
        tz = datetime.timezone(datetime.timedelta(hours=8))
        timestamp = datetime.datetime.now(tz)

        def update_embed():
            link = (
                "https://discord.com/channels/"
                + str(guild.id)
                + "/"
                + entries[now_page]["msg_channel"]
                + "/"
                + entries[now_page]["msg_id"]
            )
            emoji = "<:" + entries[now_page]["emoji_name"] + ":" + entries[now_page]["emoji_id"] + ">"
            role = "<@&" + entries[now_page]["role_id"] + ">"
            embed = disnake.Embed(
                title=t(locale, "reply.list_role_msg.title"),
                description="(" + str(now_page + 1) + "/" + str(max_page) + ")",
                color=0x00BFFF,
            )
            avatar_obj = getattr(inter.author, "display_avatar", None) or getattr(inter.author, "avatar", None)
            icon_url = getattr(avatar_obj, "url", None)
            if icon_url:
                embed.set_author(name=str(inter.author), icon_url=icon_url)
            else:
                embed.set_author(name=str(inter.author))
            embed.add_field(name=t(locale, "reply.list_role_msg.field_link"), value=link, inline=True)
            embed.add_field(name=t(locale, "reply.list_role_msg.field_emoji"), value=emoji, inline=False)
            embed.add_field(name=t(locale, "reply.list_role_msg.field_role"), value=role, inline=False)
            embed.set_footer(text="\u200b")
            embed.timestamp = timestamp
            return embed

        previous_btn = ui.Button(label=t(locale, "common.pagination.prev"), disabled=True)
        next_btn = ui.Button(
            label=t(locale, "common.pagination.next"),
            disabled=True if max_page == 1 else False,
        )

        async def previous_page(interaction: disnake.Interaction):
            nonlocal now_page
            now_page -= 1
            next_btn.disabled = False
            if now_page == 0:
                previous_btn.disabled = True
            await interaction.response.edit_message(embed=update_embed(), view=view)

        async def next_page(interaction: disnake.Interaction):
            nonlocal now_page
            now_page += 1
            previous_btn.disabled = False
            if now_page + 1 == max_page:
                next_btn.disabled = True
            await interaction.response.edit_message(embed=update_embed(), view=view)

        previous_btn.callback = previous_page
        next_btn.callback = next_page
        view = ui.View()
        view.add_item(previous_btn)
        view.add_item(next_btn)
        await inter.response.send_message(embed=update_embed(), view=view)

    @commands.Cog.listener("on_raw_reaction_add")
    async def add_role(self, payload: disnake.RawReactionActionEvent):
        guild_id = str(payload.guild_id)
        data = role_msg_data.get(guild_id)
        if data is not None:
            for d in data:
                if d["msg_channel"] == str(payload.channel_id):
                    if d["msg_id"] == str(payload.message_id):
                        if d["emoji_id"] == str(payload.emoji.id):
                            guild = self.bot.get_guild(payload.guild_id)
                            member = guild.get_member(payload.user_id)
                            await member.add_roles(guild.get_role(int(d["role_id"])))

    @commands.Cog.listener("on_raw_reaction_remove")
    async def remove_role(self, payload: disnake.RawReactionActionEvent):
        guild_id = str(payload.guild_id)
        data = role_msg_data.get(guild_id)
        if data is not None:
            for d in data:
                if d["msg_channel"] == str(payload.channel_id):
                    if d["msg_id"] == str(payload.message_id):
                        if d["emoji_id"] == str(payload.emoji.id):
                            guild = self.bot.get_guild(payload.guild_id)
                            member = guild.get_member(payload.user_id)
                            await member.remove_roles(guild.get_role(int(d["role_id"])))


atexit.register(Role.store_reaction_roles)


def setup(bot):
    bot.add_cog(Role(bot))
