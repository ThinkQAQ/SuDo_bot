-- SuDo_bot Web Management Portal - Batch 1 Feature Expansion Schema & Atomic RPCs
-- Scope:
--   1. Leave notification channel versioned Web <-> Bot confirmation on public.welcome_guild_settings
--   2. Message edit/delete log destination channels & excluded channel list on public.guild_message_log_settings

-- ============================================================================
-- Part 1: Leave Notification Versioning & Bot-ACK Columns on welcome_guild_settings
-- ============================================================================

alter table public.welcome_guild_settings
    add column if not exists leave_next_version bigint not null default 1 check (leave_next_version >= 1),
    add column if not exists leave_applied_version bigint null,
    add column if not exists leave_applied_enabled boolean null,
    add column if not exists leave_applied_channel_id text null,
    add column if not exists leave_applied_updated_at timestamptz null,
    add column if not exists leave_applied_updated_by text null,
    add column if not exists leave_latest_version bigint null,
    add column if not exists leave_latest_enabled boolean null,
    add column if not exists leave_latest_channel_id text null,
    add column if not exists leave_latest_status text null check (leave_latest_status in ('Pending', 'Applied', 'Failed')),
    add column if not exists leave_latest_failure_reason text null,
    add column if not exists leave_latest_updated_at timestamptz null,
    add column if not exists leave_latest_updated_by text null;

-- Backfill existing configured member_remove_channel rows so already-active leave channels appear as Applied
update public.welcome_guild_settings
set leave_applied_version = greatest(1, remove_channel_version),
    leave_applied_enabled = true,
    leave_applied_channel_id = btrim(member_remove_channel),
    leave_applied_updated_at = updated_at,
    leave_applied_updated_by = 'legacy-backfill',
    leave_latest_version = greatest(1, remove_channel_version),
    leave_latest_enabled = true,
    leave_latest_channel_id = btrim(member_remove_channel),
    leave_latest_status = 'Applied',
    leave_latest_failure_reason = null,
    leave_latest_updated_at = updated_at,
    leave_latest_updated_by = 'legacy-backfill',
    leave_next_version = greatest(2, remove_channel_version + 1)
where leave_applied_version is null
  and leave_latest_version is null
  and btrim(member_remove_channel) <> '';

