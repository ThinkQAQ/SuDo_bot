-- SuDo_bot Web Management Portal - Supabase PostgreSQL Schema & Atomic RPC Operations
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
    remove_channel_version bigint not null default 0 check (remove_channel_version >= 0),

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

alter table public.welcome_guild_settings
    add column if not exists remove_channel_version bigint not null default 0;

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

-- 1. Scoped update for /set_remove_ch: ONLY touches member_remove_channel + monotonic remove_channel_version
--    (never welcome versions/status) and returns the committed row so out-of-order responses never overwrite newer values.
drop function if exists public.set_guild_remove_channel(text, text);
create or replace function public.set_guild_remove_channel(
    p_guild_id text,
    p_remove_channel_id text
)
returns setof public.welcome_guild_settings
language sql
set search_path = public
as $$
    insert into public.welcome_guild_settings (
        guild_id,
        next_version,
        member_remove_channel,
        remove_channel_version,
        updated_at
    )
    values (
        p_guild_id,
        1,
        coalesce(btrim(p_remove_channel_id), ''),
        1,
        timezone('utc', now())
    )
    on conflict (guild_id) do update
    set member_remove_channel = excluded.member_remove_channel,
        remove_channel_version = public.welcome_guild_settings.remove_channel_version + 1,
        updated_at = timezone('utc', now())
    returning *;
$$;

-- 2. Atomic DB-side version allocation when saving a new Pending setting from the Web Portal
create or replace function public.save_pending_welcome_setting(
    p_guild_id text,
    p_enabled boolean,
    p_channel_id text,
    p_welcome_message text,
    p_updated_by text
)
returns setof public.welcome_guild_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_enabled boolean := coalesce(p_enabled, false);
    v_clean_ch text := case when coalesce(p_enabled, false) then coalesce(btrim(p_channel_id), '') else '' end;
    v_trimmed_msg text := nullif(btrim(p_welcome_message), '');
    v_ver bigint;
    v_msg text;
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    v_ver := greatest(
        coalesce(v_row.next_version, 1),
        coalesce(v_row.latest_version, 0) + 1,
        coalesce(v_row.applied_version, 0) + 1
    );
    v_msg := coalesce(v_trimmed_msg, nullif(btrim(v_row.applied_welcome_message), ''), 'Welcome {user}!');

    update public.welcome_guild_settings
    set next_version = v_ver + 1,
        latest_version = v_ver,
        latest_enabled = v_enabled,
        latest_channel_id = v_clean_ch,
        latest_welcome_message = v_msg,
        latest_status = 'Pending',
        latest_failure_reason = null,
        latest_updated_at = v_now,
        latest_updated_by = coalesce(p_updated_by, ''),
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    return next v_row;
end;
$$;

-- 3. Atomic version-checked Bot ACK (refuses stale ACKs if a newer Pending version was already saved)
create or replace function public.ack_welcome_setting_version(
    p_guild_id text,
    p_version bigint,
    p_success boolean,
    p_reason text default null
)
returns boolean
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_row public.welcome_guild_settings;
begin
    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    if not found
       or v_row.latest_version is distinct from p_version
       or v_row.latest_status is distinct from 'Pending' then
        return false;
    end if;

    if coalesce(p_success, false) then
        update public.welcome_guild_settings
        set latest_status = 'Applied',
            latest_failure_reason = null,
            latest_updated_at = v_now,
            applied_version = v_row.latest_version,
            applied_enabled = v_row.latest_enabled,
            applied_channel_id = v_row.latest_channel_id,
            applied_welcome_message = v_row.latest_welcome_message,
            applied_updated_at = v_now,
            applied_updated_by = v_row.latest_updated_by,
            updated_at = v_now
        where guild_id = p_guild_id
          and latest_version = p_version;
    else
        update public.welcome_guild_settings
        set latest_status = 'Failed',
            latest_failure_reason = coalesce(nullif(btrim(p_reason), ''), 'Bot 套用設定時回報未知錯誤'),
            latest_updated_at = v_now,
            updated_at = v_now
        where guild_id = p_guild_id
          and latest_version = p_version;
    end if;

    return true;
end;
$$;

