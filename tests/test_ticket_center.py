import asyncio
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Dict, List, Optional
import unittest
from unittest.mock import AsyncMock, Mock, patch

import disnake

from cogs.portal_sync import PortalSync
from cogs.ticket import Ticket, build_ticket_channel_name, build_ticket_channel_topic
from tests.test_supabase_persistence_and_restart import _start_mock_supabase_server
from util.supabase_welcome import SupabaseWelcomeClient
from util.ticket_store import TicketCategoryConfig, TicketStore


class FakeRole:
    def __init__(self, role_id: int, name: str, *, bot_managed: bool = False):
        self.id = role_id
        self.name = name
        self._bot_managed = bot_managed

    def is_bot_managed(self) -> bool:
        return self._bot_managed

    def __hash__(self) -> int:
        return hash(("role", self.id))

    def __eq__(self, other: object) -> bool:
        return isinstance(other, FakeRole) and self.id == other.id


class FakeMember:
    def __init__(
        self,
        user_id: int,
        display_name: str,
        roles: Optional[List[FakeRole]] = None,
        *,
        administrator: bool = False,
        manage_channels: bool = False,
        manage_roles: bool = False,
    ):
        self.id = user_id
        self.name = display_name
        self.display_name = display_name
        self.roles = list(roles or [])
        self.guild_permissions = SimpleNamespace(
            administrator=administrator,
            manage_channels=manage_channels,
            manage_roles=manage_roles,
            view_channel=True,
            send_messages=True,
            embed_links=True,
        )

    @property
    def mention(self) -> str:
        return f"<@{self.id}>"

    def __hash__(self) -> int:
        return hash(("member", self.id))

    def __eq__(self, other: object) -> bool:
        return isinstance(other, FakeMember) and self.id == other.id


class FakeMessage:
    _next_id = 90001

    def __init__(self, channel: "FakeTicketTextChannel", author: Any, content: str = "", embed=None, components=None, allowed_mentions=None):
        self.id = FakeMessage._next_id
        FakeMessage._next_id += 1
        self.channel = channel
        self.author = author
        self.content = content
        self.embeds = [embed] if embed is not None else []
        self.components = list(components or [])
        self.allowed_mentions = allowed_mentions
        self.edit_count = 0

    async def edit(self, content=None, embed=None, components=None, allowed_mentions=None):
        self.edit_count += 1
        if content is not None:
            self.content = content
        if embed is not None:
            self.embeds = [embed]
        if components is not None:
            self.components = list(components)
        if allowed_mentions is not None:
            self.allowed_mentions = allowed_mentions
        return self

    async def delete(self):
        self.channel._messages.pop(self.id, None)


class FakeCategoryChannel:
    def __init__(self, cat_id: int, name: str, *, bot_can_manage: bool = True):
        self.id = cat_id
        self.name = name
        self.type = SimpleNamespace(value=4)
        self._bot_can_manage = bot_can_manage

    def permissions_for(self, _member: Any):
        return SimpleNamespace(
            view_channel=self._bot_can_manage,
            manage_channels=self._bot_can_manage,
        )


class FakeTicketTextChannel:
    def __init__(
        self,
        channel_id: int,
        name: str,
        guild: "FakeTicketGuild",
        *,
        category: Optional[FakeCategoryChannel] = None,
        topic: str = "",
        overwrites: Optional[Dict[Any, disnake.PermissionOverwrite]] = None,
        bot_can_send: bool = True,
    ):
        self.id = channel_id
        self.name = name
        self.guild = guild
        self.category = category
        self.topic = topic
        self.overwrites: Dict[Any, disnake.PermissionOverwrite] = dict(overwrites or {})
        self._bot_can_send = bot_can_send
        self._messages: Dict[int, FakeMessage] = {}
        self.fail_next_edit: Optional[Exception] = None
        self.fail_next_set_permissions: Optional[Exception] = None

    @property
    def mention(self) -> str:
        return f"<#{self.id}>"

    def permissions_for(self, member: FakeMember):
        if getattr(member.guild_permissions, "administrator", False):
            return SimpleNamespace(view_channel=True, send_messages=True, embed_links=True)
        if member == self.guild.me:
            return SimpleNamespace(
                view_channel=self._bot_can_send,
                send_messages=self._bot_can_send,
                embed_links=self._bot_can_send,
            )

        # Evaluate real Discord overwrite hierarchy: @everyone -> roles -> member
        view = True
        send = True
        ev_ow = self.overwrites.get(self.guild.default_role)
        if ev_ow is not None:
            if ev_ow.view_channel is False:
                view = False
            elif ev_ow.view_channel is True:
                view = True
            if ev_ow.send_messages is False:
                send = False
            elif ev_ow.send_messages is True:
                send = True

        role_allow_view = False
        role_deny_view = False
        role_allow_send = False
        role_deny_send = False
        for role in member.roles:
            r_ow = self.overwrites.get(role)
            if r_ow is not None:
                if r_ow.view_channel is True:
                    role_allow_view = True
                elif r_ow.view_channel is False:
                    role_deny_view = True
                if r_ow.send_messages is True:
                    role_allow_send = True
                elif r_ow.send_messages is False:
                    role_deny_send = True
        if role_deny_view:
            view = False
        if role_allow_view:
            view = True
        if role_deny_send:
            send = False
        if role_allow_send:
            send = True

        m_ow = self.overwrites.get(member)
        if m_ow is not None:
            if m_ow.view_channel is False:
                view = False
            elif m_ow.view_channel is True:
                view = True
            if m_ow.send_messages is False:
                send = False
            elif m_ow.send_messages is True:
                send = True

        return SimpleNamespace(view_channel=view, send_messages=send, embed_links=True)

    async def send(self, content: str = "", embed=None, components=None, allowed_mentions=None) -> FakeMessage:
        msg = FakeMessage(
            self,
            self.guild.me,
            content=content,
            embed=embed,
            components=components,
            allowed_mentions=allowed_mentions,
        )
        self._messages[msg.id] = msg
        return msg

    async def fetch_message(self, message_id: int) -> FakeMessage:
        msg = self._messages.get(int(message_id))
        if msg is None:
            raise LookupError("Message not found")
        return msg

    async def history(self, limit: int = 10, after=None):
        for msg in list(reversed(list(self._messages.values())))[:limit]:
            yield msg

    async def edit(self, *, category=None, overwrites=None, reason=None):
        if self.fail_next_edit is not None:
            err = self.fail_next_edit
            self.fail_next_edit = None
            raise err
        if category is not None:
            self.category = category
        if overwrites is not None:
            self.overwrites = dict(overwrites)
        return self

    async def set_permissions(self, target: Any, overwrite: Optional[disnake.PermissionOverwrite] = None, reason=None):
        if self.fail_next_set_permissions is not None:
            err = self.fail_next_set_permissions
            self.fail_next_set_permissions = None
            raise err
        if overwrite is None:
            self.overwrites.pop(target, None)
        else:
            self.overwrites[target] = overwrite


