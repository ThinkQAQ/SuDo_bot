begin;
-- Retain the start of the first claim across lease renewals of this revision.
alter table public.guild_onboarding add column first_claim_at timestamptz;

create table public.onboarding_pending_joins (
    id uuid primary key default gen_random_uuid(),
    guild_id text not null references public.guild_onboarding(guild_id) on delete cascade,
    revision uuid not null,
    member_id text not null check (member_id ~ '^[0-9]{1,20}$'),
    joined_at timestamptz not null,
    unique (guild_id, revision, member_id, joined_at)
);
alter table public.onboarding_pending_joins enable row level security;
revoke all on public.onboarding_pending_joins from public, anon, authenticated;
grant select, insert, delete on public.onboarding_pending_joins to service_role;
commit;
