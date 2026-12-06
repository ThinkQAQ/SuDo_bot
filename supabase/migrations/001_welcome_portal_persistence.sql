-- SuDo_bot Web Management Portal - Supabase PostgreSQL Schema
-- Scope: Welcome settings, applied versions, pending/failed attempts, and apply failure logs.
-- Bank, reminder, and reaction-role JSON data intentionally remain unchanged in v1.

create table if not exists public.welcome_guild_settings (
    guild_id text primary key,
    next_version bigint not null default 1 check (next_version >= 1),

    -- Confirmed active configuration currently used by the Bot
    applied_version bigint null,
    applied_enabled boolean null,
    applied_channel_id text null,
    applied_welcome_message text null,
    applied_updated_at timestamptz null,
    applied_updated_by text null,

    -- Preserved leave notification channel for backward compatibility with /set_remove_ch
    member_remove_channel text not null default '',

    -- Latest configuration attempt (Pending / Applied / Failed)
    latest_version bigint null,
    latest_enabled boolean null,
    latest_channel_id text null,
    latest_welcome_message text null,
    latest_status text null check (latest_status in ('Pending', 'Applied', 'Failed')),
    latest_failure_reason text null,
    latest_updated_at timestamptz null,
    latest_updated_by text null,

    updated_at timestamptz not null default timezone('utc', now())
);

create table if not exists public.welcome_apply_failures (
    id bigint generated always as identity primary key,
    occurred_at timestamptz not null default timezone('utc', now()),
    guild_id text not null,
    guild_name text not null default '',
    version bigint null,
    reason text not null
);

create index if not exists idx_welcome_apply_failures_occurred_at
    on public.welcome_apply_failures (occurred_at desc, id desc);

-- Enable Row Level Security so anon/public keys cannot read or mutate Bot settings.
-- Backend services access PostgREST strictly via server-side SUPABASE_SERVICE_ROLE_KEY.
alter table public.welcome_guild_settings enable row level security;
alter table public.welcome_apply_failures enable row level security;
