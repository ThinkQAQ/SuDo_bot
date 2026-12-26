import json
import random
import disnake
from disnake import OptionChoice
from disnake.ext import commands
from core.any import CogExtension
from util.bank_sys import BankSys
from util.i18n import L, resolve_locale, t


shop = [
    {"name": "Watch", "price": 8},
    {"name": "Laptop", "price": 87},
    {"name": "PC", "price": 870},
    {"name": "PS5", "price": 690},
    {"name": "Cat", "price": 1000},
]

SHOP_ITEM_NAME_KEYS = {
    "Watch": "choice.buy.item.watch",
    "Laptop": "choice.buy.item.laptop",
    "PC": "choice.buy.item.pc",
    "PS5": "choice.buy.item.ps5",
    "Cat": "choice.buy.item.cat",
}

shop_item = [
    OptionChoice(name=L(SHOP_ITEM_NAME_KEYS[x["name"]], default=x["name"]), value=x["name"])
    for x in shop
]


def _localized_item_name(locale: str, item_value: str) -> str:
    key = SHOP_ITEM_NAME_KEYS.get(item_value)
    return t(locale, key) if key else item_value


class Money(CogExtension):
    @commands.slash_command(
        name=L("cmd.money.name", default="money"),
        description=L("cmd.money.desc"),
        dm_permission=False,
    )
    async def money(self, inter):
        locale = resolve_locale(inter)
        user = inter.author
        BankSys.open_account(user)
        users = BankSys.get_bank_data()
        wallet = users[str(user.id)]["wallet"]
        bank = users[str(user.id)]["bank"]
        embed = disnake.Embed(
            title=t(locale, "reply.money.title", name=user.name),
            color=disnake.Color.red(),
        )
        avatar_obj = getattr(user, "display_avatar", None) or getattr(user, "avatar", None)
        avatar_url = getattr(avatar_obj, "url", avatar_obj)
        if avatar_url:
            embed.set_thumbnail(url=avatar_url)
        embed.add_field(name=t(locale, "reply.money.wallet"), value=wallet, inline=True)
        embed.add_field(name=t(locale, "reply.money.bank"), value=bank, inline=True)
        await inter.response.send_message(embed=embed)

    @commands.slash_command(
        name=L("cmd.market.name", default="market"),
        description=L("cmd.market.desc"),
        dm_permission=False,
    )
    async def market(self, inter):
        locale = resolve_locale(inter)
        embed = disnake.Embed(title=t(locale, "reply.market.title"), colour=disnake.Color.blurple())

        for item in shop:
            raw_name = item["name"]
            display_name = _localized_item_name(locale, raw_name)
            label = f"{display_name} ({raw_name})" if display_name != raw_name else display_name
            price = item["price"]
            embed.add_field(name=label, value=f"${price}", inline=False)
        await inter.response.send_message(embed=embed)

    @commands.slash_command(
        name=L("cmd.beg.name", default="beg"),
        description=L("cmd.beg.desc"),
        dm_permission=False,
    )
    async def beg(self, inter):
        locale = resolve_locale(inter)
        user = inter.author
        BankSys.open_account(user)
        users = BankSys.get_bank_data()

        earning = random.randint(1, 100)
        await inter.response.send_message(t(locale, "reply.beg.success", amount=earning))
        users[str(user.id)]["wallet"] += earning

        with open("json/bank.json", "w", encoding="utf-8") as f:
            json.dump(users, f, indent=4, ensure_ascii=False)

    @commands.slash_command(
        name=L("cmd.withdraw.name", default="withdraw"),
        description=L("cmd.withdraw.desc"),
        dm_permission=False,
    )
    async def withdraw(
        self,
        inter,
        amount: int = commands.Param(
            name=L("opt.common.amount.name", default="金額"),
            description=L("opt.withdraw.amount.desc"),
            gt=0,
        ),
    ):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        balance = BankSys.get_user_bank_data(inter.author)
        if balance["bank"] < amount:
            await inter.response.send_message(t(locale, "reply.withdraw.insufficient_bank"))
            return
        BankSys.update_bank(inter.author, amount, "wallet")
        BankSys.update_bank(inter.author, amount * -1, "bank")
        await inter.response.send_message(t(locale, "reply.withdraw.success", amount=amount))

    @commands.slash_command(
        name=L("cmd.deposit.name", default="deposit"),
        description=L("cmd.deposit.desc"),
        dm_permission=False,
    )
    async def deposit(
        self,
        inter,
        amount: int = commands.Param(
            name=L("opt.common.amount.name", default="金額"),
            description=L("opt.deposit.amount.desc"),
            gt=0,
        ),
    ):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        balance = BankSys.get_user_bank_data(inter.author)
        if balance["wallet"] < amount:
            await inter.response.send_message(t(locale, "reply.deposit.insufficient_wallet"))
            return
        BankSys.update_bank(inter.author, amount * -1, "wallet")
        BankSys.update_bank(inter.author, amount, "bank")
        await inter.response.send_message(t(locale, "reply.deposit.success", amount=amount))

    @commands.slash_command(
        name=L("cmd.remit.name", default="remit"),
        description=L("cmd.remit.desc"),
        dm_permission=False,
    )
    async def remit(
        self,
        inter,
        member: disnake.Member = commands.Param(
            name=L("opt.common.user.name", default="用戶"),
            description=L("opt.remit.member.desc"),
        ),
        amount: int = commands.Param(
            name=L("opt.common.amount.name", default="金額"),
            description=L("opt.remit.amount.desc"),
            gt=0,
        ),
    ):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        BankSys.open_account(member)

        balance = BankSys.get_user_bank_data(inter.author)
        if balance["bank"] < amount:
            await inter.response.send_message(t(locale, "reply.remit.insufficient_bank"))
            return
        BankSys.update_bank(inter.author, amount * -1, "bank")
        BankSys.update_bank(member, amount, "bank")
        await inter.response.send_message(
            t(locale, "reply.remit.success", sender_id=inter.author.id, receiver_id=member.id, amount=amount)
        )

    @commands.slash_command(
        name=L("cmd.bag.name", default="bag"),
        description=L("cmd.bag.desc"),
        dm_permission=False,
    )
    async def bag(self, inter):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        users = BankSys.get_bank_data()
        bag_items = users[str(inter.author.id)]["bag"]
        embed = disnake.Embed(
            title=t(locale, "reply.bag.title", name=inter.author.name),
            color=0xFF5733,
        )
        avatar_obj = getattr(inter.author, "display_avatar", None) or getattr(inter.author, "avatar", None)
        avatar_url = getattr(avatar_obj, "url", avatar_obj)
        if avatar_url:
            embed.set_thumbnail(url=avatar_url)
        if not bag_items:
            embed.description = t(locale, "reply.bag.empty")
        else:
            for item in bag_items:
                name = _localized_item_name(locale, item["item"])
                amount = item["amount"]
                embed.add_field(name=name, value=amount)

        await inter.response.send_message(embed=embed)

    @commands.slash_command(
        name=L("cmd.buy.name", default="buy"),
        description=L("cmd.buy.desc"),
        dm_permission=False,
    )
    async def buy(
        self,
        inter,
        item: str = commands.Param(
            name=L("opt.buy.item.name", default="商品"),
            description=L("opt.buy.item.desc"),
            choices=shop_item,
        ),
        amount: int = commands.Param(
            name=L("opt.buy.amount.name", default="數量"),
            description=L("opt.buy.amount.desc"),
            gt=0,
        ),
    ):
        locale = resolve_locale(inter)
        BankSys.open_account(inter.author)
        result = buy_something(inter.author, item, amount)
        display_item = _localized_item_name(locale, item)
        if not result[0]:
            await inter.response.send_message(
                t(locale, "reply.buy.insufficient_wallet", amount=amount, item=display_item)
            )
            return
        await inter.response.send_message(
            t(locale, "reply.buy.success", amount=amount, item=display_item)
        )


def buy_something(user, item_name, amount):
    price = 0
    for item in shop:
        shop_item_name = item["name"]
        if item_name == shop_item_name:
            price = item["price"]
            break
    cost = price * amount
    users = BankSys.get_bank_data()
    balance = BankSys.get_user_bank_data(user)
    if balance["wallet"] < cost:
        return [False, 1]

    count = 0
    exist = 0
    for belongings in users[str(user.id)]["bag"]:
        if item_name == belongings["item"]:
            users[str(user.id)]["bag"][count]["amount"] = users[str(user.id)]["bag"][count]["amount"] + amount
            exist = 1
            break
        count += 1
    if exist == 0:
        new = {"item": item_name, "amount": amount}
        users[str(user.id)]["bag"].append(new)
    with open("json/bank.json", "w", encoding="utf-8") as f:
        json.dump(users, f, indent=4, ensure_ascii=False)
    BankSys.update_bank(user, cost * -1, "wallet")
    return [True, "worked"]


def setup(bot):
    bot.add_cog(Money(bot))
