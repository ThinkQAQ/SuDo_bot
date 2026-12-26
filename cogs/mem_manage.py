from datetime import timedelta
import disnake
from disnake.ext import commands
from core.any import CogExtension
from util.i18n import L, resolve_locale, t


class MemManage(CogExtension):
    @staticmethod
    def _resolve_reason(locale: str, reason: str | None) -> str:
        if isinstance(reason, str) and reason.strip():
            return reason.strip()
        return t(locale, "common.no_reason_provided")

    @commands.slash_command(
        name=L("cmd.mute.name", default="mute"),
        description=L("cmd.mute.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(moderate_members=True)
    async def mute(
        self,
        inter,
        member: disnake.Member = commands.Param(
            name=L("opt.common.member.name", default="成員"),
            description=L("opt.mute.member.desc"),
        ),
        days: commands.Range[0, 27] = commands.Param(
            name=L("opt.mute.days.name", default="天"),
            description=L("opt.mute.days.desc"),
            default=0,
        ),
        hours: commands.Range[0, 23] = commands.Param(
            name=L("opt.mute.hours.name", default="時"),
            description=L("opt.mute.hours.desc"),
            default=0,
        ),
        minutes: commands.Range[0, 59] = commands.Param(
            name=L("opt.mute.minutes.name", default="分"),
            description=L("opt.mute.minutes.desc"),
            default=0,
        ),
        seconds: commands.Range[0, 59] = commands.Param(
            name=L("opt.mute.seconds.name", default="秒"),
            description=L("opt.mute.seconds.desc"),
            default=0,
        ),
        reason: str = commands.Param(
            name=L("opt.common.reason.name", default="原因"),
            description=L("opt.mute.reason.desc"),
            default=None,
        ),
    ):
        locale = resolve_locale(inter)
        if member.guild_permissions.administrator or member.guild_permissions.moderate_members:
            await inter.response.send_message(t(locale, "reply.mute.no_permission"))
            return
        guild = inter.guild
        effective_reason = self._resolve_reason(locale, reason)
        duration = timedelta(days=days, hours=hours, minutes=minutes, seconds=seconds)
        try:
            await member.send(f"你在 {guild.name} 已被禁言{days}天{hours}時{minutes}分{seconds}秒, 原因:{effective_reason}")
        except Exception:
            pass
        await inter.response.send_message(
            t(
                locale,
                "reply.mute.success",
                member_id=member.id,
                days=days,
                hours=hours,
                minutes=minutes,
                seconds=seconds,
                reason=effective_reason,
            )
        )
        await guild.timeout(user=member, duration=duration, reason=effective_reason)

    @commands.slash_command(
        name=L("cmd.kick.name", default="kick"),
        description=L("cmd.kick.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(kick_members=True)
    async def kick(
        self,
        inter,
        member: disnake.Member = commands.Param(
            name=L("opt.common.member.name", default="成員"),
            description=L("opt.kick.member.desc"),
        ),
        reason: str = commands.Param(
            name=L("opt.common.reason.name", default="原因"),
            description=L("opt.kick.reason.desc"),
            default=None,
        ),
    ):
        locale = resolve_locale(inter)
        if member.guild_permissions.administrator or member.guild_permissions.kick_members:
            await inter.response.send_message(t(locale, "reply.kick.no_permission"))
            return
        guild = inter.guild
        effective_reason = self._resolve_reason(locale, reason)
        try:
            await member.send(f"你已被踢出 {guild.name} , 原因:{effective_reason}")
        except Exception:
            pass
        await inter.response.send_message(
            t(locale, "reply.kick.success", member_id=member.id, reason=effective_reason)
        )
        await guild.kick(user=member, reason=effective_reason)

    @commands.slash_command(
        name=L("cmd.ban.name", default="ban"),
        description=L("cmd.ban.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(ban_members=True)
    async def ban(
        self,
        inter,
        member: disnake.Member = commands.Param(
            name=L("opt.common.member.name", default="成員"),
            description=L("opt.ban.member.desc"),
        ),
        duration: commands.Range[0, 7] = commands.Param(
            name=L("opt.ban.duration.name", default="刪除訊息"),
            description=L("opt.ban.duration.desc"),
            default=0,
        ),
        reason: str = commands.Param(
            name=L("opt.common.reason.name", default="原因"),
            description=L("opt.ban.reason.desc"),
            default=None,
        ),
    ):
        locale = resolve_locale(inter)
        if member.guild_permissions.administrator or member.guild_permissions.ban_members:
            await inter.response.send_message(t(locale, "reply.ban.no_permission"))
            return
        guild = inter.guild
        effective_reason = self._resolve_reason(locale, reason)
        try:
            await member.send(f"你在 {guild.name} 已被停權, 原因:{effective_reason}")
        except Exception:
            pass
        await inter.response.send_message(
            t(locale, "reply.ban.success", member_id=member.id, reason=effective_reason)
        )
        await guild.ban(user=member, clean_history_duration=int(duration * 86400), reason=effective_reason)

    @commands.slash_command(
        name=L("cmd.unban.name", default="unban"),
        description=L("cmd.unban.desc"),
        dm_permission=False,
    )
    @commands.default_member_permissions(ban_members=True)
    async def unban(
        self,
        inter,
        user_id: int = commands.Param(
            name=L("opt.common.user_id.name", default="使用者id"),
            description=L("opt.unban.user_id.desc"),
            large=True,
        ),
        reason: str = commands.Param(
            name=L("opt.common.reason.name", default="原因"),
            description=L("opt.unban.reason.desc"),
            default=None,
        ),
    ):
        locale = resolve_locale(inter)
        effective_reason = self._resolve_reason(locale, reason)
        guild = inter.guild
        async for banned in guild.bans():
            if banned.user.id == user_id:
                await guild.unban(user=banned.user, reason=effective_reason)
                await inter.response.send_message(
                    t(locale, "reply.unban.success", user_id=banned.user.id, reason=effective_reason)
                )
                return
        await inter.response.send_message(t(locale, "common.member_not_found"))


def setup(bot):
    bot.add_cog(MemManage(bot))
