import asyncio
import random
from disnake.ext import commands
from core.any import CogExtension
from util.bank_sys import BankSys
from util.i18n import L, resolve_locale, t


class Game(CogExtension):
    @commands.slash_command(
        name=L("cmd.slots.name", default="slots"),
        description=L("cmd.slots.desc"),
        dm_permission=False,
    )
    async def slots(
        self,
        inter,
        amount: int = commands.Param(
            name=L("opt.common.amount.name", default="金額"),
            description=L("opt.slots.amount.desc"),
            gt=0,
        ),
        mul: int = commands.Param(
            name=L("opt.slots.mul.name", default="倍率"),
            description=L("opt.slots.mul.desc"),
            gt=0,
        ),
    ):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        balance = BankSys.get_user_bank_data(inter.author)
        if balance["wallet"] <= 0:
            await inter.response.send_message(t(locale, "reply.slots.no_money"))
            return
        if balance["wallet"] < amount:
            await inter.response.send_message(t(locale, "reply.slots.not_enough"))
            return
        if amount * mul > 2000:
            await inter.response.send_message(t(locale, "reply.slots.bet_too_high"))
            return

        final = [random.choice(["X", "Q", "O"]) for _ in range(3)]
        win = amount * mul
        loss = amount * mul * -1
        await inter.response.send_message(t(locale, "reply.slots.spinning"))
        await asyncio.sleep(3)
        await inter.edit_original_response(str(final))
        if final[0] == final[1] == final[2]:
            BankSys.update_bank(inter.author, win, "wallet")
            await inter.followup.send(t(locale, "reply.slots.win", amount=win))
        else:
            BankSys.update_bank(inter.author, loss, "wallet")
            await inter.followup.send(t(locale, "reply.slots.lose", amount=win))


def setup(bot):
    bot.add_cog(Game(bot))
