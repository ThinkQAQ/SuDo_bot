import asyncio
import unittest
from types import SimpleNamespace as NS
from unittest.mock import AsyncMock, Mock

from cogs.member import Member

import disnake

from cogs.onboarding import Onboarding, eligible
from util.i18n import t


class OnboardingTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.guild = NS(id=10, owner_id=11, preferred_locale="ja")
        self.target = NS(id=12, bot=False, roles=[], add_roles=AsyncMock(), guild=self.guild)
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
