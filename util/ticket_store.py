from dataclasses import dataclass, field
from datetime import datetime, timezone
import threading
from typing import Any, Dict, List, Optional
from util.supabase_welcome import SupabaseWelcomeClient

ACTIVE_TICKET_STATUSES = ("Creating", "Open", "Claimed", "Archiving", "ArchiveFailed")


@dataclass
class TicketCategoryConfig:
    category_id: str
    name: str
    description: str = ""
    enabled: bool = True
    sort_order: int = 1

    def to_dict(self) -> Dict[str, Any]:
        return {
            "categoryId": self.category_id,
            "name": self.name,
            "description": self.description,
            "enabled": self.enabled,
            "sortOrder": self.sort_order,
        }


@dataclass
class GuildTicketSettings:
    guild_id: str
    panel_locale: str = "zh-TW"
    panel_title: str = ""
    panel_description: str = ""
    panel_channel_id: str = ""
    open_category_id: str = ""
    archive_category_id: str = ""
    support_role_ids: List[str] = field(default_factory=list)
    categories: List[TicketCategoryConfig] = field(default_factory=list)
    settings_version: int = 1
    publish_version: Optional[int] = None
    publish_status: Optional[str] = None
    publish_failure_reason: Optional[str] = None
    published_channel_id: str = ""
    published_message_id: str = ""
    published_version: Optional[int] = None
    next_ticket_number: int = 1


@dataclass
class TicketRecord:
    id: int
    guild_id: str
    ticket_number: int
    requester_user_id: str
    requester_display_name: str
    category_id: str
    category_name: str
    status: str
    channel_id: str = ""
    control_message_id: str = ""
    channel_exists: bool = True
    claimed_by_user_id: Optional[str] = None
    claimed_by_display_name: Optional[str] = None
    claimed_at: Optional[str] = None
    claim_synced: bool = False
    archive_actor_id: Optional[str] = None
    closed_by_user_id: Optional[str] = None
    closed_by_display_name: Optional[str] = None
    closed_at: Optional[str] = None
    last_error: Optional[str] = None
    created_at: str = ""
    updated_at: str = ""


def _parse_categories(raw_cats: Any) -> List[TicketCategoryConfig]:
    if not isinstance(raw_cats, list):
        return []
    items: List[TicketCategoryConfig] = []
    seen = set()
    for idx, elem in enumerate(raw_cats, 1):
        if not isinstance(elem, dict):
            continue
        cid = str(elem.get("category_id") or elem.get("categoryId") or "").strip()
        name = str(elem.get("name") or "").strip()
        if not cid or not name or cid in seen:
            continue
        seen.add(cid)
        desc = str(elem.get("description") or "").strip()[:100]
        enabled = bool(elem.get("enabled", True))
        try:
            sort_ord = int(elem.get("sort_order") or elem.get("sortOrder") or idx)
        except Exception:
            sort_ord = idx
        items.append(
            TicketCategoryConfig(
                category_id=cid[:64],
                name=name[:80],
                description=desc,
                enabled=enabled,
                sort_order=sort_ord,
            )
        )
    items.sort(key=lambda c: c.sort_order)
    return items


