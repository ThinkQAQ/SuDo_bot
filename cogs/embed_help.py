import disnake
from disnake.ext import commands
from core.any import CogExtension
from util.i18n import L, resolve_locale, t


class EmbedHelp(CogExtension):
    @commands.slash_command(
        name=L("cmd.helping.name", default="helping"),
        description=L("cmd.helping.desc"),
    )
    async def helping(self, inter):
        locale = resolve_locale(inter)
        embed = disnake.Embed(
            title=t(locale, "reply.helping.title"),
            description=t(locale, "reply.helping.desc"),
            color=0x7E00C2,
        )
        for cat in ("community", "msg_logs", "moderation", "utility"):
            embed.add_field(
                name=t(locale, f"reply.helping.cat.{cat}.name"),
                value=t(locale, f"reply.helping.cat.{cat}.value"),
                inline=False,
            )
        await inter.response.send_message(embed=embed)


def setup(bot):
    bot.add_cog(EmbedHelp(bot))