-- 1A. Scoped update for Discord /set_remove_ch:
--     - Never touches welcome versions or welcome Pending/Applied/Failed state.
--     - Refuses to overwrite an unsettled Web Pending leave directive (leave_latest_status = 'Pending').
--     - Atomically updates member_remove_channel, monotonic remove_channel_version, and leave_applied_*/leave_latest_*.
drop function if exists public.set_guild_remove_channel(text, text);
create or replace function public.set_guild_remove_channel(
    p_guild_id text,
    p_remove_channel_id text
)
returns setof public.welcome_guild_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_clean_ch text := coalesce(btrim(p_remove_channel_id), '');
    v_enabled boolean := (coalesce(btrim(p_remove_channel_id), '') <> '');
    v_lver bigint;
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version, leave_next_version)
    values (p_guild_id, 1, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    if v_row.leave_latest_status = 'Pending' then
        return next v_row;
        return;
    end if;

    v_lver := greatest(
        coalesce(v_row.leave_next_version, 1),
        coalesce(v_row.leave_latest_version, 0) + 1,
        coalesce(v_row.leave_applied_version, 0) + 1
    );

    update public.welcome_guild_settings
    set member_remove_channel = v_clean_ch,
        remove_channel_version = v_row.remove_channel_version + 1,
        leave_next_version = v_lver + 1,
        leave_applied_version = v_lver,
        leave_applied_enabled = v_enabled,
        leave_applied_channel_id = v_clean_ch,
        leave_applied_updated_at = v_now,
        leave_applied_updated_by = 'discord-slash',
        leave_latest_version = v_lver,
        leave_latest_enabled = v_enabled,
        leave_latest_channel_id = v_clean_ch,
        leave_latest_status = 'Applied',
        leave_latest_failure_reason = null,
        leave_latest_updated_at = v_now,
        leave_latest_updated_by = 'discord-slash',
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    return next v_row;
end;
$$;

-- 1B. Update seed_guild_welcome_if_absent so seeded remove channels also populate leave_applied_*/leave_latest_*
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
    v_seed_leave boolean;
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version, leave_next_version)
    values (p_guild_id, 1, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    v_seed_leave := (
        btrim(v_row.member_remove_channel) = ''
        and v_rem <> ''
        and v_row.leave_applied_version is null
        and v_row.leave_latest_version is null
    );

    if v_row.applied_version is null and v_row.latest_version is null then
        update public.welcome_guild_settings
        set next_version = greatest(v_row.next_version, v_ver + 1),
            applied_version = v_ver,
            applied_enabled = v_enabled,
            applied_channel_id = v_ch,
            applied_welcome_message = v_msg,
            applied_updated_at = v_now,
            applied_updated_by = coalesce(p_updated_by, 'bot-seed'),
            member_remove_channel = case when v_seed_leave then v_rem else v_row.member_remove_channel end,
            remove_channel_version = case when v_seed_leave then greatest(v_row.remove_channel_version, 1) else v_row.remove_channel_version end,
            leave_next_version = case when v_seed_leave then greatest(v_row.leave_next_version, 2) else v_row.leave_next_version end,
            leave_applied_version = case when v_seed_leave then 1 else v_row.leave_applied_version end,
            leave_applied_enabled = case when v_seed_leave then true else v_row.leave_applied_enabled end,
            leave_applied_channel_id = case when v_seed_leave then v_rem else v_row.leave_applied_channel_id end,
            leave_applied_updated_at = case when v_seed_leave then v_now else v_row.leave_applied_updated_at end,
            leave_applied_updated_by = case when v_seed_leave then coalesce(p_updated_by, 'bot-seed') else v_row.leave_applied_updated_by end,
            leave_latest_version = case when v_seed_leave then 1 else v_row.leave_latest_version end,
            leave_latest_enabled = case when v_seed_leave then true else v_row.leave_latest_enabled end,
            leave_latest_channel_id = case when v_seed_leave then v_rem else v_row.leave_latest_channel_id end,
            leave_latest_status = case when v_seed_leave then 'Applied' else v_row.leave_latest_status end,
            leave_latest_failure_reason = case when v_seed_leave then null else v_row.leave_latest_failure_reason end,
            leave_latest_updated_at = case when v_seed_leave then v_now else v_row.leave_latest_updated_at end,
            leave_latest_updated_by = case when v_seed_leave then coalesce(p_updated_by, 'bot-seed') else v_row.leave_latest_updated_by end,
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
    elsif v_seed_leave then
        update public.welcome_guild_settings
        set member_remove_channel = v_rem,
            remove_channel_version = greatest(v_row.remove_channel_version, 1),
            leave_next_version = greatest(v_row.leave_next_version, 2),
            leave_applied_version = 1,
            leave_applied_enabled = true,
            leave_applied_channel_id = v_rem,
            leave_applied_updated_at = v_now,
            leave_applied_updated_by = coalesce(p_updated_by, 'bot-seed'),
            leave_latest_version = 1,
            leave_latest_enabled = true,
            leave_latest_channel_id = v_rem,
            leave_latest_status = 'Applied',
            leave_latest_failure_reason = null,
            leave_latest_updated_at = v_now,
            leave_latest_updated_by = coalesce(p_updated_by, 'bot-seed'),
            updated_at = v_now
        where guild_id = p_guild_id
        returning * into v_row;
    end if;

    return next v_row;
end;
$$;

-- 1C. Save Pending leave notification setting from Web Portal (waits for Bot ACK before changing active channel)
create or replace function public.save_pending_leave_setting(
    p_guild_id text,
    p_enabled boolean,
    p_channel_id text,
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
    v_ver bigint;
    v_row public.welcome_guild_settings;
begin
    insert into public.welcome_guild_settings (guild_id, next_version, leave_next_version)
    values (p_guild_id, 1, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    v_ver := greatest(
        coalesce(v_row.leave_next_version, 1),
        coalesce(v_row.leave_latest_version, 0) + 1,
        coalesce(v_row.leave_applied_version, 0) + 1
    );

    update public.welcome_guild_settings
    set leave_next_version = v_ver + 1,
        leave_latest_version = v_ver,
        leave_latest_enabled = v_enabled,
        leave_latest_channel_id = v_clean_ch,
        leave_latest_status = 'Pending',
        leave_latest_failure_reason = null,
        leave_latest_updated_at = v_now,
        leave_latest_updated_by = coalesce(p_updated_by, ''),
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    return next v_row;
end;
$$;

-- 1D. Atomic version-checked Bot ACK for leave notification setting
create or replace function public.ack_leave_setting_version(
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
    v_active_ch text;
    v_row public.welcome_guild_settings;
begin
    select * into v_row
    from public.welcome_guild_settings
    where guild_id = p_guild_id
    for update;

    if not found
       or v_row.leave_latest_version is distinct from p_version
       or v_row.leave_latest_status is distinct from 'Pending' then
        return false;
    end if;

    if coalesce(p_success, false) then
        v_active_ch := case
            when coalesce(v_row.leave_latest_enabled, false) then coalesce(btrim(v_row.leave_latest_channel_id), '')
            else ''
        end;

        update public.welcome_guild_settings
        set leave_latest_status = 'Applied',
            leave_latest_failure_reason = null,
            leave_latest_updated_at = v_now,
            leave_applied_version = v_row.leave_latest_version,
            leave_applied_enabled = coalesce(v_row.leave_latest_enabled, false),
            leave_applied_channel_id = v_active_ch,
            leave_applied_updated_at = v_now,
            leave_applied_updated_by = v_row.leave_latest_updated_by,
            member_remove_channel = v_active_ch,
            remove_channel_version = v_row.remove_channel_version + 1,
            updated_at = v_now
        where guild_id = p_guild_id
          and leave_latest_version = p_version;
    else
        update public.welcome_guild_settings
        set leave_latest_status = 'Failed',
            leave_latest_failure_reason = coalesce(nullif(btrim(p_reason), ''), 'Bot 套用離開通知設定時回報未知錯誤'),
            leave_latest_updated_at = v_now,
            updated_at = v_now
        where guild_id = p_guild_id
          and leave_latest_version = p_version;
    end if;

    return true;
end;
$$;

-- ============================================================================
-- Part 2: Message Logs Persistence & Atomic RPCs (public.guild_message_log_settings)
-- ============================================================================

create table if not exists public.guild_message_log_settings (
    guild_id text primary key,
    next_version bigint not null default 1 check (next_version >= 1),

    -- Confirmed active configuration currently executed by MsgManage Cog
    applied_version bigint null,
    applied_edit_channel_id text not null default '',
    applied_delete_channel_id text not null default '',
    applied_ignored_channel_ids jsonb not null default '[]'::jsonb,
    applied_updated_at timestamptz null,
    applied_updated_by text null,

    -- Latest configuration attempt (Pending / Applied / Failed)
    latest_version bigint null,
    latest_edit_channel_id text null,
    latest_delete_channel_id text null,
    latest_ignored_channel_ids jsonb null,
    latest_status text null check (latest_status in ('Pending', 'Applied', 'Failed')),
    latest_failure_reason text null,
    latest_updated_at timestamptz null,
    latest_updated_by text null,

    updated_at timestamptz not null default timezone('utc', now())
);

alter table public.guild_message_log_settings enable row level security;

create or replace function public.normalize_channel_id_json_array(p_items jsonb)
returns jsonb
language sql
immutable
set search_path = public
as $$
    select coalesce(
        jsonb_agg(val order by first_ord),
        '[]'::jsonb
    )
    from (
        select btrim(elem.val) as val, min(elem.ord) as first_ord
        from jsonb_array_elements_text(
            case
                when p_items is not null and jsonb_typeof(p_items) = 'array' then p_items
                else '[]'::jsonb
            end
        ) with ordinality as elem(val, ord)
        where btrim(elem.val) <> ''
        group by btrim(elem.val)
    ) deduped;
$$;

-- 2A. Idempotent seed for legacy json/msg_manage_setting.json or initial Bot sync
create or replace function public.seed_guild_message_log_if_absent(
    p_guild_id text,
    p_edit_channel_id text,
    p_delete_channel_id text,
    p_ignored_channel_ids jsonb default '[]'::jsonb,
    p_version bigint default 1,
    p_updated_by text default 'bot-seed'
)
returns setof public.guild_message_log_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_ver bigint := greatest(1, coalesce(p_version, 1));
    v_edit text := coalesce(btrim(p_edit_channel_id), '');
    v_del text := coalesce(btrim(p_delete_channel_id), '');
    v_ign jsonb := public.normalize_channel_id_json_array(p_ignored_channel_ids);
    v_row public.guild_message_log_settings;
begin
    insert into public.guild_message_log_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.guild_message_log_settings
    where guild_id = p_guild_id
    for update;

    if v_row.applied_version is null and v_row.latest_version is null then
        update public.guild_message_log_settings
        set next_version = greatest(v_row.next_version, v_ver + 1),
            applied_version = v_ver,
            applied_edit_channel_id = v_edit,
            applied_delete_channel_id = v_del,
            applied_ignored_channel_ids = v_ign,
            applied_updated_at = v_now,
            applied_updated_by = coalesce(p_updated_by, 'bot-seed'),
            latest_version = v_ver,
            latest_edit_channel_id = v_edit,
            latest_delete_channel_id = v_del,
            latest_ignored_channel_ids = v_ign,
            latest_status = 'Applied',
            latest_failure_reason = null,
            latest_updated_at = v_now,
            latest_updated_by = coalesce(p_updated_by, 'bot-seed'),
            updated_at = v_now
        where guild_id = p_guild_id
        returning * into v_row;
    end if;

    return next v_row;
end;
$$;

-- 2B. Save Pending message log settings from Web Portal
create or replace function public.save_pending_message_log_setting(
    p_guild_id text,
    p_edit_channel_id text,
    p_delete_channel_id text,
    p_ignored_channel_ids jsonb,
    p_updated_by text
)
returns setof public.guild_message_log_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_edit text := coalesce(btrim(p_edit_channel_id), '');
    v_del text := coalesce(btrim(p_delete_channel_id), '');
    v_ign jsonb := public.normalize_channel_id_json_array(p_ignored_channel_ids);
    v_ver bigint;
    v_row public.guild_message_log_settings;
begin
    insert into public.guild_message_log_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.guild_message_log_settings
    where guild_id = p_guild_id
    for update;

    v_ver := greatest(
        coalesce(v_row.next_version, 1),
        coalesce(v_row.latest_version, 0) + 1,
        coalesce(v_row.applied_version, 0) + 1
    );

    update public.guild_message_log_settings
    set next_version = v_ver + 1,
        latest_version = v_ver,
        latest_edit_channel_id = v_edit,
        latest_delete_channel_id = v_del,
        latest_ignored_channel_ids = v_ign,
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

-- 2C. Atomic version-checked Bot ACK for message log settings
create or replace function public.ack_message_log_setting_version(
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
    v_row public.guild_message_log_settings;
begin
    select * into v_row
    from public.guild_message_log_settings
    where guild_id = p_guild_id
    for update;

    if not found
       or v_row.latest_version is distinct from p_version
       or v_row.latest_status is distinct from 'Pending' then
        return false;
    end if;

    if coalesce(p_success, false) then
        update public.guild_message_log_settings
        set latest_status = 'Applied',
            latest_failure_reason = null,
            latest_updated_at = v_now,
            applied_version = v_row.latest_version,
            applied_edit_channel_id = coalesce(v_row.latest_edit_channel_id, ''),
            applied_delete_channel_id = coalesce(v_row.latest_delete_channel_id, ''),
            applied_ignored_channel_ids = public.normalize_channel_id_json_array(v_row.latest_ignored_channel_ids),
            applied_updated_at = v_now,
            applied_updated_by = v_row.latest_updated_by,
            updated_at = v_now
        where guild_id = p_guild_id
          and latest_version = p_version;
    else
        update public.guild_message_log_settings
        set latest_status = 'Failed',
            latest_failure_reason = coalesce(nullif(btrim(p_reason), ''), 'Bot 套用訊息紀錄設定時回報未知錯誤'),
            latest_updated_at = v_now,
            updated_at = v_now
        where guild_id = p_guild_id
          and latest_version = p_version;
    end if;

    return true;
end;
$$;

-- 2D. Scoped atomic mutation for Discord slash commands:
--     p_op in ('set_edit', 'set_delete', 'add_ignored', 'remove_ignored')
--     Protects Pending Web directives and mutates ONLY the target field under row lock.
create or replace function public.apply_slash_message_log_mutation(
    p_guild_id text,
    p_op text,
    p_channel_id text
)
returns setof public.guild_message_log_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_op text := lower(coalesce(btrim(p_op), ''));
    v_ch text := coalesce(btrim(p_channel_id), '');
    v_edit text;
    v_del text;
    v_ign jsonb;
    v_ver bigint;
    v_row public.guild_message_log_settings;
begin
    insert into public.guild_message_log_settings (guild_id, next_version)
    values (p_guild_id, 1)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.guild_message_log_settings
    where guild_id = p_guild_id
    for update;

    if v_row.latest_status = 'Pending' then
        return next v_row;
        return;
    end if;

    v_edit := coalesce(v_row.applied_edit_channel_id, '');
    v_del := coalesce(v_row.applied_delete_channel_id, '');
    v_ign := public.normalize_channel_id_json_array(v_row.applied_ignored_channel_ids);

    if v_op = 'set_edit' then
        v_edit := v_ch;
    elsif v_op = 'set_delete' then
        v_del := v_ch;
    elsif v_op = 'add_ignored' then
        if v_ch <> '' then
            v_ign := public.normalize_channel_id_json_array(v_ign || to_jsonb(v_ch));
        end if;
    elsif v_op = 'remove_ignored' then
        select coalesce(jsonb_agg(elem order by ord), '[]'::jsonb)
        into v_ign
        from jsonb_array_elements_text(v_ign) with ordinality as t(elem, ord)
        where elem <> v_ch;
    else
        raise exception 'Unsupported message log slash op: %', v_op;
    end if;

    v_ver := greatest(
        coalesce(v_row.next_version, 1),
        coalesce(v_row.latest_version, 0) + 1,
        coalesce(v_row.applied_version, 0) + 1
    );

    update public.guild_message_log_settings
    set next_version = v_ver + 1,
        applied_version = v_ver,
        applied_edit_channel_id = v_edit,
        applied_delete_channel_id = v_del,
        applied_ignored_channel_ids = v_ign,
        applied_updated_at = v_now,
        applied_updated_by = 'discord-slash',
        latest_version = v_ver,
        latest_edit_channel_id = v_edit,
        latest_delete_channel_id = v_del,
        latest_ignored_channel_ids = v_ign,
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

-- Strict service_role access control (consistent with 001_welcome_portal_persistence.sql)
revoke all on table public.guild_message_log_settings from public, anon, authenticated;
grant select, insert, update, delete on table public.guild_message_log_settings to service_role;

revoke all on function public.set_guild_remove_channel(text, text) from public, anon, authenticated;
revoke all on function public.seed_guild_welcome_if_absent(text, boolean, text, text, text, bigint, text) from public, anon, authenticated;
revoke all on function public.save_pending_leave_setting(text, boolean, text, text) from public, anon, authenticated;
revoke all on function public.ack_leave_setting_version(text, bigint, boolean, text) from public, anon, authenticated;
revoke all on function public.normalize_channel_id_json_array(jsonb) from public, anon, authenticated;
revoke all on function public.seed_guild_message_log_if_absent(text, text, text, jsonb, bigint, text) from public, anon, authenticated;
revoke all on function public.save_pending_message_log_setting(text, text, text, jsonb, text) from public, anon, authenticated;
revoke all on function public.ack_message_log_setting_version(text, bigint, boolean, text) from public, anon, authenticated;
revoke all on function public.apply_slash_message_log_mutation(text, text, text) from public, anon, authenticated;

grant execute on function public.set_guild_remove_channel(text, text) to service_role;
grant execute on function public.seed_guild_welcome_if_absent(text, boolean, text, text, text, bigint, text) to service_role;
grant execute on function public.save_pending_leave_setting(text, boolean, text, text) to service_role;
grant execute on function public.ack_leave_setting_version(text, bigint, boolean, text) to service_role;
grant execute on function public.normalize_channel_id_json_array(jsonb) to service_role;
grant execute on function public.seed_guild_message_log_if_absent(text, text, text, jsonb, bigint, text) to service_role;
grant execute on function public.save_pending_message_log_setting(text, text, text, jsonb, text) to service_role;
grant execute on function public.ack_message_log_setting_version(text, bigint, boolean, text) to service_role;
grant execute on function public.apply_slash_message_log_mutation(text, text, text) to service_role;
