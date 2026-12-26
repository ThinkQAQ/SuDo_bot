import json
import disnake
from disnake.ext import commands
from core.any import CogExtension
from util.i18n import L

with open("json/item.json", "r", encoding="utf-8") as file:
    data = json.load(file)


class Image(CogExtension):
    @commands.slash_command(
        name=L("cmd.a.name", default="a"),
        description=L("cmd.a.desc"),
        dm_permission=False,
    )
    async def a(self, inter):
        await inter.response.send_message(file=disnake.File(data["A"]))


def setup(bot):
    bot.add_cog(Image(bot))
