begin;
create table public.guild_onboarding (
    guild_id text primary key check (guild_id ~ '^[0-9]{1,20}$'),
    revision uuid not null,
    actor_id text not null,
    config jsonb not null,
    status text not null default 'pending' check (status in ('pending','applied','failed')),
    detail text,
    panel_channel text,
    panel_message text,
    lease_until timestamptz,
    join_result text,
    verify_result text
);
alter table public.guild_onboarding enable row level security;
revoke all on public.guild_onboarding from public, anon, authenticated;
grant select, insert, update on public.guild_onboarding to service_role;
commit;
