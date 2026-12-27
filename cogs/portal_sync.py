import asyncio
import logging
import os
from typing import Any, Dict, List, Optional, Tuple
import aiohttp
import disnake
from disnake.ext import commands, tasks
from core.any import CogExtension
from cogs.ticket import Ticket
from util.msg_manage_store import MsgManageStore, get_msg_manage_store
from util.ticket_store import TicketStore, get_ticket_store
from util.welcome_store import DEFAULT_WELCOME_MESSAGE, WelcomeStore, get_welcome_store


class PortalSync(CogExtension):
    """
    Synchronizes Bot connection status, joined guilds, text/sendable channels,
    versioned welcome & leave settings, and message-log settings with the C# SuDo_bot Web Portal.
    """

    def __init__(
        self,
        bot,
        store: Optional[WelcomeStore] = None,
        portal_api_url: Optional[str] = None,
        shared_secret: Optional[str] = None,
        msg_store: Optional[MsgManageStore] = None,
        ticket_store: Optional[TicketStore] = None,
    ):
        super().__init__(bot)
        self._custom_store = store
        self._custom_msg_store = msg_store
        self._custom_ticket_store = ticket_store
        self._portal_api_url = (
            portal_api_url if portal_api_url is not None else os.getenv("PORTAL_API_URL", "")
        ).strip().rstrip("/")
        self._shared_secret = (
            shared_secret if shared_secret is not None else os.getenv("PORTAL_SHARED_SECRET", "")
        ).strip()

        interval_raw = os.getenv("PORTAL_SYNC_INTERVAL_SECONDS", "5").strip()
        try:
            interval = max(2.0, float(interval_raw))
        except ValueError:
            interval = 5.0

        self.sync_loop.change_interval(seconds=interval)
        self._session: Optional[aiohttp.ClientSession] = None

    @property
    def store(self) -> WelcomeStore:
        return self._custom_store or get_welcome_store()

    @property
    def msg_store(self) -> MsgManageStore:
        return self._custom_msg_store or get_msg_manage_store()

    @property
    def ticket_store(self) -> TicketStore:
        return self._custom_ticket_store or get_ticket_store()

    @property
    def is_configured(self) -> bool:
        return bool(self._portal_api_url and self._shared_secret)

    async def _hydrate_ticket_settings(self):
        # Ticket storage outages must not prevent welcome and message-log sync from starting.
        try:
            await asyncio.to_thread(self.ticket_store.hydrate_from_supabase)
        except (RuntimeError, OSError, ValueError, asyncio.TimeoutError) as exc:
            logging.getLogger(__name__).warning("Ticket settings refresh failed (%s)", type(exc).__name__)

    @commands.Cog.listener()
    async def on_ready(self):
        await asyncio.gather(
            asyncio.to_thread(self.store.hydrate_from_supabase),
            asyncio.to_thread(self.msg_store.hydrate_from_supabase),
            self._hydrate_ticket_settings(),
        )
        if self.is_configured and not self.sync_loop.is_running():
            self.sync_loop.start()

    def cog_unload(self):
        if self.sync_loop.is_running():
            self.sync_loop.cancel()
        if self._session and not self._session.closed:
            self.bot.loop.create_task(self._close_after_final_report())

    async def _close_after_final_report(self):
        try:
            if self.is_configured:
                await self.sync_once(override_connected=False)
        except Exception:
            pass
        finally:
            if self._session and not self._session.closed:
                await self._session.close()

    async def _get_session(self) -> aiohttp.ClientSession:
        if self._session is None or self._session.closed:
            timeout = aiohttp.ClientTimeout(total=8)
            self._session = aiohttp.ClientSession(timeout=timeout)
        return self._session

    @tasks.loop(seconds=5.0)
    async def sync_loop(self):
        if not self.is_configured:
            return
        try:
            await self.sync_once()
        except Exception:
            # Transient portal unavailability must never crash the Discord Bot event loop
            pass

    async def sync_once(self, override_connected: Optional[bool] = None) -> List[Dict[str, Any]]:
        if not self.is_configured:
            return []

        sync_started_seq = self.store.get_mutation_seq()
        msg_sync_started_seq = self.msg_store.get_mutation_seq()
        payload = self.build_sync_payload(override_connected=override_connected)
        session = await self._get_session()
        headers = {
            "X-Bot-Shared-Secret": self._shared_secret,
            "Content-Type": "application/json",
            "Accept": "application/json",
        }

        try:
            async with session.post(f"{self._portal_api_url}/internal/bot/sync", json=payload, headers=headers) as resp:
                if resp.status != 200:
                    await self._fallback_hydrate_from_supabase_if_configured()
                    return []
                body = await resp.json()
        except Exception:
            await self._fallback_hydrate_from_supabase_if_configured()
            raise

        authoritative = body.get("authoritativeApplied") or []
        if authoritative:
            self.store.reconcile_authoritative_applied(authoritative, read_started_seq=sync_started_seq)

        authoritative_leave = body.get("authoritativeLeave") or []
        if authoritative_leave:
            self.store.reconcile_authoritative_leave(authoritative_leave, read_started_seq=sync_started_seq)

        authoritative_msg = body.get("authoritativeMessageLogs") or []
        if authoritative_msg:
            self.msg_store.reconcile_authoritative_applied(authoritative_msg, read_started_seq=msg_sync_started_seq)

        results: List[Dict[str, Any]] = []

        for directive in body.get("pendingDirectives") or []:
            ack_payload = self.validate_welcome_directive(directive)
            ack_started_seq = self.store.get_mutation_seq()
            ack_accepted = await self._post_ack(session, headers, ack_payload)
            if ack_payload["success"] and ack_accepted:
                self._commit_confirmed_welcome_directive(directive, ack_started_seq=ack_started_seq)
            result_entry = dict(ack_payload)
            result_entry["accepted"] = ack_accepted
            results.append(result_entry)

        for leave_dir in body.get("pendingLeaveDirectives") or []:
            ack_payload = self.validate_leave_directive(leave_dir)
            ack_started_seq = self.store.get_mutation_seq()
            ack_accepted = await self._post_ack(session, headers, ack_payload)
            if ack_payload["success"] and ack_accepted:
                self._commit_confirmed_leave_directive(leave_dir, ack_started_seq=ack_started_seq)
            result_entry = dict(ack_payload)
            result_entry["accepted"] = ack_accepted
            results.append(result_entry)

        for msg_dir in body.get("pendingMessageLogDirectives") or []:
            ack_payload = self.validate_message_log_directive(msg_dir)
            ack_started_seq = self.msg_store.get_mutation_seq()
            ack_accepted = await self._post_ack(session, headers, ack_payload)
            if ack_payload["success"] and ack_accepted:
                self._commit_confirmed_message_log_directive(msg_dir, ack_started_seq=ack_started_seq)
            result_entry = dict(ack_payload)
            result_entry["accepted"] = ack_accepted
            results.append(result_entry)

        pending_ticket_panels = body.get("pendingTicketPanelDirectives") or []
        if pending_ticket_panels:
            ticket_cog = self.bot.get_cog("Ticket") if hasattr(self.bot, "get_cog") else None
            if not isinstance(ticket_cog, Ticket):
                ticket_cog = Ticket(self.bot, store=self.ticket_store)
            for panel_dir in pending_ticket_panels:
                ack_payload = await ticket_cog.execute_panel_publish_directive(panel_dir)
                if ack_payload.get("retry"):
                    continue
                ack_accepted = await self._post_ack(session, headers, ack_payload)
                if ack_accepted:
                    gid = str(panel_dir.get("guildId") or "").strip()
                    if gid:
                        if self.ticket_store.supabase_client.is_configured:
                            await asyncio.to_thread(self.ticket_store.get_guild_settings, gid, force_refresh=True)
                        else:
                            self.ticket_store.invalidate_cached_settings(gid)
                result_entry = dict(ack_payload)
                result_entry["accepted"] = ack_accepted
                results.append(result_entry)

        return results

    async def _post_ack(
        self,
        session: aiohttp.ClientSession,
        headers: Dict[str, str],
        ack_payload: Dict[str, Any],
    ) -> bool:
        """
        Sends `/internal/bot/ack` to the Portal and returns `True` ONLY when the database atomically
        accepted the confirmation (`HTTP 200` with `{"updated": true}`). Any HTTP failure, timeout,
        lost response, or superseded-version rejection (`updated: false`) returns `False` so the Bot
        never switches its live event handling away from the previously active configuration prematurely.
        """
        try:
            async with session.post(f"{self._portal_api_url}/internal/bot/ack", json=ack_payload, headers=headers) as resp:
                if resp.status != 200:
                    return False
                body = await resp.json()
                return bool(isinstance(body, dict) and body.get("updated") is True)
        except Exception:
            return False

    async def _fallback_hydrate_from_supabase_if_configured(self) -> None:
        tasks_to_run = []
        if self.store.supabase_client.is_configured:
            tasks_to_run.append(asyncio.to_thread(self.store.hydrate_from_supabase))
        if self.msg_store.supabase_client.is_configured:
            tasks_to_run.append(asyncio.to_thread(self.msg_store.hydrate_from_supabase))
        if self.ticket_store.supabase_client.is_configured:
            tasks_to_run.append(self._hydrate_ticket_settings())
        if tasks_to_run:
            await asyncio.gather(*tasks_to_run, return_exceptions=True)

    def build_sync_payload(self, override_connected: Optional[bool] = None) -> Dict[str, Any]:
        is_connected = (
            override_connected
            if override_connected is not None
            else bool(self.bot.is_ready() and not self.bot.is_closed())
        )
        bot_tag = str(self.bot.user) if getattr(self.bot, "user", None) else None

        guilds_payload: List[Dict[str, Any]] = []
        for guild in getattr(self.bot, "guilds", []):
            me = getattr(guild, "me", None)
            if me is None and getattr(self.bot, "user", None) is not None and hasattr(guild, "get_member"):
                me = guild.get_member(self.bot.user.id)

            channels_payload: List[Dict[str, Any]] = []
            for ch in getattr(guild, "text_channels", []):
                can_send = self._can_bot_send_in_channel(ch, me)
                channels_payload.append(
                    {
                        "id": str(ch.id),
                        "name": ch.name,
                        "canSendWelcomeMessage": can_send,
                    }
                )

            categories_payload: List[Dict[str, Any]] = []
            for cat in getattr(guild, "categories", []) or []:
                can_manage_cat = True
                if me is not None and hasattr(cat, "permissions_for"):
                    c_perms = cat.permissions_for(me)
                    can_manage_cat = bool(
                        getattr(c_perms, "view_channel", True) and getattr(c_perms, "manage_channels", True)
                    )
                categories_payload.append(
                    {
                        "id": str(cat.id),
                        "name": getattr(cat, "name", str(cat.id)),
                        "canManageCategory": can_manage_cat,
                    }
                )

            roles_payload: List[Dict[str, Any]] = []
            for role in getattr(guild, "roles", []) or []:
                if str(getattr(role, "id", "")) == str(guild.id):
                    continue
                is_bot_role = bool(getattr(role, "is_bot_managed", lambda: False)())
                if is_bot_role:
                    continue
                roles_payload.append(
                    {
                        "id": str(role.id),
                        "name": getattr(role, "name", str(role.id)),
                    }
                )

            bot_perms_payload: Optional[Dict[str, bool]] = None
            if me is not None and hasattr(me, "guild_permissions"):
                gp = me.guild_permissions
                is_adm = bool(getattr(gp, "administrator", False))
                bot_perms_payload = {
                    "canManageChannels": is_adm or bool(getattr(gp, "manage_channels", False)),
                    "canManageRoles": is_adm or bool(getattr(gp, "manage_roles", False)),
                    "canViewChannels": is_adm or bool(getattr(gp, "view_channel", True)),
                    "canSendMessages": is_adm or bool(getattr(gp, "send_messages", True)),
                    "canEmbedLinks": is_adm or bool(getattr(gp, "embed_links", True)),
                }

            all_guild_channels = getattr(guild, "channels", None)
            if all_guild_channels is not None:
                live_channel_ids = [str(c.id) for c in all_guild_channels if getattr(c, "id", None) is not None]
            else:
                live_channel_ids = [c["id"] for c in channels_payload] + [c["id"] for c in categories_payload]

            cfg = self.store.get_guild_config(guild.id)
            active_welcome = None
            if cfg is not None:
                active_welcome = {
                    "enabled": cfg.enabled,
                    "channelId": cfg.channel_id,
                    "removeChannelId": cfg.remove_channel_id,
                    "welcomeMessage": cfg.welcome_message,
                    "appliedVersion": cfg.applied_version,
                    "leaveAppliedVersion": cfg.leave_applied_version,
                    "leaveUpdatedBy": cfg.leave_updated_by,
                }

            msg_cfg = self.msg_store.get_guild_config(guild.id)
            active_msg_log = None
            if msg_cfg is not None:
                active_msg_log = {
                    "editChannelId": msg_cfg.edit_channel_id,
                    "deleteChannelId": msg_cfg.delete_channel_id,
                    "ignoredChannelIds": list(msg_cfg.ignored_channel_ids),
                    "appliedVersion": msg_cfg.applied_version,
                    "updatedBy": msg_cfg.updated_by,
                }

            member_count = getattr(guild, "member_count", None)
            if member_count is None:
                member_count = len(getattr(guild, "members", []))

            guilds_payload.append(
                {
                    "id": str(guild.id),
                    "name": guild.name,
                    "memberCount": int(member_count or 0),
                    "channels": channels_payload,
                    "categories": categories_payload,
                    "roles": roles_payload,
                    "botPermissions": bot_perms_payload,
                    "liveChannelIds": live_channel_ids,
                    "activeWelcome": active_welcome,
                    "activeMessageLog": active_msg_log,
                }
            )

        return {
            "isConnected": is_connected,
            "botTag": bot_tag,
            "guilds": guilds_payload,
        }

    def validate_welcome_directive(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        enabled = bool(directive.get("enabled", False))
        channel_id_str = str(directive.get("channelId", "") or "").strip()
        welcome_message = str(directive.get("welcomeMessage", "") or "")

        ok, error_reason = self._validate_directive_against_bot(
            guild_id_str=guild_id_str,
            enabled=enabled,
            channel_id_str=channel_id_str,
            welcome_message=welcome_message,
        )
        return {
            "kind": "welcome",
            "guildId": guild_id_str,
            "version": version,
            "success": ok,
            "reason": None if ok else error_reason,
        }

    def _commit_confirmed_welcome_directive(
        self,
        directive: Dict[str, Any],
        ack_started_seq: Optional[int] = None,
    ) -> None:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        enabled = bool(directive.get("enabled", False))
        channel_id_str = str(directive.get("channelId", "") or "").strip()
        welcome_message = str(directive.get("welcomeMessage", "") or "")
        self.store.apply_portal_directive(
            guild_id=guild_id_str,
            version=version,
            enabled=enabled,
            channel_id=channel_id_str,
            welcome_message=welcome_message if welcome_message.strip() else DEFAULT_WELCOME_MESSAGE,
            ack_started_seq=ack_started_seq,
        )

    def apply_directive_locally(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        ack_payload = self.validate_welcome_directive(directive)
        if not ack_payload["success"]:
            return ack_payload

        try:
            self._commit_confirmed_welcome_directive(directive)
        except Exception as exc:
            return {
                "kind": "welcome",
                "guildId": ack_payload["guildId"],
                "version": ack_payload["version"],
                "success": False,
                "reason": f"Bot 寫入歡迎設定檔失敗：{type(exc).__name__}",
            }

        return ack_payload

    def validate_leave_directive(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        enabled = bool(directive.get("enabled", False))
        channel_id_str = str(directive.get("channelId", "") or "").strip()

        ok, error_reason = self._validate_sendable_channel_directive(
            guild_id_str=guild_id_str,
            enabled=enabled,
            channel_id_str=channel_id_str,
            feature_label="離開通知",
        )
        return {
            "kind": "leave",
            "guildId": guild_id_str,
            "version": version,
            "success": ok,
            "reason": None if ok else error_reason,
        }

    def _commit_confirmed_leave_directive(
        self,
        directive: Dict[str, Any],
        ack_started_seq: Optional[int] = None,
    ) -> None:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        enabled = bool(directive.get("enabled", False))
        channel_id_str = str(directive.get("channelId", "") or "").strip()
        self.store.apply_portal_leave_directive(
            guild_id=guild_id_str,
            version=version,
            enabled=enabled,
            channel_id=channel_id_str,
            ack_started_seq=ack_started_seq,
        )

    def apply_leave_directive_locally(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        ack_payload = self.validate_leave_directive(directive)
        if not ack_payload["success"]:
            return ack_payload

        try:
            self._commit_confirmed_leave_directive(directive)
        except Exception as exc:
            return {
                "kind": "leave",
                "guildId": ack_payload["guildId"],
                "version": ack_payload["version"],
                "success": False,
                "reason": f"Bot 寫入離開通知設定檔失敗：{type(exc).__name__}",
            }

        return ack_payload

    def validate_message_log_directive(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        edit_ch = str(directive.get("editChannelId", "") or "").strip()
        del_ch = str(directive.get("deleteChannelId", "") or "").strip()
        raw_ignored = directive.get("ignoredChannelIds") or []
        ignored_list = [str(x or "").strip() for x in raw_ignored if str(x or "").strip()]

        ok, error_reason = self._validate_message_log_directive(
            guild_id_str=guild_id_str,
            edit_channel_id=edit_ch,
            delete_channel_id=del_ch,
            ignored_channel_ids=ignored_list,
        )
        return {
            "kind": "message_logs",
            "guildId": guild_id_str,
            "version": version,
            "success": ok,
            "reason": None if ok else error_reason,
        }

    def _commit_confirmed_message_log_directive(
        self,
        directive: Dict[str, Any],
        ack_started_seq: Optional[int] = None,
    ) -> None:
        guild_id_str = str(directive.get("guildId", "")).strip()
        version = int(directive.get("version", 0))
        edit_ch = str(directive.get("editChannelId", "") or "").strip()
        del_ch = str(directive.get("deleteChannelId", "") or "").strip()
        raw_ignored = directive.get("ignoredChannelIds") or []
        ignored_list = [str(x or "").strip() for x in raw_ignored if str(x or "").strip()]
        self.msg_store.apply_portal_directive(
            guild_id=guild_id_str,
            version=version,
            edit_channel_id=edit_ch,
            delete_channel_id=del_ch,
            ignored_channel_ids=ignored_list,
            ack_started_seq=ack_started_seq,
        )

    def apply_message_log_directive_locally(self, directive: Dict[str, Any]) -> Dict[str, Any]:
        ack_payload = self.validate_message_log_directive(directive)
        if not ack_payload["success"]:
            return ack_payload

        try:
            self._commit_confirmed_message_log_directive(directive)
        except Exception as exc:
            return {
                "kind": "message_logs",
                "guildId": ack_payload["guildId"],
                "version": ack_payload["version"],
                "success": False,
                "reason": f"Bot 寫入訊息紀錄設定檔失敗：{type(exc).__name__}",
            }

        return ack_payload

    def _validate_sendable_channel_directive(
        self,
        guild_id_str: str,
        enabled: bool,
        channel_id_str: str,
        feature_label: str,
    ) -> Tuple[bool, Optional[str]]:
        if not guild_id_str.isdigit():
            return False, "無效的目標伺服器 ID。"

        guild = self.bot.get_guild(int(guild_id_str))
        if guild is None:
            return False, "Bot 目前不在目標伺服器中，無法套用設定。"

        if not enabled:
            return True, None

        if not channel_id_str.isdigit():
            return False, f"無效的{feature_label}頻道 ID。"

        channel = guild.get_channel(int(channel_id_str))
        if channel is None:
            return False, f"目標伺服器中找不到頻道 ID {channel_id_str}（可能已被刪除）。"

        text_channels = list(getattr(guild, "text_channels", []))
        if channel not in text_channels and not isinstance(channel, disnake.TextChannel):
            return False, f"頻道 #{getattr(channel, 'name', channel_id_str)} 不是文字頻道。"

        me = getattr(guild, "me", None)
        if me is None and getattr(self.bot, "user", None) is not None and hasattr(guild, "get_member"):
            me = guild.get_member(self.bot.user.id)

        if not self._can_bot_send_in_channel(channel, me):
            return False, f"Bot 在頻道 #{getattr(channel, 'name', channel_id_str)} ({channel_id_str}) 缺少檢視或發送訊息權限。"

        return True, None

    def _validate_message_log_directive(
        self,
        guild_id_str: str,
        edit_channel_id: str,
        delete_channel_id: str,
        ignored_channel_ids: List[str],
    ) -> Tuple[bool, Optional[str]]:
        if not guild_id_str.isdigit():
            return False, "無效的目標伺服器 ID。"

        guild = self.bot.get_guild(int(guild_id_str))
        if guild is None:
            return False, "Bot 目前不在目標伺服器中，無法套用設定。"

        if edit_channel_id:
            ok, reason = self._validate_sendable_channel_directive(
                guild_id_str,
                enabled=True,
                channel_id_str=edit_channel_id,
                feature_label="編輯紀錄",
            )
            if not ok:
                return False, reason

        if delete_channel_id:
            ok, reason = self._validate_sendable_channel_directive(
                guild_id_str,
                enabled=True,
                channel_id_str=delete_channel_id,
                feature_label="刪除紀錄",
            )
            if not ok:
                return False, reason

        text_channels = list(getattr(guild, "text_channels", []))
        for ign_id in ignored_channel_ids:
            if not ign_id.isdigit():
                return False, f"排除清單包含無效的頻道 ID：{ign_id}"
            ch = guild.get_channel(int(ign_id))
            if ch is None or (ch not in text_channels and not isinstance(ch, disnake.TextChannel)):
                return False, f"排除頻道 ID {ign_id} 不屬於此伺服器或已被刪除。"

        return True, None

    def _validate_directive_against_bot(
        self,
        guild_id_str: str,
        enabled: bool,
        channel_id_str: str,
        welcome_message: str,
    ) -> Tuple[bool, Optional[str]]:
        if not guild_id_str.isdigit():
            return False, "無效的目標伺服器 ID。"

        guild = self.bot.get_guild(int(guild_id_str))
        if guild is None:
            return False, "Bot 目前不在目標伺服器中，無法套用設定。"

        if not enabled:
            if len(welcome_message.strip()) > 2000:
                return False, "歡迎訊息超過 2000 字元上限。"
            return True, None

        trimmed_msg = welcome_message.strip()
        if not trimmed_msg:
            return False, "啟用歡迎訊息時，訊息內容不可為空白。"
        if len(trimmed_msg) > 2000:
            return False, "歡迎訊息超過 2000 字元上限。"

        return self._validate_sendable_channel_directive(
            guild_id_str=guild_id_str,
            enabled=True,
            channel_id_str=channel_id_str,
            feature_label="歡迎",
        )

    @staticmethod
    def _can_bot_send_in_channel(channel: Any, me: Any) -> bool:
        if me is None or not hasattr(channel, "permissions_for"):
            return False
        perms = channel.permissions_for(me)
        return bool(getattr(perms, "view_channel", False) and getattr(perms, "send_messages", False))


def setup(bot):
    bot.add_cog(PortalSync(bot))
