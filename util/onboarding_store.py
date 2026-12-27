import asyncio
import json
from datetime import datetime, timedelta, timezone
from urllib.parse import quote

from util.supabase_welcome import SupabaseWelcomeClient


class OnboardingStore(SupabaseWelcomeClient):
    """Only patch fields owned by the Bot, conditional on the Portal revision."""

    _join_cursor = ""

    async def _join_request(self, method, query, payload=None):
        status, body = await asyncio.to_thread(
            self._request, method, "/rest/v1/onboarding_pending_joins?" + query,
            json.dumps(payload) if payload is not None else None,
            {"Content-Type": "application/json", "Prefer": "resolution=ignore-duplicates,return=minimal"}
            if payload else {},
        )
        if not 200 <= status < 300:
            raise RuntimeError(f"Onboarding queue HTTP {status}")
        return json.loads(body) if body else []

    async def defer_join(self, row, member_id, joined_at):
        await self._join_request("POST", "on_conflict=guild_id,revision,member_id,joined_at", {
            "guild_id": row["guild_id"], "revision": row["revision"],
            "member_id": str(member_id), "joined_at": joined_at.isoformat(),
        })

    async def waiting_joins(self):
        # Rotate through bounded pages even when one guild remains pending.
        query = "select=*,guild_onboarding(status,revision)&order=id&limit=50"
        if self._join_cursor:
            query += "&id=gt." + self._join_cursor
        jobs = await self._join_request("GET", query)
        self._join_cursor = jobs[-1]["id"] if len(jobs) == 50 else ""
        return [
            job for job in jobs
            if job["guild_onboarding"] != {"status": "pending", "revision": job["revision"]}
        ]

    async def finish_join(self, job):
        await self._join_request("DELETE", f"id=eq.{job['id']}&guild_id=eq.{job['guild_id']}")

    async def _rows(self, query, patch=None):
        status, body = await asyncio.to_thread(
            self._request, "GET" if patch is None else "PATCH",
            "/rest/v1/guild_onboarding?" + query,
            None if patch is None else json.dumps(patch),
            {"Content-Type": "application/json", "Prefer": "return=representation"},
        )
        if status != 200:
            raise RuntimeError(f"Onboarding storage HTTP {status}")
        return json.loads(body)

    async def read(self, guild_id):
        rows = await self._rows(f"guild_id=eq.{int(guild_id)}")
        return rows[0] if rows else None

    async def pending(self):
        return await self._rows("status=eq.pending&select=guild_id,revision,lease_until")

    async def update(self, row, **fields):
        query = f"guild_id=eq.{row['guild_id']}&revision=eq.{row['revision']}"
        if "status" in fields and row.get("lease_until"):
            query += "&lease_until=eq." + quote(row["lease_until"], safe="")
        return await self._rows(query, fields)

    async def claim(self, row):
        now = datetime.now(timezone.utc)
        until = (now + timedelta(minutes=2)).isoformat()
        stamp = now.strftime("%Y-%m-%dT%H:%M:%S.%fZ")
        query = (f"guild_id=eq.{row['guild_id']}&revision=eq.{row['revision']}"
                 f"&status=eq.pending&or=(lease_until.is.null,lease_until.lt.{stamp})")
        fields = {"lease_until": until}
        if not row.get("lease_until"):
            fields["first_claim_at"] = now.isoformat()
        rows = await self._rows(query, fields)
        return rows[0] if rows else None