def _parse_settings_row(row: Dict[str, Any]) -> GuildTicketSettings:
    raw_roles = row.get("support_role_ids")
    roles: List[str] = []
    if isinstance(raw_roles, list):
        seen_r = set()
        for r in raw_roles:
            val = str(r or "").strip()
            if val and val not in seen_r:
                seen_r.add(val)
                roles.append(val)
    loc = str(row.get("panel_locale") or "zh-TW").strip()
    if loc not in ("zh-TW", "en-US", "ja"):
        loc = "zh-TW"
    return GuildTicketSettings(
        guild_id=str(row.get("guild_id") or "").strip(),
        panel_locale=loc,
        panel_title=str(row.get("panel_title") or "").strip(),
        panel_description=str(row.get("panel_description") or "").strip(),
        panel_channel_id=str(row.get("panel_channel_id") or "").strip(),
        open_category_id=str(row.get("open_category_id") or "").strip(),
        archive_category_id=str(row.get("archive_category_id") or "").strip(),
        support_role_ids=roles,
        categories=_parse_categories(row.get("categories")),
        settings_version=int(row.get("settings_version") or 1),
        publish_version=int(row["publish_version"]) if row.get("publish_version") is not None else None,
        publish_status=str(row["publish_status"]) if row.get("publish_status") is not None else None,
        publish_failure_reason=str(row["publish_failure_reason"]) if row.get("publish_failure_reason") else None,
        published_channel_id=str(row.get("published_channel_id") or "").strip(),
        published_message_id=str(row.get("published_message_id") or "").strip(),
        published_version=int(row["published_version"]) if row.get("published_version") is not None else None,
        next_ticket_number=int(row.get("next_ticket_number") or 1),
    )


def _parse_ticket_row(row: Dict[str, Any]) -> TicketRecord:
    return TicketRecord(
        id=int(row.get("id") or 0),
        guild_id=str(row.get("guild_id") or "").strip(),
        ticket_number=int(row.get("ticket_number") or 1),
        requester_user_id=str(row.get("requester_user_id") or "").strip(),
        requester_display_name=str(row.get("requester_display_name") or "").strip(),
        category_id=str(row.get("category_id") or "").strip(),
        category_name=str(row.get("category_name") or "").strip(),
        status=str(row.get("status") or "Open").strip(),
        channel_id=str(row.get("channel_id") or "").strip(),
        control_message_id=str(row.get("control_message_id") or "").strip(),
        channel_exists=bool(row.get("channel_exists", True)),
        claimed_by_user_id=str(row["claimed_by_user_id"]).strip() if row.get("claimed_by_user_id") else None,
        claimed_by_display_name=(
            str(row["claimed_by_display_name"]).strip() if row.get("claimed_by_display_name") else None
        ),
        claimed_at=str(row["claimed_at"]) if row.get("claimed_at") else None,
        claim_synced=bool(row.get("claim_synced")),
        archive_actor_id=row.get("archive_actor_id"),
        closed_by_user_id=str(row["closed_by_user_id"]).strip() if row.get("closed_by_user_id") else None,
        closed_by_display_name=(
            str(row["closed_by_display_name"]).strip() if row.get("closed_by_display_name") else None
        ),
        closed_at=str(row["closed_at"]) if row.get("closed_at") else None,
        last_error=str(row["last_error"]) if row.get("last_error") else None,
        created_at=str(row.get("created_at") or ""),
        updated_at=str(row.get("updated_at") or ""),
    )


