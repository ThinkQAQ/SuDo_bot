import json
import os
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import AsyncMock

from cogs.member import Member
from cogs.portal_sync import PortalSync
from util.welcome_store import WelcomeStore, format_welcome_message


class FakePermissions:
    def __init__(self, view_channel: bool = True, send_messages: bool = True):
        self.view_channel = view_channel
        self.send_messages = send_messages


class FakeTextChannel:
    def __init__(self, channel_id: int, name: str, can_view: bool = True, can_send: bool = True):
        self.id = channel_id
        self.name = name
        self._perms = FakePermissions(view_channel=can_view, send_messages=can_send)
        self.sent_messages: list[str] = []

    def permissions_for(self, _member):
        return self._perms

    async def send(self, content: str):
        self.sent_messages.append(content)


class FakeGuild:
    def __init__(self, guild_id: int, name: str, text_channels: list[FakeTextChannel]):
        self.id = guild_id
        self.name = name
        self.text_channels = text_channels
        self.me = SimpleNamespace(id=999999)
        self.member_count = 15
        self._channels = {ch.id: ch for ch in text_channels}

    def get_channel(self, channel_id: int):
        return self._channels.get(channel_id)


class FakeBot:
    def __init__(self, guilds: list[FakeGuild]):
        self.guilds = guilds
        self.user = SimpleNamespace(id=999999, __str__=lambda self: "SuDo_bot#0001")
        self._guilds = {g.id: g for g in guilds}

    def is_ready(self) -> bool:
        return True

    def is_closed(self) -> bool:
        return False

    def get_guild(self, guild_id: int):
        return self._guilds.get(guild_id)

    def get_channel(self, channel_id: int):
        for g in self.guilds:
            ch = g.get_channel(channel_id)
            if ch is not None:
                return ch
        return None


class WelcomePortalPythonTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self._tmp_dir = tempfile.TemporaryDirectory()
        self.config_path = os.path.join(self._tmp_dir.name, "member_welcome.json")

    def tearDown(self):
        self._tmp_dir.cleanup()

    async def test_legacy_json_compatibility_and_member_events(self):
        # Seed legacy structure identical to production json/member_welcome.json
        legacy_data = {
            "1001": {
                "member_join_channel": "1101",
                "member_remove_channel": "1102",
            }
        }
        with open(self.config_path, "w", encoding="utf-8") as f:
            json.dump(legacy_data, f)

        store = WelcomeStore(self.config_path)
        ch_join = FakeTextChannel(1101, "welcome")
        ch_leave = FakeTextChannel(1102, "leave-log")
        guild_a = FakeGuild(1001, "Alpha", [ch_join, ch_leave])
        bot = FakeBot([guild_a])
        cog = Member(bot, store=store)

        new_member = SimpleNamespace(id=424242, guild=guild_a)
        await cog.on_member_join(new_member)
        await cog.on_member_remove(new_member)

        self.assertEqual(ch_join.sent_messages, ["Welcome <@424242>!"])
        self.assertEqual(ch_leave.sent_messages, ["Bye <@424242>!"])

    def test_placeholder_formatting_handles_literal_braces_safely(self):
        rendered = format_welcome_message(
            "歡迎 {user} 加入 {server}！{custom_tag} {0}",
            member_id=12345,
            guild_name="SuDo Test {user}",
        )
        # Single-pass replacement must NOT re-expand {user} inside guild_name or fail on {custom_tag}/{0}
        self.assertEqual(rendered, "歡迎 <@12345> 加入 SuDo Test {user}！{custom_tag} {0}")

    async def test_guild_isolation_and_portal_apply_vs_failure_rollback(self):
        initial_data = {
            "1001": {
                "member_join_channel": "1101",
                "member_remove_channel": "1109",
            },
            "2002": {
                "member_join_channel": "2201",
                "member_remove_channel": "",
            },
        }
        with open(self.config_path, "w", encoding="utf-8") as f:
            json.dump(initial_data, f)

        store = WelcomeStore(self.config_path)
        ch_a1 = FakeTextChannel(1101, "welcome-old", can_send=True)
        ch_a2 = FakeTextChannel(1102, "welcome-new", can_send=True)
        ch_a_locked = FakeTextChannel(1103, "locked", can_send=False)
        ch_a_leave = FakeTextChannel(1109, "leave", can_send=True)
        guild_a = FakeGuild(1001, "Guild A", [ch_a1, ch_a2, ch_a_locked, ch_a_leave])

        ch_b1 = FakeTextChannel(2201, "beta-welcome", can_send=True)
        guild_b = FakeGuild(2002, "Guild B", [ch_b1])

        bot = FakeBot([guild_a, guild_b])
        member_cog = Member(bot, store=store)
        sync_cog = PortalSync(bot, store=store, portal_api_url="http://127.0.0.1:9", shared_secret="s")

        # Apply v2 to Guild A
        ack_ok = sync_cog.apply_directive_locally(
            {
                "guildId": "1001",
                "version": 2,
                "enabled": True,
                "channelId": "1102",
                "welcomeMessage": "Hello {user}, welcome to {server}!",
            }
        )
        self.assertTrue(ack_ok["success"])

        # Member joins Guild A and Guild B -> Guild A uses new message/channel, Guild B stays untouched!
        await member_cog.on_member_join(SimpleNamespace(id=777, guild=guild_a))
        await member_cog.on_member_join(SimpleNamespace(id=888, guild=guild_b))

        self.assertEqual(ch_a1.sent_messages, [])
        self.assertEqual(ch_a2.sent_messages, ["Hello <@777>, welcome to Guild A!"])
        self.assertEqual(ch_b1.sent_messages, ["Welcome <@888>!"])

        # Verify Guild A's member_remove_channel was preserved
        self.assertEqual(store.get_guild_config(1001).remove_channel_id, "1109")

        # Attempt v3 with restricted channel (Bot lacks send_messages) -> fails & preserves v2!
        ack_fail_perm = sync_cog.apply_directive_locally(
            {
                "guildId": "1001",
                "version": 3,
                "enabled": True,
                "channelId": "1103",
                "welcomeMessage": "Broken config",
            }
        )
        self.assertFalse(ack_fail_perm["success"])
        self.assertIn("權限", ack_fail_perm["reason"])

        # Attempt v4 with deleted/non-existent channel -> fails & preserves v2!
        ack_fail_missing = sync_cog.apply_directive_locally(
            {
                "guildId": "1001",
                "version": 4,
                "enabled": True,
                "channelId": "999999",
                "welcomeMessage": "Deleted channel config",
            }
        )
        self.assertFalse(ack_fail_missing["success"])
        self.assertIn("找不到頻道", ack_fail_missing["reason"])

        # Confirm Guild A's v2 config STILL works when another member joins!
        await member_cog.on_member_join(SimpleNamespace(id=999, guild=guild_a))
        self.assertEqual(ch_a2.sent_messages[-1], "Hello <@999>, welcome to Guild A!")

        # Disable Guild A welcome message (v5) -> Guild A stops sending join messages, Guild B still sends!
        ack_disable = sync_cog.apply_directive_locally(
            {
                "guildId": "1001",
                "version": 5,
                "enabled": False,
                "channelId": "",
                "welcomeMessage": "Hello {user}, welcome to {server}!",
            }
        )
        self.assertTrue(ack_disable["success"])

        await member_cog.on_member_join(SimpleNamespace(id=1010, guild=guild_a))
        await member_cog.on_member_join(SimpleNamespace(id=2020, guild=guild_b))
        self.assertEqual(len(ch_a2.sent_messages), 2)  # No new message sent on Guild A
        self.assertEqual(ch_b1.sent_messages[-1], "Welcome <@2020>!")

    async def test_slash_command_set_join_ch_preserves_custom_message(self):
        store = WelcomeStore(self.config_path)
        store.apply_portal_directive(
            guild_id="1001",
            version=1,
            enabled=True,
            channel_id="1101",
            welcome_message="Custom hi {user}!",
        )

        ch_new = FakeTextChannel(1102, "general")
        guild_a = FakeGuild(1001, "Alpha", [ch_new])
        bot = FakeBot([guild_a])
        cog = Member(bot, store=store)

        # Simulate /set_join_ch on a fresh guild without prior join channel prompt
        guild_c = FakeGuild(3003, "Gamma", [FakeTextChannel(3301, "gamma-welcome")])
        inter = SimpleNamespace(
            guild=guild_c,
            author=SimpleNamespace(id=1),
            response=SimpleNamespace(
                is_done=lambda: False,
                defer=AsyncMock(),
                send_message=AsyncMock(),
            ),
            followup=SimpleNamespace(send=AsyncMock()),
        )
        await cog.set_join_ch.callback(cog, inter, channel_id=3301)
        inter.response.defer.assert_awaited_once()
        inter.followup.send.assert_awaited_once_with("設置成功")
        self.assertEqual(store.get_guild_config(3003).channel_id, "3301")

        # Updating channel via store.set_join_channel on 1001 keeps custom welcome_message
        store.set_join_channel(1001, 1102)
        cfg_1001 = store.get_guild_config(1001)
        self.assertEqual(cfg_1001.channel_id, "1102")
        self.assertEqual(cfg_1001.welcome_message, "Custom hi {user}!")


if __name__ == "__main__":
    unittest.main()
