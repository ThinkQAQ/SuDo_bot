from datetime import datetime, timedelta, timezone
import json
import time
import disnake
from disnake.ext import commands, tasks
from core.any import CogExtension
from util.i18n import L, resolve_locale, t

qu = []
with open("json/reminder.json", "r", encoding="utf-8") as f:
    data = json.load(f)
    while len(data) != 0:
        if int(data[0][1]) < int(time.time()):
            data.pop(0)
            continue
        qu.append(data.pop(0))


class Reminder(CogExtension):
    def __init__(self, bot):
        super().__init__(bot)

    def cog_unload(self):
        if self.time_check.is_running():
            self.time_check.cancel()

    @staticmethod
    def store_timer_data():
        with open("json/reminder.json", "w", encoding="utf-8") as file:
            json.dump(qu, file, indent=4, ensure_ascii=False)

    def _resolve_reminder_channel(self, raw_channel_id):
        ch = self.bot.get_channel(raw_channel_id)
        if ch is None and isinstance(raw_channel_id, str) and raw_channel_id.isdigit():
            ch = self.bot.get_channel(int(raw_channel_id))
        return ch

    @tasks.loop(seconds=1)
    async def time_check(self):
        if len(qu) == 0:
            if self.time_check.is_running():
                self.time_check.cancel()
            return
        for e in list(qu):
            if int(e[1]) <= int(time.time()):
                ch = self._resolve_reminder_channel(e[2])
                if ch is None:
                    continue
                tz = timezone(timedelta(hours=8))
                timestamp = datetime.now(tz)

                embed = disnake.Embed(title="SuDo Reminder", color=0x9BFF80)
                embed.add_field(name="時間到啦!", value=e[0], inline=True)
                embed.set_footer(text="\u200b")
                embed.timestamp = timestamp
                try:
                    await ch.send(content="<@" + str(e[3]) + ">", embed=embed)
                except Exception:
                    continue
                if e in qu:
                    qu.remove(e)
                self.store_timer_data()
        if len(qu) == 0 and self.time_check.is_running():
            self.time_check.cancel()

    @commands.slash_command(
        name=L("cmd.set_reminder.name", default="set_reminder"),
        description=L("cmd.set_reminder.desc"),
        dm_permission=False,
    )
    async def set_reminder(
        self,
        inter,
        descrip: str = commands.Param(
            name=L("opt.set_reminder.descrip.name", default="提醒事項"),
            description=L("opt.set_reminder.descrip.desc"),
        ),
        t_time: str = commands.Param(
            name=L("opt.set_reminder.t_time.name", default="提醒時間"),
            description=L("opt.set_reminder.t_time.desc"),
        ),
    ):
        locale = resolve_locale(inter)
        cleaned_time = str(t_time or "").strip()
        try:
            target_ts = int(cleaned_time)
        except ValueError:
            await inter.response.send_message(t(locale, "reply.set_reminder.invalid_timestamp"))
            return

        if target_ts < int(time.time()):
            await inter.response.send_message(t(locale, "reply.set_reminder.past_time"))
            return

        actor = getattr(inter, "user", None) or getattr(inter, "author", None)
        element = [descrip, str(target_ts), inter.channel.id, actor.id]
        qu.append(element)

        await inter.response.send_message(t(locale, "common.setup_success"))
        self.store_timer_data()
        if not self.time_check.is_running():
            self.time_check.start()

    @commands.slash_command(
        name=L("cmd.list_reminder.name", default="list_reminder"),
        description=L("cmd.list_reminder.desc"),
        dm_permission=False,
    )
    async def list_reminder(self, inter):
        locale = resolve_locale(inter)
        if len(qu) == 0:
            await inter.response.send_message(t(locale, "reply.list_reminder.empty"))
            return
        tz = timezone(timedelta(hours=8))
        timestamp = datetime.now(tz)
        embed = disnake.Embed(
            title=t(locale, "reply.list_reminder.title"),
            description=t(locale, "reply.list_reminder.count", count=len(qu)),
            color=0x9BFF80,
        )
        last_uid = None
        for e in qu:
            last_uid = e[3]
            embed.add_field(name=e[0], value="<t:" + str(e[1]) + ":f>(<t:" + str(e[1]) + ":R>)", inline=False)
        embed.set_footer(text="\u200b")
        embed.timestamp = timestamp
        await inter.response.send_message(content="<@" + str(last_uid) + ">", embed=embed)

    @commands.slash_command(
        name=L("cmd.remove_reminder.name", default="remove_reminder"),
        description=L("cmd.remove_reminder.desc"),
        dm_permission=False,
    )
    async def remove_reminder(
        self,
        inter,
        name: str = commands.Param(
            name=L("opt.remove_reminder.name.name", default="name"),
            description=L("opt.remove_reminder.name.desc"),
        ),
    ):
        locale = resolve_locale(inter)
        for e in list(qu):
            if name in e:
                qu.remove(e)
                if len(qu) == 0 and self.time_check.is_running():
                    self.time_check.cancel()
                self.store_timer_data()
                await inter.response.send_message(t(locale, "common.delete_success"))
                return
        await inter.response.send_message(t(locale, "reply.remove_reminder.not_found"))


def setup(bot):
    bot.add_cog(Reminder(bot))