class FakeTicketGuild:
    _next_ch_id = 55001

    def __init__(self, guild_id: int, name: str, owner_id: int = 9001):
        self.id = guild_id
        self.name = name
        self.owner_id = owner_id
        self.default_role = FakeRole(guild_id, "@everyone")
        self.roles: List[FakeRole] = [self.default_role]
        self.categories: List[FakeCategoryChannel] = []
        self.text_channels: List[FakeTicketTextChannel] = []
        self.members: Dict[int, FakeMember] = {}
        self.me = FakeMember(8888, "SuDo_bot", manage_channels=True, manage_roles=True)
        self.members[self.me.id] = self.me
        self.create_channel_calls = 0

    @property
    def channels(self):
        return list(self.categories) + list(self.text_channels)

    def add_role(self, role: FakeRole) -> FakeRole:
        self.roles.append(role)
        return role

    def add_category(self, cat: FakeCategoryChannel) -> FakeCategoryChannel:
        self.categories.append(cat)
        return cat

    def add_text_channel(self, ch: FakeTicketTextChannel) -> FakeTicketTextChannel:
        self.text_channels.append(ch)
        return ch

    def add_member(self, m: FakeMember) -> FakeMember:
        self.members[m.id] = m
        return m

    def get_channel(self, channel_id: int):
        for c in self.channels:
            if c.id == int(channel_id):
                return c
        return None

    def get_role(self, role_id: int):
        for r in self.roles:
            if r.id == int(role_id):
                return r
        return None

    def get_member(self, user_id: int):
        return self.members.get(int(user_id))

    async def fetch_member(self, user_id: int):
        m = self.members.get(int(user_id))
        if m is None:
            raise LookupError("Member not found")
        return m

    async def fetch_channels(self):
        return self.channels

    async def create_text_channel(self, *, name: str, category=None, overwrites=None, topic: str = "", reason=None):
        self.create_channel_calls += 1
        cid = FakeTicketGuild._next_ch_id
        FakeTicketGuild._next_ch_id += 1
        ch = FakeTicketTextChannel(
            cid,
            name,
            self,
            category=category,
            topic=topic,
            overwrites=overwrites,
        )
        self.text_channels.append(ch)
        return ch


class FakeTicketBot:
    def __init__(self, guilds: List[FakeTicketGuild]):
        self.guilds = list(guilds)
        self.user = SimpleNamespace(id=8888, __str__=lambda self: "SuDo_bot#0001")
        self._cogs: Dict[str, Any] = {}

    def is_ready(self) -> bool:
        return True

    def is_closed(self) -> bool:
        return False

    def get_guild(self, guild_id: int):
        for g in self.guilds:
            if g.id == int(guild_id):
                return g
        return None

    def add_cog(self, cog: Any):
        self._cogs[type(cog).__name__] = cog

    def get_cog(self, name: str):
        return self._cogs.get(name)


def _make_component_inter(
    *,
    guild: FakeTicketGuild,
    channel: FakeTicketTextChannel,
    message: Optional[FakeMessage],
    author: FakeMember,
    custom_id: str,
    locale=disnake.Locale.zh_TW,
    values: Optional[List[str]] = None,
):
    done = False
    sent_modal = {}

    async def mark_done(*_a, **_kw):
        nonlocal done
        done = True

    async def capture_modal(modal):
        nonlocal done
        done = True
        sent_modal["modal"] = modal

    send_message = AsyncMock(side_effect=mark_done)
    defer = AsyncMock(side_effect=mark_done)
    followup_send = AsyncMock()

    inter = SimpleNamespace(
        guild=guild,
        channel=channel,
        message=message,
        author=author,
        user=author,
        locale=locale,
        values=values or [],
        component=SimpleNamespace(custom_id=custom_id),
        response=SimpleNamespace(
            is_done=lambda: done,
            send_message=send_message,
            send_modal=AsyncMock(side_effect=capture_modal),
            defer=defer,
        ),
        followup=SimpleNamespace(send=followup_send),
        sent_modal=sent_modal,
    )
    return inter