-- 4. Atomic idempotent seed (first-time Bot sync or safe JSON import): never overwrites existing welcome versions
create or replace function public.seed_guild_welcome_if_absent(
    p_guild_id text,
    p_enabled boolean,
    p_channel_id text,
    p_remove_channel_id text,
    p_welcome_message text,
    p_version bigint default 1,
    p_updated_by text default 'bot-seed'
)
returns setof public.welcome_guild_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_ver bigint := greatest(1, coalesce(p_version, 1));
    v_enabled boolean := coalesce(p_enabled, false);
    v_ch text := case when coalesce(p_enabled, false) then coalesce(btrim(p_channel_id), '') else '' end;
    v_rem text := coalesce(btrim(p_remove_channel_id), '');
    v_msg text := coalesce(nullif(btrim(p_welcome_message), ''), 'Welcome {user}!');
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    if v_row.applied_version is null and v_row.latest_version is null then
        update public.welcome_guild_settings
        set next_version = greatest(v_row.next_version, v_ver + 1),
            applied_version = v_ver,
            applied_enabled = v_enabled,
            applied_channel_id = v_ch,
            applied_welcome_message = v_msg,
            applied_updated_at = v_now,
            applied_updated_by = coalesce(p_updated_by, 'bot-seed'),
            member_remove_channel = case
                when btrim(v_row.member_remove_channel) = '' and v_rem <> '' then v_rem
                else v_row.member_remove_channel
            end,
            remove_channel_version = case
                when btrim(v_row.member_remove_channel) = '' and v_rem <> '' then greatest(v_row.remove_channel_version, 1)
                else v_row.remove_channel_version
            end,
            latest_version = v_ver,
            latest_enabled = v_enabled,
            latest_channel_id = v_ch,
            latest_welcome_message = v_msg,
            latest_status = 'Applied',
            latest_failure_reason = null,
            latest_updated_at = v_now,
            latest_updated_by = coalesce(p_updated_by, 'bot-seed'),
            updated_at = v_now
        where guild_id = p_guild_id
        returning * into v_row;
    elsif btrim(v_row.member_remove_channel) = '' and v_rem <> '' then
        update public.welcome_guild_settings
        set member_remove_channel = v_rem,
            remove_channel_version = greatest(v_row.remove_channel_version, 1),
            updated_at = v_now
        where guild_id = p_guild_id
        returning * into v_row;
    end if;

    return next v_row;
end;
$$;

-- 5. Atomic Discord /set_join_ch update: guards against stale base snapshots and never overwrites a Pending Web version
create or replace function public.apply_slash_join_channel(
    p_guild_id text,
    p_channel_id text,
    p_expected_base_version bigint default null
)
returns setof public.welcome_guild_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_ch text := coalesce(btrim(p_channel_id), '');
    v_enabled boolean := (coalesce(btrim(p_channel_id), '') <> '');
    v_ver bigint;
    v_msg text;
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    -- Prevent stale Bot snapshot from overwriting a newer Web Pending version or newer committed version
    if v_row.latest_status = 'Pending'
       or (p_expected_base_version is not null
           and greatest(coalesce(v_row.latest_version, 0), coalesce(v_row.applied_version, 0)) > p_expected_base_version) then
        return next v_row;
        return;
    end if;

    v_ver := greatest(
        coalesce(v_row.next_version, 1),
        coalesce(v_row.latest_version, 0) + 1,
        coalesce(v_row.applied_version, 0) + 1
    );
    v_msg := coalesce(nullif(btrim(v_row.applied_welcome_message), ''), 'Welcome {user}!');

    update public.welcome_guild_settings
    set next_version = v_ver + 1,
        applied_version = v_ver,
        applied_enabled = v_enabled,
        applied_channel_id = case when v_enabled then v_ch else '' end,
        applied_welcome_message = v_msg,
        applied_updated_at = v_now,
        applied_updated_by = 'discord-slash',
        latest_version = v_ver,
        latest_enabled = v_enabled,
        latest_channel_id = case when v_enabled then v_ch else '' end,
        latest_welcome_message = v_msg,
        latest_status = 'Applied',
        latest_failure_reason = null,
        latest_updated_at = v_now,
        latest_updated_by = 'discord-slash',
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    return next v_row;
end;
$$;

-- Restrict table, sequence, and RPC access strictly to backend service_role (including modern sb_secret_ keys)
revoke all on table public.welcome_guild_settings from public, anon, authenticated;
revoke all on table public.welcome_apply_failures from public, anon, authenticated;

grant select, insert, update, delete on table public.welcome_guild_settings to service_role;
grant select, insert, update, delete on table public.welcome_apply_failures to service_role;
grant usage, select on all sequences in schema public to service_role;

revoke all on function public.set_guild_remove_channel(text, text) from public, anon, authenticated;
revoke all on function public.save_pending_welcome_setting(text, boolean, text, text, text) from public, anon, authenticated;
revoke all on function public.ack_welcome_setting_version(text, bigint, boolean, text) from public, anon, authenticated;
revoke all on function public.seed_guild_welcome_if_absent(text, boolean, text, text, text, bigint, text) from public, anon, authenticated;
revoke all on function public.apply_slash_join_channel(text, text, bigint) from public, anon, authenticated;

grant execute on function public.set_guild_remove_channel(text, text) to service_role;
grant execute on function public.save_pending_welcome_setting(text, boolean, text, text, text) to service_role;
grant execute on function public.ack_welcome_setting_version(text, bigint, boolean, text) to service_role;
grant execute on function public.seed_guild_welcome_if_absent(text, boolean, text, text, text, bigint, text) to service_role;
grant execute on function public.apply_slash_join_channel(text, text, bigint) to service_role;
