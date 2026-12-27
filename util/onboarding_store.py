import asyncio
import json
from datetime import datetime, timedelta, timezone

from util.supabase_welcome import SupabaseWelcomeClient


class OnboardingStore(SupabaseWelcomeClient):
    """Only patch fields owned by the Bot, conditional on the Portal revision."""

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
        return await self._rows(query, fields)

    async def claim(self, row):
        now = datetime.now(timezone.utc)
        until = (now + timedelta(minutes=2)).isoformat()
        stamp = now.strftime("%Y-%m-%dT%H:%M:%S.%fZ")
        query = (f"guild_id=eq.{row['guild_id']}&revision=eq.{row['revision']}"
                 f"&status=eq.pending&or=(lease_until.is.null,lease_until.lt.{stamp})")
        rows = await self._rows(query, {"lease_until": until})
        return rows[0] if rows else None
