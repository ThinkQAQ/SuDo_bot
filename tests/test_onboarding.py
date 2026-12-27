import asyncio
import unittest
from datetime import datetime, timedelta, timezone
from types import SimpleNamespace as NS
from unittest.mock import AsyncMock, Mock, patch

from cogs.member import Member

import disnake

from cogs.onboarding import Onboarding, eligible
from util.i18n import t
from util.onboarding_store import OnboardingStore


class OnboardingTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.guild = NS(id=10, owner_id=11, preferred_locale="ja", unavailable=False)
        self.target = NS(id=12, bot=False, roles=[], add_roles=AsyncMock(), guild=self.guild)
        self.target.joined_at = datetime.now(timezone.utc)
        self.row = dict(guild_id="10", actor_id="11", revision="abc", status="applied",
                        panel_channel="13", panel_message="14",
                        config=dict(panel=True, verify=True, verifyRole="15", channel="13",
                                    auto=True, autoRole="16", rules="Be kind", link=""))
        self.guild.fetch_member = AsyncMock(return_value=self.target)
        self.bot = NS(get_guild=lambda _: self.guild, user=NS(id=99))
        self.cog = Onboarding(self.bot)
        self.cog.store = NS(is_configured=True, read=AsyncMock(return_value=self.row), update=AsyncMock())
        self.cog.checked_role = AsyncMock(side_effect=lambda g, r, rid: NS(id=int(rid)))
        self.click = NS(guild=self.guild, author=self.target, channel=NS(id=13),
                        message=NS(id=14), component=NS(custom_id="rules:abc"),
                        response=NS(defer=AsyncMock()), edit_original_response=AsyncMock(), locale="en-US")

    async def test_restart_concurrent_click_and_join(self):
        async def grant(role, **kwargs):
            self.target.roles.append(role)
        self.target.add_roles.side_effect = grant
        await asyncio.gather(*(self.cog.on_button_click(self.click) for _ in range(2)))
        self.target.add_roles.assert_awaited_once()
        self.assertEqual(self.target.roles[0].id, 15)
        await self.cog.on_member_join(self.target)
        self.assertEqual(self.target.roles[1].id, 16)

    async def test_stale_disabled_wrong_message_or_guild(self):
        for key, value in (("revision", "new"), ("panel_message", "7"), ("guild_id", "9"),
                           ("panel_channel", "8"), ("status", "pending")):
            old = self.row[key]
            self.row[key] = value
            await self.cog.on_button_click(self.click)
            self.row[key] = old
        self.row["config"]["panel"] = False
        await self.cog.on_button_click(self.click)
        self.target.add_roles.assert_not_awaited()

    async def test_failed_configuration_blocks_auto(self):
        self.row["status"] = "failed"
        await self.cog.on_member_join(self.target)
        self.target.add_roles.assert_not_awaited()

    async def test_no_permission(self):
        self.cog.checked_role.side_effect = PermissionError()
        await self.cog.on_button_click(self.click)
        self.target.add_roles.assert_not_awaited()
        self.cog.store.update.assert_awaited_once()

    async def test_welcome_leave_and_auto_are_independent(self):
        channel = NS(send=AsyncMock())
        self.guild.name = "Test"
        self.guild.get_channel = lambda _: channel
        cfg = NS(enabled=True, channel_id="13", remove_channel_id="17", welcome_message="Hello {user}")
        welcome = Member(self.bot, NS(get_guild_config=lambda _: cfg))
        self.cog.checked_role.side_effect = PermissionError("manage")
        await asyncio.gather(welcome.on_member_join(self.target), self.cog.on_member_join(self.target))
        channel.send.assert_awaited_once_with("Hello <@12>")
        self.target.add_roles.assert_not_awaited()
        await welcome.on_member_remove(self.target)
        channel.send.assert_awaited_with("Bye <@12>!")
        self.row["config"]["auto"] = False
        await self.cog.on_member_join(self.target)
        self.cog.checked_role.assert_awaited_once()

    async def test_deleted_role_and_bot_loses_permission(self):
        cog = Onboarding(self.bot)
        actor = NS(id=11, roles=[])
        bot_role = NS(id=99, permissions=disnake.Permissions.none())
        bot = NS(id=99, roles=[bot_role])
        self.guild.fetch_member.side_effect = lambda mid: actor if mid == 11 else bot
        self.guild.fetch_roles = AsyncMock(return_value=[bot_role])
        with self.assertRaisesRegex(PermissionError, "role"):
            await cog.checked_role(self.guild, self.row, "15")
        self.guild.fetch_roles.return_value.append(NS(id=15, managed=False, permissions=disnake.Permissions.none()))
        with self.assertRaisesRegex(PermissionError, "manage"):
            await cog.checked_role(self.guild, self.row, "15")

    async def test_same_channel_edit_and_new_channel_send(self):
        message = NS(edit=AsyncMock(return_value=NS(id=14)))
        channel = NS(id=13, guild=self.guild, get_partial_message=Mock(return_value=message),
                     send=AsyncMock(return_value=NS(id=18)))
        await self.cog.publish(channel, self.row)
        channel.get_partial_message.assert_called_once_with(14)
        button = message.edit.await_args.kwargs["components"][0]
        self.assertEqual(button.custom_id, "rules:abc")
        self.assertEqual(button.label, "ルールに同意する")
        channel.send.assert_not_awaited()
        channel.id = 17
        self.row["config"]["verify"] = False
        await self.cog.publish(channel, self.row)
        self.assertEqual(channel.send.await_args.kwargs["components"], [])

    async def test_recover_after_send_before_result_commit(self):
        async def history(**kwargs):
            yield NS(id=14, author=self.bot.user, content="**サーバールール**\nBe kind",
                     components=[NS(children=[NS(custom_id="rules:abc")])])
        self.row["panel_message"] = None
        channel = NS(id=13, guild=self.guild, history=history, send=AsyncMock())
        recovered = await self.cog.publish(channel, self.row, "2026-12-01T00:02:00+00:00")
        self.assertEqual(recovered.id, 14)
        channel.send.assert_not_awaited()

    async def test_join_waits_for_application_across_restart(self):
        self.row["status"] = "pending"
        jobs = {}
        store = self.cog.store

        async def defer(row, member_id, joined_at):
            jobs[member_id] = dict(guild_id=row["guild_id"], revision=row["revision"],
                                   member_id=str(member_id), joined_at=joined_at.isoformat())

        store.defer_join = AsyncMock(side_effect=defer)
        store.waiting_joins = AsyncMock(side_effect=lambda: list(jobs.values()))
        store.finish_join = AsyncMock(side_effect=lambda job: jobs.pop(int(job["member_id"])))
        store.pending = AsyncMock(return_value=[])
        with patch("cogs.onboarding.asyncio.sleep", new_callable=AsyncMock):
            await self.cog.on_member_join(self.target)
            await self.cog.on_member_join(self.target)
        self.target.add_roles.assert_not_awaited()
        self.assertEqual(len(jobs), 1)

        restarted = Onboarding(self.bot)
        restarted.store = store
        restarted.checked_role = self.cog.checked_role
        await restarted.publish_pending()
        self.target.add_roles.assert_not_awaited()
        self.row["status"] = "applied"
        await restarted.publish_pending()
        await restarted.publish_pending()
        self.target.add_roles.assert_awaited_once()
        self.assertEqual(self.target.add_roles.await_args.args[0].id, 16)
        self.assertFalse(jobs)

    def queue_one_join(self):
        job = dict(guild_id="10", revision="abc", member_id="12", joined_at=self.target.joined_at.isoformat())
        store = self.cog.store
        store.pending = AsyncMock(return_value=[])
        store.waiting_joins = AsyncMock(return_value=[job])
        store.finish_join = AsyncMock()
        return job

    async def test_stale_join_cannot_follow_new_settings_or_rejoin(self):
        job = self.queue_one_join()
        original = self.row
        for row in (dict(original, revision="new"), dict(original, status="failed"),
                    dict(original, config=dict(original["config"], auto=False))):
            self.cog.store.read.return_value = row
            await self.cog.publish_pending()
            self.cog.store.finish_join.assert_awaited_with(job)
        self.cog.store.read.return_value = original
        self.target.joined_at += timedelta(seconds=1)
        await self.cog.publish_pending()
        self.assertEqual(self.cog.store.finish_join.await_count, 4)
        self.target.add_roles.assert_not_awaited()

    async def test_transient_join_and_failed_cleanup_do_not_grant_twice(self):
        self.queue_one_join()
        self.cog.store.read.side_effect = [RuntimeError("offline"), self.row, self.row, self.row]
        self.cog.store.finish_join.side_effect = [RuntimeError("lost response"), None]
        self.target.add_roles.side_effect = lambda role, **kw: self.target.roles.append(role)
        with self.assertLogs("cogs.onboarding", level="WARNING"):
            await self.cog.publish_pending()
            self.cog.store.finish_join.assert_not_awaited()
            await self.cog.publish_pending()
            await self.cog.publish_pending()
        self.target.add_roles.assert_awaited_once()
        self.assertEqual(self.cog.store.finish_join.await_count, 2)

    async def test_history_outage_keeps_lease_for_recovery(self):
        self.row.update(status="pending", panel_message=None)
        channel = Mock(spec=disnake.TextChannel, id=13, guild=self.guild)
        self.guild.me = self.bot.user
        self.guild.get_channel = lambda _: channel
        channel.history.side_effect = disnake.HTTPException(NS(status=503, reason="Offline"), "offline")
        with self.assertLogs("cogs.onboarding", level="WARNING"):
            await self.cog.apply(self.guild, self.row, "2026-12-01T00:02:00+00:00")
        self.cog.store.update.assert_not_awaited()
        channel.send.assert_not_called()

    async def test_reposted_panel_recovers_after_two_lost_commits(self):
        self.row.update(status="pending", lease_until=None)
        clock = datetime(2026, 12, 1, tzinfo=timezone.utc)
        sent = []
        missing = disnake.NotFound(NS(status=404, reason="Not Found"), {"code": 10008})
        channel = Mock(spec=disnake.TextChannel, id=13, guild=self.guild)
        self.guild.me = self.bot.user
        self.guild.get_channel = lambda _: channel
        channel.get_partial_message.return_value.edit = AsyncMock(side_effect=missing)

        async def send(**args):
            msg = NS(id=20 + len(sent), author=self.bot.user, content=args["content"],
                     components=[NS(children=args["components"])], created_at=clock + timedelta(seconds=1))
            sent.append(msg)
            return msg

        async def history(*, after, limit, **kwargs):
            noise = [NS(author=NS(id=101), created_at=sent[0].created_at)] * 105
            for msg in (noise + sent)[:limit]:
                if msg.created_at > after:
                    yield msg

        async def storage(query, fields=None):
            if fields and "status" in fields and clock.minute < 6:
                raise RuntimeError("commit interrupted")
            self.row.update(fields or {})
            return [dict(self.row)]

        channel.history = history
        channel.send = AsyncMock(side_effect=send)
        store = OnboardingStore()
        store._rows = AsyncMock(side_effect=storage)
        for minute in (0, 3, 6):
            clock = clock.replace(minute=minute)
            restarted = Onboarding(self.bot)
            restarted.store = store
            restarted.checked_role = self.cog.checked_role
            previous = self.row["lease_until"]
            with patch("util.onboarding_store.datetime") as now:
                now.now.return_value = clock
                row = await store.claim(dict(self.row))
            if minute < 6:
                with self.assertRaisesRegex(RuntimeError, "commit interrupted"):
                    await restarted.apply(self.guild, row, previous)
            else:
                await restarted.apply(self.guild, row, previous)
        channel.send.assert_awaited_once()
        self.assertEqual(self.row["panel_message"], "20")
        self.assertEqual(self.row["status"], "applied")
        await restarted.on_button_click(self.click)
        self.target.add_roles.assert_not_awaited()
        self.click.message.id = 20
        await restarted.on_button_click(self.click)
        self.target.add_roles.assert_awaited_once()
        self.assertEqual(self.target.add_roles.await_args.args[0].id, 15)

    async def test_revision_change_during_discord_lookup(self):
        self.cog.store.read.side_effect = [self.row, dict(self.row, revision="changed")]
        await self.cog.on_button_click(self.click)
        self.target.add_roles.assert_not_awaited()

    def test_role_filter_and_locales(self):
        role = NS(id=15, managed=False, permissions=disnake.Permissions.none())
        self.assertTrue(eligible(role, 10))
        role.permissions.manage_roles = True
        self.assertFalse(eligible(role, 10))
        role.permissions.manage_roles = False
        role.managed = True
        self.assertFalse(eligible(role, 10))
        self.assertEqual(t("fr", "rules.accept"), "同意規則")
        self.assertEqual(len({t(lang, "rules.accept") for lang in ("en", "ja", "zh-TW")}), 3)