def _make_modal_inter(
    *,
    guild: FakeTicketGuild,
    author: FakeMember,
    custom_id: str,
    issue_text: str,
    locale=disnake.Locale.zh_TW,
):
    done = False

    async def mark_done(*_a, **_kw):
        nonlocal done
        done = True

    return SimpleNamespace(
        guild=guild,
        author=author,
        user=author,
        locale=locale,
        custom_id=custom_id,
        text_values={"issue_summary": issue_text},
        response=SimpleNamespace(
            is_done=lambda: done,
            send_message=AsyncMock(side_effect=mark_done),
            defer=AsyncMock(side_effect=mark_done),
        ),
        followup=SimpleNamespace(send=AsyncMock()),
    )


class TicketCenterMvpTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.sb_key = "sb_secret_ticket_test_key"
        self.server, self.db_state, self.sb_url = _start_mock_supabase_server(self.sb_key)
        self.sb_client = SupabaseWelcomeClient(self.sb_url, self.sb_key)

        self.guild = FakeTicketGuild(1001, "Alpha Support Guild", owner_id=9001)
        self.support_role = self.guild.add_role(FakeRole(7001, "Support Team"))
        self.member_role = self.guild.add_role(FakeRole(7002, "Member"))
        self.open_cat = self.guild.add_category(FakeCategoryChannel(4001, "Active Tickets"))
        self.archive_cat = self.guild.add_category(FakeCategoryChannel(4002, "Archived Tickets"))
        self.panel_ch = self.guild.add_text_channel(FakeTicketTextChannel(3001, "support-desk", self.guild))
        self.panel_ch_2 = self.guild.add_text_channel(FakeTicketTextChannel(3002, "new-support-desk", self.guild))

        self.requester_a = self.guild.add_member(FakeMember(2001, "Alice", [self.member_role]))
        self.bystander_b = self.guild.add_member(FakeMember(2002, "Bob", [self.member_role]))
        self.staff_1 = self.guild.add_member(FakeMember(3101, "StaffOne", [self.support_role]))
        self.staff_2 = self.guild.add_member(FakeMember(3102, "StaffTwo", [self.support_role]))

        self.bot = FakeTicketBot([self.guild])
        self.store = TicketStore(supabase_client=self.sb_client)
        self.cog = Ticket(self.bot, store=self.store)
        self.bot.add_cog(self.cog)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    async def _configure_and_publish_panel(
        self,
        *,
        panel_locale: str = "zh-TW",
        panel_channel_id: str = "3001",
        categories: Optional[List[TicketCategoryConfig]] = None,
    ) -> FakeMessage:
        cats = categories or [
            TicketCategoryConfig("general", "一般諮詢", "帳號與常見問題", True, 1),
            TicketCategoryConfig("billing", "帳務支援", "付款與訂單查詢", True, 2),
        ]
        saved = self.store.save_guild_settings(
            guild_id="1001",
            panel_locale=panel_locale,
            panel_title="SuDo 客服中心",
            panel_description="請點擊下方分類按鈕建立私人工單。",
            panel_channel_id=panel_channel_id,
            open_category_id=str(self.open_cat.id),
            archive_category_id=str(self.archive_cat.id),
            support_role_ids=[str(self.support_role.id)],
            categories=cats,
            updated_by="9001",
        )
        # Save and Publish are separated: saving must NOT mark published or emit message ID!
        prev_msg_id = saved.published_message_id

        req_pub = self.store.request_panel_publish("1001", "9001")
        self.assertEqual(req_pub.publish_status, "Pending")

        directive = {
            "guildId": "1001",
            "publishVersion": req_pub.publish_version,
            "panelLocale": req_pub.panel_locale,
            "panelTitle": req_pub.panel_title,
            "panelDescription": req_pub.panel_description,
            "panelChannelId": req_pub.panel_channel_id,
            "openCategoryId": req_pub.open_category_id,
            "archiveCategoryId": req_pub.archive_category_id,
            "supportRoleIds": req_pub.support_role_ids,
            "categories": [c.to_dict() for c in req_pub.categories],
            "publishedChannelId": prev_msg_id and saved.published_channel_id or saved.published_channel_id,
            "publishedMessageId": prev_msg_id,
        }
        ack = await self.cog.execute_panel_publish_directive(directive)
        self.assertTrue(ack["success"], f"Panel publish failed: {ack}")
        accepted = self.store.ack_panel_publish(
            guild_id="1001",
            publish_version=int(req_pub.publish_version or 1),
            success=True,
            channel_id=ack["channelId"],
            message_id=ack["messageId"],
        )
        self.assertTrue(accepted)
        target_ch = self.guild.get_channel(int(ack["channelId"]))
        return await target_ch.fetch_message(int(ack["messageId"]))

    async def test_ac1_panel_inplace_update_republish_invalidation_and_disabled_category(self):
        # 1. First publish creates panel message M1 in #support-desk (3001)
        m1 = await self._configure_and_publish_panel()
        self.assertEqual(len(self.panel_ch._messages), 1)

        # 2. Same-channel update edits M1 in-place (still 1 message, same message ID)
        m1_updated = await self._configure_and_publish_panel(
            categories=[
                TicketCategoryConfig("general", "一般諮詢（更新）", "更新後說明", True, 1),
                TicketCategoryConfig("billing", "帳務支援", "付款與訂單查詢", True, 2),
            ]
        )
        self.assertEqual(m1_updated.id, m1.id)
        self.assertEqual(len(self.panel_ch._messages), 1)
        self.assertGreaterEqual(m1.edit_count, 1)

        # 3. Republish to a NEW channel (3002) -> creates M2, disables M1 buttons, and clicking M1 rejects as invalid!
        m2 = await self._configure_and_publish_panel(panel_channel_id="3002")
        self.assertNotEqual(m2.id, m1.id)
        stale_click = _make_component_inter(
            guild=self.guild,
            channel=self.panel_ch,
            message=m1,
            author=self.requester_a,
            custom_id="sudo_tkt:open:1001:general",
        )
        await self.cog.handle_ticket_button_click(stale_click)
        stale_reply = stale_click.response.send_message.await_args.args[0]
        self.assertIn("已失效", stale_reply)

        # 4. Delete M2 in Discord and republish in 3002 -> creates M3 cleanly, M2 remains invalid
        await m2.delete()
        m3 = await self._configure_and_publish_panel(panel_channel_id="3002")
        self.assertNotEqual(m3.id, m2.id)

        # 5. Open a billing ticket while billing is enabled, then disable billing category:
        #    - New billing tickets are blocked
        #    - Existing billing ticket can still be claimed and closed!
        modal_open = _make_modal_inter(
            guild=self.guild,
            author=self.requester_a,
            custom_id=f"sudo_tkt:modal:1001:billing:{m3.id}",
            issue_text="Order #12345 payment check",
        )
        await self.cog.handle_ticket_modal_submit(modal_open)
        t_rec = self.store.get_active_user_ticket("1001", str(self.requester_a.id))
        self.assertIsNotNone(t_rec)

        # Disable `billing` category in settings
        self.store.save_guild_settings(
            guild_id="1001",
            panel_locale="zh-TW",
            panel_title="SuDo 客服中心",
            panel_description="Desc",
            panel_channel_id="3002",
            open_category_id=str(self.open_cat.id),
            archive_category_id=str(self.archive_cat.id),
            support_role_ids=[str(self.support_role.id)],
            categories=[
                TicketCategoryConfig("general", "一般諮詢", "", True, 1),
                TicketCategoryConfig("billing", "帳務支援", "", False, 2),
            ],
            updated_by="9001",
        )

        # Another member trying to open disabled `billing` category is blocked both on button click and modal submit
        click_disabled = _make_component_inter(
            guild=self.guild,
            channel=self.panel_ch_2,
            message=m3,
            author=self.bystander_b,
            custom_id="sudo_tkt:open:1001:billing",
        )
        await self.cog.handle_ticket_button_click(click_disabled)
        self.assertIn("停用", click_disabled.response.send_message.await_args.args[0])

        # Existing `billing` ticket can STILL be claimed by staff_1!
        t_ch = self.guild.get_channel(int(t_rec.channel_id))
        ctrl_msg = await t_ch.fetch_message(int(t_rec.control_message_id))
        claim_inter = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_1,
            custom_id=f"sudo_tkt:claim:1001:{t_rec.id}",
        )
        await self.cog.handle_ticket_button_click(claim_inter)
        updated_t = self.store.get_ticket("1001", t_rec.id)
        self.assertEqual(updated_t.status, "Claimed")
        self.assertEqual(updated_t.claimed_by_user_id, str(self.staff_1.id))

    async def test_ac2_private_channel_permissions_mention_safety_duplicate_open_and_lost_response_retry(self):
        panel_msg = await self._configure_and_publish_panel()

        # Concurrent double modal submission from same requester + `@everyone` injection attempt
        m_sub_1 = _make_modal_inter(
            guild=self.guild,
            author=self.requester_a,
            custom_id=f"sudo_tkt:modal:1001:general:{panel_msg.id}",
            issue_text="Help @everyone @here <@&7001> secret account issue",
        )
        m_sub_2 = _make_modal_inter(
            guild=self.guild,
            author=self.requester_a,
            custom_id=f"sudo_tkt:modal:1001:general:{panel_msg.id}",
            issue_text="Duplicate rapid click",
        )
        await asyncio.gather(
            self.cog.handle_ticket_modal_submit(m_sub_1),
            self.cog.handle_ticket_modal_submit(m_sub_2),
        )

        tickets = self.store.list_guild_tickets("1001")
        self.assertEqual(len(tickets), 1, "Duplicate concurrent submit must create ONLY 1 ticket")
        self.assertEqual(self.guild.create_channel_calls, 1, "Must create ONLY 1 Discord channel")

        t1 = tickets[0]
        self.assertEqual(t1.status, "Open")
        t_ch = self.guild.get_channel(int(t1.channel_id))
        self.assertIsNotNone(t_ch)
        # Channel name uses ticket number ONLY (no PII or issue text)
        self.assertEqual(t_ch.name, build_ticket_channel_name(1))
        self.assertNotIn("alice", t_ch.name.lower())
        self.assertNotIn("secret", t_ch.name.lower())

        # Privacy check: DB row & audit logs must NEVER store issue description text!
        raw_db_ticket = self.db_state.ticket_rows[t1.id]
        self.assertNotIn("secret account issue", str(raw_db_ticket))
        self.assertNotIn("secret account issue", str(self.db_state.ticket_audit_rows))

        # Mention safety check on posted Discord control message
        ctrl_msg = await t_ch.fetch_message(int(t1.control_message_id))
        self.assertFalse(ctrl_msg.allowed_mentions.everyone)
        embed_issue_val = ctrl_msg.embeds[0].fields[-1].value
        self.assertNotIn("@everyone", embed_issue_val)
        self.assertNotIn("@here", embed_issue_val)

        # Permission isolation check:
        # - Requester Alice: allowed
        # - StaffOne (support role): allowed
        # - Bystander Bob (normal member): DENIED
        self.assertTrue(t_ch.permissions_for(self.requester_a).view_channel)
        self.assertTrue(t_ch.permissions_for(self.requester_a).send_messages)
        self.assertTrue(t_ch.permissions_for(self.staff_1).view_channel)
        self.assertTrue(t_ch.permissions_for(self.staff_1).send_messages)
        self.assertFalse(t_ch.permissions_for(self.bystander_b).view_channel)
        self.assertFalse(t_ch.permissions_for(self.bystander_b).send_messages)

        # Clicking panel open button again while ticket #0001 is still active returns existing ticket link (no modal)
        click_again = _make_component_inter(
            guild=self.guild,
            channel=self.panel_ch,
            message=panel_msg,
            author=self.requester_a,
            custom_id="sudo_tkt:open:1001:general",
        )
        await self.cog.handle_ticket_button_click(click_again)
        self.assertNotIn("modal", click_again.sent_modal)
        self.assertIn(f"<#{t_ch.id}>", click_again.response.send_message.await_args.args[0])

        # Simulated lost Discord create_text_channel response on Bob's ticket #0002:
        # Pre-create orphan channel `ticket-0002` with topic `sudo-ticket:1001:2` while DB row is stuck in `Creating`
        outcome, t2_creating = self.store.begin_ticket_creation("1001", str(self.bystander_b.id), "Bob", "general")
        self.assertEqual(outcome, "created")
        orphan_ch = FakeTicketTextChannel(
            55999,
            build_ticket_channel_name(t2_creating.ticket_number),
            self.guild,
            category=self.open_cat,
            topic=build_ticket_channel_topic("1001", t2_creating.ticket_number),
        )
        self.guild.add_text_channel(orphan_ch)
        prev_create_calls = self.guild.create_channel_calls

        bob_retry_modal = _make_modal_inter(
            guild=self.guild,
            author=self.bystander_b,
            custom_id=f"sudo_tkt:modal:1001:general:{panel_msg.id}",
            issue_text="Retrying after lost response",
        )
        await self.cog.handle_ticket_modal_submit(bob_retry_modal)
        self.assertEqual(self.guild.create_channel_calls, prev_create_calls, "Retry must adopt existing channel, not create a duplicate")
        t2_final = self.store.get_ticket("1001", t2_creating.id)
        self.assertEqual(t2_final.status, "Open")
        self.assertEqual(t2_final.channel_id, str(orphan_ch.id))
        self.assertFalse(orphan_ch.permissions_for(self.requester_a).view_channel)

    async def _submit(self, panel):
        modal = _make_modal_inter(guild=self.guild, author=self.requester_a,
                                  custom_id=f"sudo_tkt:modal:1001:general:{panel.id}", issue_text="Private")
        await self.cog.handle_ticket_modal_submit(modal)
        return self.store.get_active_user_ticket("1001", self.requester_a.id)

    def _action(self, channel, card, ticket, action="close", actor=None):
        return _make_component_inter(guild=self.guild, channel=channel, message=card,
                                     author=actor or self.staff_1,
                                     custom_id=f"sudo_tkt:{action}:1001:{ticket.id}")

    async def test_ticket_outage_does_not_block_portal_sync(self):
        welcome, messages = Mock(), Mock()
        sync = PortalSync(self.bot, store=welcome, msg_store=messages, ticket_store=self.store,
                          portal_api_url="http://localhost", shared_secret="fixture")
        with patch.object(self.store, "hydrate_from_supabase", side_effect=RuntimeError("unavailable")), \
                patch.object(sync.sync_loop, "start") as start, self.assertLogs("cogs.portal_sync", "WARNING"):
            await sync.on_ready()
        start.assert_called_once()
        welcome.hydrate_from_supabase.assert_called_once()
        messages.hydrate_from_supabase.assert_called_once()

    def test_ticket_migration_005(self):
        migrations = Path(__file__).resolve().parents[1] / "supabase" / "migrations"
        self.assertEqual(list(migrations.glob("005_*.sql")), [migrations / "005_ticket_center_mvp.sql"])
        ddl = (migrations / "005_ticket_center_mvp.sql").read_text(encoding="utf-8").lower()
        self.assertIn("create unique index if not exists uq_guild_tickets_one_active_per_user", ddl)
        self.assertIn("revoke all on table public.guild_tickets from public, anon, authenticated", ddl)

    async def test_modal_rejects_deleted_or_unverifiable_panel(self):
        panel = await self._configure_and_publish_panel()
        with patch.object(self.panel_ch, "fetch_message", AsyncMock(side_effect=asyncio.TimeoutError())):
            self.assertIsNone(await self._submit(panel))
        await panel.delete()
        self.assertIsNone(await self._submit(panel))
        self.assertEqual(self.guild.create_channel_calls, 0)

    async def test_public_name_collision_and_real_create_timeout(self):
        panel = await self._configure_and_publish_panel()
        public = self.guild.add_text_channel(FakeTicketTextChannel(3100, "ticket-0001", self.guild))
        create = self.guild.create_text_channel

        async def lost_response(**kwargs):
            await create(**kwargs)
            raise asyncio.TimeoutError()

        with patch.object(self.guild, "create_text_channel", lost_response):
            pending = await self._submit(panel)
        self.assertFalse(public._messages)
        self.assertEqual(pending.status, "Creating")
        self.cog = Ticket(self.bot, store=TicketStore(self.sb_client))
        opened = await self._submit(panel)
        self.assertEqual((opened.id, opened.status), (pending.id, "Open"))
        self.assertEqual(self.guild.create_channel_calls, 1)
        self.assertNotEqual(opened.channel_id, str(public.id))
        self.assertFalse(public._messages)

    async def test_stale_control_and_archive_retry_after_channel_moved(self):
        panel = await self._configure_and_publish_panel()
        ticket = await self._submit(panel)
        channel = self.guild.get_channel(int(ticket.channel_id))
        card = await channel.fetch_message(int(ticket.control_message_id))
        for action in ("claim", "close"):
            await self.cog.handle_ticket_button_click(self._action(self.panel_ch, panel, ticket, action))
            self.assertEqual(self.store.get_ticket("1001", ticket.id).status, "Open")
        self.staff_1.roles.append(self.member_role)
        with patch.object(card, "edit", AsyncMock(side_effect=asyncio.TimeoutError())):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket))
        self.assertEqual(self.store.get_ticket("1001", ticket.id).status, "ArchiveFailed")
        self.assertEqual(channel.category, self.archive_cat)
        self.assertFalse(channel.permissions_for(self.requester_a).view_channel)
        self.assertFalse(channel.permissions_for(self.bystander_b).view_channel)
        await self.cog.handle_ticket_button_click(self._action(channel, card, ticket))
        self.assertEqual(self.store.get_ticket("1001", ticket.id).status, "Closed")

    async def test_archive_commit_outage_recovers_on_restart_without_expanding_access(self):
        panel = await self._configure_and_publish_panel()
        ticket = await self._submit(panel)
        channel = self.guild.get_channel(int(ticket.channel_id))
        card = await channel.fetch_message(int(ticket.control_message_id))
        self.db_state.ticket_settings_rows["1001"]["support_role_ids"].append(str(self.member_role.id))
        with patch.object(self.store, "complete_ticket_archive", side_effect=RuntimeError("offline")):
            with self.assertLogs("cogs.ticket", level="WARNING"):
                await self.cog.handle_ticket_button_click(self._action(channel, card, ticket))
        self.assertEqual(self.store.get_ticket("1001", ticket.id).status, "Archiving")
        self.assertFalse(channel.permissions_for(self.bystander_b).view_channel)
        self.assertFalse(channel.permissions_for(self.requester_a).view_channel)
        restarted = Ticket(self.bot, store=TicketStore(self.sb_client))
        await restarted.recover_archives()
        await restarted.recover_archives()
        result = self.store.get_ticket("1001", ticket.id)
        self.assertEqual(result.status, "Closed")
        self.assertEqual(result.closed_by_user_id, str(self.staff_1.id))
        self.assertTrue(all(b.disabled for b in card.components[0]))

    async def test_publish_lost_ack_beyond_ten_messages(self):
        real = self.cog.execute_panel_publish_directive
        async def retry(directive):
            result = await real(directive)
            for _ in range(15):
                await self.panel_ch.send("noise")
            recovered = await real(directive)
            self.assertEqual(result["messageId"], recovered["messageId"])
            return recovered
        with patch.object(self.cog, "execute_panel_publish_directive", retry):
            await self._configure_and_publish_panel()

    async def _claim_fixture(self):
        ticket = await self._submit(await self._configure_and_publish_panel())
        channel = self.guild.get_channel(int(ticket.channel_id))
        card = await channel.fetch_message(int(ticket.control_message_id))
        return ticket, channel, card

    def _assert_single_claim(self, ticket, channel, card):
        saved = self.store.get_ticket("1001", ticket.id)
        self.assertEqual((saved.status, saved.claimed_by_user_id), ("Claimed", "3101"))
        self.assertEqual(card.embeds[0].fields[3].value, "<@3101>")
        self.assertEqual(card.embeds[0].fields[4].value, "Private")
        self.assertTrue(card.components[0][0].disabled)
        self.assertFalse(card.components[0][1].disabled)
        notices = [m for m in channel._messages.values() if m.id != card.id and m.author == self.guild.me]
        self.assertEqual(len(notices), 1)
        self.assertIn("<@3101>", notices[0].content)
        self.assertEqual(sum(r["action"] == "ticket_claimed" for r in self.db_state.ticket_audit_rows), 1)
        self.assertTrue(saved.claim_synced)

    async def test_claim_card_failure_concurrent_retry_keeps_winner(self):
        ticket, channel, card = await self._claim_fixture()
        def claim(actor):
            return self._action(channel, card, ticket, "claim", actor)
        with patch.object(card, "edit", AsyncMock(side_effect=asyncio.TimeoutError())):
            await self.cog.handle_ticket_button_click(claim(self.staff_1))
        self.assertEqual(self.store.get_ticket("1001", ticket.id).claimed_by_user_id, "3101")
        loser = claim(self.staff_2)
        await asyncio.gather(self.cog.handle_ticket_button_click(loser),
                             self.cog.handle_ticket_button_click(claim(self.staff_1)))
        self.assertIn("3101", loser.followup.send.await_args.args[0])
        self._assert_single_claim(ticket, channel, card)

    async def test_claim_card_failure_recovers_on_restart(self):
        ticket, channel, card = await self._claim_fixture()
        with patch.object(card, "edit", AsyncMock(side_effect=asyncio.TimeoutError())):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket, "claim"))
        restarted = Ticket(self.bot, store=TicketStore(self.sb_client))
        await restarted.recover_archives()
        await restarted.recover_archives()
        self._assert_single_claim(ticket, channel, card)

    async def test_claim_notice_failure_retries_only_notice(self):
        ticket, channel, card = await self._claim_fixture()
        with patch.object(channel, "send", AsyncMock(side_effect=asyncio.TimeoutError())):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket, "claim"))
        self.assertEqual(card.embeds[0].fields[3].value, "<@3101>")
        self.assertEqual(len(channel._messages), 1)
        for actor in (self.staff_2, self.staff_1):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket, "claim", actor))
        self.assertEqual(card.edit_count, 1)
        self._assert_single_claim(ticket, channel, card)

    async def test_claim_notice_response_lost_restart_does_not_repeat(self):
        ticket, channel, card = await self._claim_fixture()
        send = channel.send
        async def delivered(*args, **kwargs):
            await send(*args, **kwargs)
            raise asyncio.TimeoutError()
        with patch.object(channel, "send", delivered):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket, "claim"))
        restarted = Ticket(self.bot, store=TicketStore(self.sb_client))
        await restarted.recover_archives()
        self._assert_single_claim(ticket, channel, card)

    async def test_claim_confirmation_outage_and_history_timeout(self):
        ticket, channel, card = await self._claim_fixture()
        with patch.object(self.store, "confirm_claim_sync", side_effect=RuntimeError("offline")):
            await self.cog.handle_ticket_button_click(self._action(channel, card, ticket, "claim"))
        self.assertFalse(self.store.get_ticket("1001", ticket.id).claim_synced)
        restarted = Ticket(self.bot, store=TicketStore(self.sb_client))
        with patch.object(channel, "history", Mock(side_effect=asyncio.TimeoutError())):
            await restarted.recover_archives()
        self.assertFalse(self.store.get_ticket("1001", ticket.id).claim_synced)
        await restarted.recover_archives()
        self.assertEqual(card.edit_count, 1)
        self._assert_single_claim(ticket, channel, card)

    async def test_ac3_ac4_concurrent_claim_role_revocation_partial_archive_retry_and_lockdown(self):
        panel_msg = await self._configure_and_publish_panel()
        modal_open = _make_modal_inter(
            guild=self.guild,
            author=self.requester_a,
            custom_id=f"sudo_tkt:modal:1001:general:{panel_msg.id}",
            issue_text="Need billing & tech assistance",
        )
        await self.cog.handle_ticket_modal_submit(modal_open)
        t_rec = self.store.get_active_user_ticket("1001", str(self.requester_a.id))
        t_ch = self.guild.get_channel(int(t_rec.channel_id))
        ctrl_msg = await t_ch.fetch_message(int(t_rec.control_message_id))

        # 1. Non-staff member (requester Alice and bystander Bob) cannot claim or close
        non_staff_claim = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.bystander_b,
            custom_id=f"sudo_tkt:claim:1001:{t_rec.id}",
        )
        await self.cog.handle_ticket_button_click(non_staff_claim)
        self.assertIn("客服權限", non_staff_claim.response.send_message.await_args.args[0])

        # 2. Two authorized support staff click Claim concurrently -> ONLY ONE succeeds!
        c1 = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_1,
            custom_id=f"sudo_tkt:claim:1001:{t_rec.id}",
        )
        c2 = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_2,
            custom_id=f"sudo_tkt:claim:1001:{t_rec.id}",
        )
        await asyncio.gather(
            self.cog.handle_ticket_button_click(c1),
            self.cog.handle_ticket_button_click(c2),
        )

        r1 = c1.followup.send.await_args.args[0]
        r2 = c2.followup.send.await_args.args[0]
        success_replies = [r for r in (r1, r2) if "已接下工單" in r]
        already_replies = [r for r in (r1, r2) if "已由" in r]
        self.assertEqual(len(success_replies), 1, f"Exactly 1 staff must win claim, got: {(r1, r2)}")
        self.assertEqual(len(already_replies), 1, f"Other staff must receive already_claimed, got: {(r1, r2)}")

        # Other support staff STILL retain collaborative channel access after claim
        self.assertTrue(t_ch.permissions_for(self.staff_1).view_channel)
        self.assertTrue(t_ch.permissions_for(self.staff_2).view_channel)

        # 3. Revoke staff_2's support role -> live permission re-check immediately blocks close!
        self.staff_2.roles.clear()
        revoked_close = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_2,
            custom_id=f"sudo_tkt:close:1001:{t_rec.id}",
        )
        await self.cog.handle_ticket_button_click(revoked_close)
        self.assertIn("客服權限", revoked_close.response.send_message.await_args.args[0])
        self.assertEqual(self.store.get_ticket("1001", t_rec.id).status, "Claimed")

        # 4. Simulated partial archive failure (Discord channel move/overwrite edit fails mid-flight):
        #    Must mark `ArchiveFailed` (NEVER `Closed`), record error, and keep close retryable!
        t_ch.fail_next_edit = disnake.HTTPException(SimpleNamespace(status=500, reason="Server Error"), "Discord 500")
        fail_close = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_1,
            custom_id=f"sudo_tkt:close:1001:{t_rec.id}",
        )
        await self.cog.handle_ticket_button_click(fail_close)
        after_fail = self.store.get_ticket("1001", t_rec.id)
        self.assertEqual(after_fail.status, "ArchiveFailed")
        self.assertIsNotNone(after_fail.last_error)
        self.assertIn("封存", fail_close.followup.send.await_args.args[0])

        # 5. Retry close on `ArchiveFailed` ticket -> converges Discord channel & DB to `Closed`!
        retry_close = _make_component_inter(
            guild=self.guild,
            channel=t_ch,
            message=ctrl_msg,
            author=self.staff_1,
            custom_id=f"sudo_tkt:close:1001:{t_rec.id}",
        )
        await self.cog.handle_ticket_button_click(retry_close)
        closed_t = self.store.get_ticket("1001", t_rec.id)
        self.assertEqual(closed_t.status, "Closed")
        self.assertIsNone(closed_t.last_error)
        self.assertEqual(t_ch.category, self.archive_cat)

        # Verify archive lockdown:
        # - Requester Alice LOST access
        # - Unauthorized bystander Bob STILL denied (archive never leaks access!)
        # - Support role StaffOne STILL has read access
        # - Action buttons on control card are disabled
        self.assertFalse(t_ch.permissions_for(self.requester_a).view_channel)
        self.assertFalse(t_ch.permissions_for(self.bystander_b).view_channel)
        self.assertTrue(t_ch.permissions_for(self.staff_1).view_channel)
        for row in ctrl_msg.components:
            buttons = row if isinstance(row, list) else getattr(row, "children", [row])
            for btn in buttons:
                self.assertTrue(btn.disabled, "Archived ticket control buttons must be disabled")

    async def test_ac6_restart_recovery_trilingual_locales_and_deleted_channel_reconciliation(self):
        # Publish English panel (`panel_locale = "en-US"`)
        panel_msg = await self._configure_and_publish_panel(panel_locale="en-US")
        self.assertIn("Categories", panel_msg.embeds[0].fields[0].name)

        # 1. Japanese user clicks panel -> receives Japanese modal!
        ja_click = _make_component_inter(
            guild=self.guild,
            channel=self.panel_ch,
            message=panel_msg,
            author=self.requester_a,
            custom_id="sudo_tkt:open:1001:general",
            locale=disnake.Locale.ja,
        )
        await self.cog.handle_ticket_button_click(ja_click)
        ja_modal = ja_click.sent_modal["modal"]
        self.assertIn("チケット作成", ja_modal.title)

        # Submit modal in Japanese -> ephemeral confirmation in Japanese, shared channel card in guild's English!
        ja_submit = _make_modal_inter(
            guild=self.guild,
            author=self.requester_a,
            custom_id=f"sudo_tkt:modal:1001:general:{panel_msg.id}",
            issue_text="日本語での問い合わせテスト",
            locale=disnake.Locale.ja,
        )
        await self.cog.handle_ticket_modal_submit(ja_submit)
        self.assertIn("作成しました", ja_submit.followup.send.await_args.args[0])

        t1 = self.store.get_active_user_ticket("1001", str(self.requester_a.id))
        t1_ch = self.guild.get_channel(int(t1.channel_id))
        ctrl_msg = await t1_ch.fetch_message(int(t1.control_message_id))
        self.assertIn("Ticket #0001", ctrl_msg.embeds[0].title)

        # Staff claims ticket before restart
        claim_en = _make_component_inter(
            guild=self.guild,
            channel=t1_ch,
            message=ctrl_msg,
            author=self.staff_1,
            custom_id=f"sudo_tkt:claim:1001:{t1.id}",
            locale=disnake.Locale.en_US,
        )
        await self.cog.handle_ticket_button_click(claim_en)
        self.assertIn("You have claimed ticket", claim_en.followup.send.await_args.args[0])

        # 2. Simulate Bot restart: create brand-new TicketStore + Ticket Cog + PortalSync connected to same Supabase!
        restarted_store = TicketStore(supabase_client=SupabaseWelcomeClient(self.sb_url, self.sb_key))
        restarted_store.hydrate_from_supabase()
        restarted_cog = Ticket(self.bot, store=restarted_store)
        self.bot.add_cog(restarted_cog)

        # `/my_ticket` with unsupported Korean locale (`ko`) falls back to `zh-TW` and shows surviving Claimed ticket!
        ko_my_ticket = _make_component_inter(
            guild=self.guild,
            channel=self.panel_ch,
            message=None,
            author=self.requester_a,
            custom_id="",
            locale=disnake.Locale.ko,
        )
        await restarted_cog.my_ticket.callback(restarted_cog, ko_my_ticket)
        ko_reply = ko_my_ticket.response.send_message.await_args.args[0]
        self.assertIn("您目前的未結案工單", ko_reply)
        self.assertIn("#0001", ko_reply)

        # Existing panel message from BEFORE restart still opens ticket #0002 for Bob!
        bob_en_submit = _make_modal_inter(
            guild=self.guild,
            author=self.bystander_b,
            custom_id=f"sudo_tkt:modal:1001:billing:{panel_msg.id}",
            issue_text="Post-restart ticket creation",
            locale=disnake.Locale.en_US,
        )
        await restarted_cog.handle_ticket_modal_submit(bob_en_submit)
        t2 = restarted_store.get_active_user_ticket("1001", str(self.bystander_b.id))
        self.assertIsNotNone(t2)
        self.assertEqual(t2.ticket_number, 2)

        # 3. Manually delete Bob's ticket #0002 channel in Discord -> presence sync marks `channel_exists = False`
        self.guild.text_channels = [c for c in self.guild.text_channels if c.id != int(t2.channel_id)]
        portal_sync = PortalSync(self.bot, ticket_store=restarted_store)
        sync_payload = portal_sync.build_sync_payload()
        live_ids = sync_payload["guilds"][0]["liveChannelIds"]
        restarted_store.sync_channel_presence("1001", live_ids)
        t2_after_del = restarted_store.get_ticket("1001", t2.id)
        self.assertFalse(t2_after_del.channel_exists)


if __name__ == "__main__":
    unittest.main()
