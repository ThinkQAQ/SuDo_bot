import asyncio
import logging
from collections import defaultdict
from datetime import datetime, timedelta

import disnake
from disnake.ext import commands, tasks

from core.any import CogExtension
from util.i18n import t
from util.onboarding_store import OnboardingStore

log = logging.getLogger(__name__)
# Ordinary chat, voice, reactions and thread participation only. Unknown bits fail closed.
SAFE = sum(1 << n for n in (0, 6, 8, 9, 10, 11, 12, 14, 15, 16, 18, 20, 21,
                             25, 26, 31, 32, 35, 36, 37, 38, 39, 42, 45, 46, 49))


def eligible(role, guild_id):
    return role.id != guild_id and not role.managed and not role.permissions.value & ~SAFE


class Onboarding(CogExtension):
    def __init__(self, bot):
        super().__init__(bot)
        self.store = OnboardingStore()
        self.locks = defaultdict(asyncio.Lock)

    @commands.Cog.listener()
    async def on_ready(self):
        if self.store.is_configured and not self.publish_pending.is_running():
            self.publish_pending.start()

    def cog_unload(self):
        self.publish_pending.cancel()

    @tasks.loop(seconds=10)
    async def publish_pending(self):
        try:
            for item in await self.store.pending():
                guild = self.bot.get_guild(int(item["guild_id"]))
                if guild:
                    async with self.locks[guild.id]:
                        row = await self.store.claim(item)
                        if row:
                            await self.apply(guild, row, item.get("lease_until"))
        except Exception as exc:
            log.warning("Onboarding poll failed: %s", type(exc).__name__)

    async def checked_role(self, guild, row, role_id=None):
        actor = await guild.fetch_member(int(row["actor_id"]))
        me = await guild.fetch_member(self.bot.user.id)
        roles = {r.id: r for r in await guild.fetch_roles()}

        def memberships(member):
            return [roles[r.id] for r in member.roles if r.id in roles]

        admin = memberships(actor)
        bot_roles = memberships(me)
        owner = guild.owner_id == actor.id
        if not owner and not any(r.permissions.administrator for r in admin):
            raise PermissionError("admin")
        if role_id is None:
            return
        role = roles.get(int(role_id))
        if role is None or not eligible(role, guild.id):
            raise PermissionError("role")
        if not any(r.permissions.manage_roles or r.permissions.administrator for r in bot_roles):
            raise PermissionError("manage")
        if not bot_roles or role >= max(bot_roles) or (not owner and role >= max(admin)):
            raise PermissionError("hierarchy")
        return role

    async def apply(self, guild, row, previous_lease=None):
        cfg = row["config"]
        result = dict(lease_until=None, status="applied", detail=None)
        try:
            if cfg["auto"]:
                await self.checked_role(guild, row, cfg["autoRole"])
            if cfg["panel"]:
                await self.checked_role(guild, row, cfg["verifyRole"] if cfg["verify"] else None)
                channel = guild.get_channel(int(cfg["channel"]))
                if not isinstance(channel, disnake.TextChannel) or channel.guild.id != guild.id:
                    raise PermissionError("channel")
                perms = channel.permissions_for(guild.me)
                if not (perms.view_channel and perms.send_messages and perms.read_message_history):
                    raise PermissionError("channel")
                latest = await self.store.read(guild.id)
                if not latest or latest["revision"] != row["revision"]:
                    return
                message = await self.publish(channel, row, previous_lease)
                result.update(panel_channel=str(channel.id), panel_message=str(message.id))
        except (PermissionError, disnake.HTTPException, ValueError, KeyError) as exc:
            detail = str(exc) if isinstance(exc, PermissionError) else type(exc).__name__
            result.update(status="failed", detail=detail)
        await self.store.update(row, **result)

    async def publish(self, channel, row, previous_lease=None):
        cfg = row["config"]
        locale = channel.guild.preferred_locale
        content = f"**{t(locale, 'rules.title')}**\n{cfg['rules']}"
        if cfg["link"]:
            content += "\n<" + cfg["link"] + ">"
        buttons = []
        if cfg["verify"]:
            buttons.append(disnake.ui.Button(
                label=t(locale, "rules.accept"), style=disnake.ButtonStyle.success,
                custom_id="rules:" + row["revision"],
            ))
        args = dict(content=content, components=buttons, allowed_mentions=disnake.AllowedMentions.none())
        if row["panel_channel"] == str(channel.id) and row["panel_message"]:
            try:
                return await channel.get_partial_message(int(row["panel_message"])).edit(**args)
            except disnake.NotFound as exc:
                if exc.code != 10008:
                    raise
        # A previous process may have sent the panel and died before committing its ID.
        if previous_lease:
            since = datetime.fromisoformat(previous_lease.replace("Z", "+00:00")) - timedelta(minutes=2)
            async for msg in channel.history(limit=100, after=since, oldest_first=True):
                if msg.author.id != self.bot.user.id or msg.content != content:
                    continue
                ids = [getattr(child, "custom_id", None) for group in msg.components for child in group.children]
                if ids == [button.custom_id for button in buttons]:
                    return msg
        return await channel.send(**args)

    @commands.Cog.listener()
    async def on_member_join(self, member):
        if member.bot or not self.store.is_configured:
            return
        for delay in (0, 3, 10, 15):
            if delay:
                await asyncio.sleep(delay)
            if await self.grant(member.guild, member.id) != "transient":
                break

    @commands.Cog.listener()
    async def on_button_click(self, inter):
        custom_id = inter.component.custom_id or ""
        if not custom_id.startswith("rules:") or not inter.guild or inter.author.bot:
            return
        await inter.response.defer(with_message=True, ephemeral=True)
        outcome = await self.grant(inter.guild, inter.author.id, inter)
        if outcome == "transient":
            outcome = "failed"
        await inter.edit_original_response(content=t(inter, "rules." + outcome))

    async def grant(self, guild, member_id, inter=None):
        async with self.locks[guild.id]:
            try:
                row = await self.store.read(guild.id)
                if not row or row["guild_id"] != str(guild.id):
                    return "expired"
                cfg = row["config"]
                if inter:
                    if not (cfg["panel"] and cfg["verify"] and row["status"] == "applied"
                            and inter.component.custom_id == "rules:" + row["revision"]
                            and str(inter.channel.id) == cfg["channel"] == row["panel_channel"]
                            and str(inter.message.id) == row["panel_message"]):
                        return "expired"
                elif not cfg["auto"] or row["status"] == "failed":
                    return "expired"
                elif row["status"] != "applied":
                    return "transient"

                field = "verify_result" if inter else "join_result"
                try:
                    role = await self.checked_role(guild, row, cfg["verifyRole" if inter else "autoRole"])
                    member = await guild.fetch_member(member_id)
                    if member.bot:
                        return "expired"
                    if any(r.id == role.id for r in member.roles):
                        outcome = "already"
                    else:
                        latest = await self.store.read(guild.id)
                        if not latest or latest["revision"] != row["revision"]:
                            return "expired"
                        await member.add_roles(role, reason="SuDo onboarding", atomic=True)
                        outcome = "granted"
                    detail = outcome
                except (PermissionError, disnake.HTTPException) as exc:
                    outcome = "transient" if isinstance(exc, disnake.HTTPException) and exc.status >= 500 else "failed"
                    detail = str(exc) if isinstance(exc, PermissionError) else type(exc).__name__
                try:
                    await self.store.update(row, **{field: detail})
                except Exception as exc:
                    log.warning("Onboarding result write failed: %s", type(exc).__name__)
                return outcome
            except Exception as exc:
                log.warning("Onboarding grant failed: %s", type(exc).__name__)
                return "transient" if isinstance(exc, (OSError, RuntimeError)) else "failed"


def setup(bot):
    bot.add_cog(Onboarding(bot))