class TicketStore:
    """
    Shared Ticket Center persistence store.
    - When `SupabaseWelcomeClient` is configured, all settings reads and ticket mutations run
      directly against Supabase PostgreSQL atomic RPCs (`005_ticket_center_mvp.sql`), ensuring
      restart durability, cross-guild isolation, single-active-ticket uniqueness, and single-winner
      concurrent claim control.
    - Also provides an in-memory atomic fallback with identical lock & state-machine invariants
      for isolated offline tests where Supabase is not configured.
    """

    def __init__(self, supabase_client: Optional[SupabaseWelcomeClient] = None):
        self._lock = threading.RLock()
        self._supabase = supabase_client if supabase_client is not None else SupabaseWelcomeClient()
        self._cached_settings: Dict[str, GuildTicketSettings] = {}
        self._mem_tickets: Dict[int, TicketRecord] = {}
        self._mem_next_id = 1
        self._mem_audits: List[Dict[str, Any]] = []

    @property
    def supabase_client(self) -> SupabaseWelcomeClient:
        return self._supabase

    def hydrate_from_supabase(self) -> None:
        if not self._supabase.is_configured:
            return
        rows = self._supabase.fetch_all_ticket_settings_rows()
        parsed = {}
        for row in rows:
            s = _parse_settings_row(row)
            if s.guild_id:
                parsed[s.guild_id] = s
        with self._lock:
            self._cached_settings = parsed

    def get_guild_settings(self, guild_id: int | str, *, force_refresh: bool = False) -> Optional[GuildTicketSettings]:
        gid = str(guild_id).strip()
        if self._supabase.is_configured:
            if not force_refresh:
                with self._lock:
                    cached = self._cached_settings.get(gid)
                if cached is not None:
                    return cached
            row = self._supabase.fetch_ticket_settings_row(gid)
            if row is None:
                with self._lock:
                    self._cached_settings.pop(gid, None)
                return None
            parsed = _parse_settings_row(row)
            with self._lock:
                self._cached_settings[gid] = parsed
            return parsed

        with self._lock:
            return self._cached_settings.get(gid)

    def update_cached_settings(self, settings: GuildTicketSettings) -> None:
        with self._lock:
            self._cached_settings[settings.guild_id] = settings

    def invalidate_cached_settings(self, guild_id: int | str) -> None:
        with self._lock:
            self._cached_settings.pop(str(guild_id).strip(), None)

    def save_guild_settings(
        self,
        guild_id: int | str,
        panel_locale: str,
        panel_title: str,
        panel_description: str,
        panel_channel_id: str,
        open_category_id: str,
        archive_category_id: str,
        support_role_ids: List[str],
        categories: List[TicketCategoryConfig],
        updated_by: str = "",
    ) -> GuildTicketSettings:
        gid = str(guild_id).strip()
        loc = panel_locale if panel_locale in ("zh-TW", "en-US", "ja") else "zh-TW"
        cats_payload = [
            {
                "category_id": c.category_id,
                "name": c.name,
                "description": c.description,
                "enabled": bool(c.enabled),
                "sort_order": idx,
            }
            for idx, c in enumerate(categories, 1)
        ]
        if self._supabase.is_configured:
            row = self._supabase.invoke_ticket_rpc_json(
                "save_guild_ticket_settings",
                {
                    "p_guild_id": gid,
                    "p_panel_locale": loc,
                    "p_panel_title": str(panel_title or "").strip()[:120],
                    "p_panel_description": str(panel_description or "").strip()[:2000],
                    "p_panel_channel_id": str(panel_channel_id or "").strip(),
                    "p_open_category_id": str(open_category_id or "").strip(),
                    "p_archive_category_id": str(archive_category_id or "").strip(),
                    "p_support_role_ids": [str(r).strip() for r in (support_role_ids or []) if str(r).strip()],
                    "p_categories": cats_payload,
                    "p_updated_by": str(updated_by or "").strip(),
                },
            )
            parsed = _parse_settings_row(row)
            self.update_cached_settings(parsed)
            return parsed

        with self._lock:
            existing = self._cached_settings.get(gid)
            next_ver = (existing.settings_version + 1) if existing is not None else 1
            updated = GuildTicketSettings(
                guild_id=gid,
                panel_locale=loc,
                panel_title=str(panel_title or "").strip()[:120],
                panel_description=str(panel_description or "").strip()[:2000],
                panel_channel_id=str(panel_channel_id or "").strip(),
                open_category_id=str(open_category_id or "").strip(),
                archive_category_id=str(archive_category_id or "").strip(),
                support_role_ids=[str(r).strip() for r in (support_role_ids or []) if str(r).strip()],
                categories=_parse_categories(cats_payload),
                settings_version=next_ver,
                publish_version=existing.publish_version if existing else None,
                publish_status=existing.publish_status if existing else None,
                publish_failure_reason=existing.publish_failure_reason if existing else None,
                published_channel_id=existing.published_channel_id if existing else "",
                published_message_id=existing.published_message_id if existing else "",
                published_version=existing.published_version if existing else None,
                next_ticket_number=existing.next_ticket_number if existing else 1,
            )
            self._cached_settings[gid] = updated
            return updated

    def request_panel_publish(self, guild_id: int | str, requested_by: str = "") -> GuildTicketSettings:
        gid = str(guild_id).strip()
        if self._supabase.is_configured:
            row = self._supabase.invoke_ticket_rpc_json(
                "request_ticket_panel_publish",
                {
                    "p_guild_id": gid,
                    "p_requested_by": str(requested_by or "").strip(),
                },
            )
            parsed = _parse_settings_row(row)
            self.update_cached_settings(parsed)
            return parsed

        with self._lock:
            existing = self._cached_settings.get(gid)
            if existing is None:
                raise RuntimeError(f"Ticket settings not configured for guild {gid}")
            pver = max(1, int(existing.publish_version or 0) + 1, int(existing.published_version or 0) + 1)
            existing.publish_version = pver
            existing.publish_status = "Pending"
            existing.publish_failure_reason = None
            return existing

    def ack_panel_publish(
        self,
        guild_id: int | str,
        publish_version: int,
        success: bool,
        channel_id: str = "",
        message_id: str = "",
        reason: Optional[str] = None,
    ) -> bool:
        gid = str(guild_id).strip()
        pver = int(publish_version)
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "ack_ticket_panel_publish",
                {
                    "p_guild_id": gid,
                    "p_publish_version": pver,
                    "p_success": bool(success),
                    "p_channel_id": str(channel_id or "").strip(),
                    "p_message_id": str(message_id or "").strip(),
                    "p_reason": reason,
                },
            )
            accepted = bool(res.get("result") is True)
            if accepted:
                self.get_guild_settings(gid, force_refresh=True)
            return accepted

        with self._lock:
            existing = self._cached_settings.get(gid)
            if existing is None or existing.publish_version != pver or existing.publish_status != "Pending":
                return False
            if success:
                existing.publish_status = "Published"
                existing.publish_failure_reason = None
                existing.published_channel_id = str(channel_id or "").strip()
                existing.published_message_id = str(message_id or "").strip()
                existing.published_version = pver
            else:
                existing.publish_status = "Failed"
                existing.publish_failure_reason = str(reason or "Bot 發布工單面板時回報未知錯誤").strip()
            return True

    def get_active_user_ticket(self, guild_id: int | str, user_id: int | str) -> Optional[TicketRecord]:
        gid = str(guild_id).strip()
        uid = str(user_id).strip()
        if self._supabase.is_configured:
            row = self._supabase.fetch_active_user_ticket(gid, uid)
            return _parse_ticket_row(row) if row else None

        with self._lock:
            matches = [
                t
                for t in self._mem_tickets.values()
                if t.guild_id == gid and t.requester_user_id == uid and t.status in ACTIVE_TICKET_STATUSES
            ]
            matches.sort(key=lambda x: x.id, reverse=True)
            return matches[0] if matches else None

    def get_ticket_by_id(self, guild_id: int | str, ticket_id: int) -> Optional[TicketRecord]:
        gid = str(guild_id).strip()
        tid = int(ticket_id)
        if self._supabase.is_configured:
            row = self._supabase.fetch_guild_ticket_by_id(gid, tid)
            return _parse_ticket_row(row) if row else None

        with self._lock:
            rec = self._mem_tickets.get(tid)
            if rec is None or rec.guild_id != gid:
                return None
            return rec

    def get_ticket(self, guild_id: int | str, ticket_id: int) -> Optional[TicketRecord]:
        return self.get_ticket_by_id(guild_id, ticket_id)

    def list_guild_tickets(self, guild_id: int | str, statuses: Optional[List[str]] = None) -> List[TicketRecord]:
        gid = str(guild_id).strip()
        if self._supabase.is_configured:
            rows = self._supabase.fetch_guild_tickets(gid, statuses=statuses)
            return [_parse_ticket_row(r) for r in rows]

        with self._lock:
            allowed = set(statuses) if statuses else None
            items = [
                t
                for t in self._mem_tickets.values()
                if t.guild_id == gid and (allowed is None or t.status in allowed)
            ]
            items.sort(key=lambda x: x.ticket_number, reverse=True)
            return items

    def begin_ticket_creation(
        self,
        guild_id: int | str,
        requester_user_id: int | str,
        requester_display_name: str,
        category_id: str,
    ) -> tuple[str, Optional[TicketRecord]]:
        gid = str(guild_id).strip()
        uid = str(requester_user_id).strip()
        cid = str(category_id).strip()
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "begin_guild_ticket_creation",
                {
                    "p_guild_id": gid,
                    "p_requester_user_id": uid,
                    "p_requester_display_name": str(requester_display_name or "").strip()[:80],
                    "p_category_id": cid,
                },
            )
            outcome = str(res.get("outcome") or "failed")
            raw_t = res.get("ticket")
            return outcome, (_parse_ticket_row(raw_t) if isinstance(raw_t, dict) else None)

        with self._lock:
            settings = self._cached_settings.get(gid)
            if settings is None or not settings.published_message_id:
                return "not_configured", None

            for existing in sorted(self._mem_tickets.values(), key=lambda x: x.id, reverse=True):
                if existing.guild_id == gid and existing.requester_user_id == uid and existing.status in ACTIVE_TICKET_STATUSES:
                    if existing.status == "Creating":
                        return "resume_creating", existing
                    return "existing_active", existing

            cat_match = next((c for c in settings.categories if c.category_id == cid and c.enabled), None)
            if cat_match is None:
                return "category_disabled", None

            now_iso = datetime.now(timezone.utc).isoformat()
            tnum = max(1, settings.next_ticket_number)
            settings.next_ticket_number = tnum + 1
            tid = self._mem_next_id
            self._mem_next_id += 1
            rec = TicketRecord(
                id=tid,
                guild_id=gid,
                ticket_number=tnum,
                requester_user_id=uid,
                requester_display_name=str(requester_display_name or "").strip()[:80],
                category_id=cid,
                category_name=cat_match.name,
                status="Creating",
                created_at=now_iso,
                updated_at=now_iso,
            )
            self._mem_tickets[tid] = rec
            self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_creating", "actor": uid})
            return "created", rec

    def complete_ticket_creation(
        self,
        guild_id: int | str,
        ticket_id: int,
        success: bool,
        channel_id: str = "",
        control_message_id: str = "",
        error: Optional[str] = None,
        retryable: bool = False,
    ) -> tuple[str, Optional[TicketRecord]]:
        gid = str(guild_id).strip()
        tid = int(ticket_id)
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "complete_guild_ticket_creation",
                {
                    "p_guild_id": gid,
                    "p_ticket_id": tid,
                    "p_success": bool(success),
                    "p_channel_id": str(channel_id or "").strip(),
                    "p_retryable": retryable,
                    "p_control_message_id": str(control_message_id or "").strip(),
                    "p_error": str(error).strip()[:300] if error else None,
                },
            )
            outcome = str(res.get("outcome") or "failed")
            raw_t = res.get("ticket")
            return outcome, (_parse_ticket_row(raw_t) if isinstance(raw_t, dict) else None)

        with self._lock:
            rec = self._mem_tickets.get(tid)
            if rec is None or rec.guild_id != gid:
                return "not_found", None
            now_iso = datetime.now(timezone.utc).isoformat()
            if rec.status != "Creating":
                return ("opened" if rec.status == "Open" else "invalid_status"), rec
            ch = str(channel_id or "").strip()
            msg = str(control_message_id or "").strip()
            if success:
                if rec.status == "Creating":
                    rec.status = "Open"
                if ch:
                    rec.channel_id = ch
                if msg:
                    rec.control_message_id = msg
                rec.channel_exists = True
                rec.last_error = None
                rec.updated_at = now_iso
                self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_opened"})
                return "opened", rec

            err_text = (str(error).strip() if error else "建立工單頻道失敗")[:300]
            if retryable or ch or rec.channel_id:
                rec.status = "Creating"
                if ch:
                    rec.channel_id = ch
                rec.last_error = err_text
                rec.updated_at = now_iso
                self._mem_audits.append(
                    {"guild_id": gid, "ticket_id": tid, "action": "ticket_create_partial_failed", "detail": err_text}
                )
                return "partial_failed", rec

            rec.status = "CreateFailed"
            rec.channel_exists = False
            rec.last_error = err_text
            rec.updated_at = now_iso
            self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_create_failed", "detail": err_text})
            return "failed", rec

    def claim_ticket(
        self,
        guild_id: int | str,
        ticket_id: int,
        staff_user_id: int | str,
        staff_display_name: str,
    ) -> tuple[str, Optional[TicketRecord]]:
        gid = str(guild_id).strip()
        tid = int(ticket_id)
        sid = str(staff_user_id).strip()
        sname = str(staff_display_name or "").strip()[:80]
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "claim_guild_ticket",
                {
                    "p_guild_id": gid,
                    "p_ticket_id": tid,
                    "p_staff_user_id": sid,
                    "p_staff_display_name": sname,
                },
            )
            outcome = str(res.get("outcome") or "failed")
            raw_t = res.get("ticket")
            return outcome, (_parse_ticket_row(raw_t) if isinstance(raw_t, dict) else None)

        with self._lock:
            rec = self._mem_tickets.get(tid)
            if rec is None or rec.guild_id != gid:
                return "not_found", None
            if rec.status == "Closed":
                return "already_closed", rec
            if rec.status == "Claimed" or rec.claimed_by_user_id:
                return "already_claimed", rec
            if rec.status != "Open":
                return "invalid_status", rec
            now_iso = datetime.now(timezone.utc).isoformat()
            rec.status = "Claimed"
            rec.claimed_by_user_id = sid
            rec.claimed_by_display_name = sname
            rec.claimed_at = now_iso
            rec.last_error = None
            rec.updated_at = now_iso
            self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_claimed", "actor": sid})
            return "claimed", rec

    def pending_discord_updates(self, guild_id: int | str) -> List[TicketRecord]:
        if self._supabase.is_configured:
            rows = self._supabase.fetch_guild_tickets(str(guild_id), pending_sync=True)
            return [_parse_ticket_row(row) for row in rows]
        return [row for row in self.list_guild_tickets(guild_id, ["Archiving", "Claimed"])
                if row.status == "Archiving" or not row.claim_synced]

    def confirm_claim_sync(self, ticket: TicketRecord) -> bool:
        if self._supabase.is_configured:
            result = self._supabase.invoke_ticket_rpc_json("confirm_ticket_claim_sync", {
                "p_guild_id": ticket.guild_id, "p_ticket_id": ticket.id,
                "p_staff_user_id": ticket.claimed_by_user_id,
            })
            return result.get("confirmed") is True
        with self._lock:
            row = self._mem_tickets.get(ticket.id)
            if (not row or row.guild_id != ticket.guild_id or row.status != "Claimed"
                    or row.claimed_by_user_id != ticket.claimed_by_user_id):
                return False
            row.claim_synced = True
            return True

    def begin_ticket_archive(
        self,
        guild_id: int | str,
        ticket_id: int,
        staff_user_id: int | str,
    ) -> tuple[str, Optional[TicketRecord]]:
        gid = str(guild_id).strip()
        tid = int(ticket_id)
        sid = str(staff_user_id).strip()
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "begin_guild_ticket_archive",
                {
                    "p_guild_id": gid,
                    "p_ticket_id": tid,
                    "p_staff_user_id": sid,
                },
            )
            outcome = str(res.get("outcome") or "failed")
            raw_t = res.get("ticket")
            return outcome, (_parse_ticket_row(raw_t) if isinstance(raw_t, dict) else None)

        with self._lock:
            rec = self._mem_tickets.get(tid)
            if rec is None or rec.guild_id != gid:
                return "not_found", None
            if rec.status == "Closed":
                return "already_closed", rec
            if rec.status == "Archiving":
                return "in_progress", rec
            if rec.status not in ("Open", "Claimed", "ArchiveFailed"):
                return "invalid_status", rec
            rec.status = "Archiving"
            rec.archive_actor_id = sid
            rec.updated_at = datetime.now(timezone.utc).isoformat()
            self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_archive_started", "actor": sid})
            return "started", rec

    def complete_ticket_archive(
        self,
        guild_id: int | str,
        ticket_id: int,
        success: bool,
        staff_user_id: int | str,
        staff_display_name: str,
        channel_exists: bool = True,
        error: Optional[str] = None,
    ) -> tuple[str, Optional[TicketRecord]]:
        gid = str(guild_id).strip()
        tid = int(ticket_id)
        sid = str(staff_user_id).strip()
        sname = str(staff_display_name or "").strip()[:80]
        if self._supabase.is_configured:
            res = self._supabase.invoke_ticket_rpc_json(
                "complete_guild_ticket_archive",
                {
                    "p_guild_id": gid,
                    "p_ticket_id": tid,
                    "p_success": bool(success),
                    "p_staff_user_id": sid,
                    "p_staff_display_name": sname,
                    "p_channel_exists": bool(channel_exists),
                    "p_error": str(error).strip()[:300] if error else None,
                },
            )
            outcome = str(res.get("outcome") or "failed")
            raw_t = res.get("ticket")
            return outcome, (_parse_ticket_row(raw_t) if isinstance(raw_t, dict) else None)

        with self._lock:
            rec = self._mem_tickets.get(tid)
            if rec is None or rec.guild_id != gid:
                return "not_found", None
            now_iso = datetime.now(timezone.utc).isoformat()
            if success:
                rec.status = "Closed"
                rec.closed_by_user_id = sid
                rec.closed_by_display_name = sname
                rec.closed_at = now_iso
                rec.channel_exists = bool(channel_exists)
                rec.last_error = None
                rec.updated_at = now_iso
                self._mem_audits.append({"guild_id": gid, "ticket_id": tid, "action": "ticket_closed", "actor": sid})
                return "closed", rec

            err_text = (str(error).strip() if error else "封存 Discord 操作失敗")[:300]
            rec.status = "ArchiveFailed"
            rec.channel_exists = bool(channel_exists)
            rec.last_error = err_text
            rec.updated_at = now_iso
            self._mem_audits.append(
                {"guild_id": gid, "ticket_id": tid, "action": "ticket_archive_failed", "actor": sid, "detail": err_text}
            )
            return "failed", rec

    def sync_channel_presence(self, guild_id: int | str, live_channel_ids: List[str]) -> int:
        gid = str(guild_id).strip()
        if self._supabase.is_configured:
            return self._supabase.sync_ticket_channel_presence_atomic(gid, live_channel_ids)

        live_set = {str(cid).strip() for cid in (live_channel_ids or []) if str(cid).strip()}
        changed = 0
        with self._lock:
            for rec in self._mem_tickets.values():
                if rec.guild_id == gid and rec.channel_id:
                    exists_now = rec.channel_id in live_set
                    if rec.channel_exists != exists_now:
                        rec.channel_exists = exists_now
                        changed += 1
        return changed


_default_ticket_store: Optional[TicketStore] = None


def get_ticket_store() -> TicketStore:
    global _default_ticket_store
    if _default_ticket_store is None:
        _default_ticket_store = TicketStore()
    return _default_ticket_store


def set_ticket_store(store: Optional[TicketStore]) -> None:
    global _default_ticket_store
    _default_ticket_store = store
