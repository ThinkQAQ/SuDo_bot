begin;

-- SuDo_bot Web Management Portal - Ticket Center MVP Schema & Atomic RPCs
-- Scope:
--   1. Per-guild ticket panel & routing settings + separated publish lifecycle (public.guild_ticket_settings)
--   2. Operational ticket metadata & atomic single-active-ticket / single-winner-claim state machine (public.guild_tickets)
--   3. Operational ticket audit trail without conversation bodies or issue text (public.guild_ticket_audit_logs)
--
-- Rollback safety:
--   Additive-only incremental migration. Does NOT alter or drop existing welcome/leave or message-log tables/RPCs.
--   Rolling back application services to an earlier commit leaves created ticket rows and Discord channels intact.

-- ============================================================================
-- 1. Tables & Indexes
-- ============================================================================

create table if not exists public.guild_ticket_settings (
    guild_id text primary key,
    panel_locale text not null default 'zh-TW' check (panel_locale in ('zh-TW', 'en-US', 'ja')),
    panel_title text not null default '',
    panel_description text not null default '',
    panel_channel_id text not null default '',
    open_category_id text not null default '',
    archive_category_id text not null default '',
    support_role_ids jsonb not null default '[]'::jsonb,
    categories jsonb not null default '[]'::jsonb,

    settings_version bigint not null default 1 check (settings_version >= 1),
    settings_updated_at timestamptz not null default timezone('utc', now()),
    settings_updated_by text not null default '',

    -- Separated Discord panel publish lifecycle (Pending -> Published / Failed)
    next_publish_version bigint not null default 1 check (next_publish_version >= 1),
    publish_version bigint null,
    publish_status text null check (publish_status in ('Pending', 'Published', 'Failed')),
    publish_failure_reason text null,
    publish_updated_at timestamptz null,
    publish_updated_by text null,

    -- Single authoritative active Discord panel message for this guild
    published_channel_id text not null default '',
    published_message_id text not null default '',
    published_version bigint null,
    published_at timestamptz null,

    -- Monotonic per-guild ticket number allocator
    next_ticket_number bigint not null default 1 check (next_ticket_number >= 1),
    updated_at timestamptz not null default timezone('utc', now())
);

create table if not exists public.guild_tickets (
    id bigint generated always as identity primary key,
    guild_id text not null,
    ticket_number bigint not null check (ticket_number >= 1),
    requester_user_id text not null,
    requester_display_name text not null default '',
    category_id text not null,
    category_name text not null default '',
    status text not null check (status in ('Creating', 'Open', 'Claimed', 'Archiving', 'ArchiveFailed', 'CreateFailed', 'Closed')),
    channel_id text not null default '',
    control_message_id text not null default '',
    channel_exists boolean not null default true,
    claimed_by_user_id text null,
    claimed_by_display_name text null,
    claimed_at timestamptz null,
    archive_actor_id text null,
    closed_by_user_id text null,
    closed_by_display_name text null,
    closed_at timestamptz null,
    last_error text null,
    created_at timestamptz not null default timezone('utc', now()),
    updated_at timestamptz not null default timezone('utc', now()),
    constraint uq_guild_tickets_number unique (guild_id, ticket_number)
);

-- False until both Discord side effects have been confirmed. Existing claims are reconciled once.
alter table public.guild_tickets add column if not exists claim_synced boolean not null default false;

-- Atomic DB-level guarantee: at most ONE active (unclosed, non-create-failed) ticket per member per guild
create unique index if not exists uq_guild_tickets_one_active_per_user
    on public.guild_tickets (guild_id, requester_user_id)
    where status in ('Creating', 'Open', 'Claimed', 'Archiving', 'ArchiveFailed');

create index if not exists idx_guild_tickets_guild_number
    on public.guild_tickets (guild_id, ticket_number desc);

create index if not exists idx_guild_tickets_guild_status
    on public.guild_tickets (guild_id, status, ticket_number desc);

create table if not exists public.guild_ticket_audit_logs (
    id bigint generated always as identity primary key,
    occurred_at timestamptz not null default timezone('utc', now()),
    guild_id text not null,
    ticket_id bigint null,
    ticket_number bigint null,
    action text not null,
    actor_user_id text not null default '',
    detail text null
);

create index if not exists idx_guild_ticket_audit_logs_guild_occurred
    on public.guild_ticket_audit_logs (guild_id, occurred_at desc, id desc);

alter table public.guild_ticket_settings enable row level security;
alter table public.guild_tickets enable row level security;
alter table public.guild_ticket_audit_logs enable row level security;

-- ============================================================================
-- 2. Helper & Atomic RPC Functions
-- ============================================================================

create or replace function public.normalize_ticket_categories_json(p_categories jsonb)
returns jsonb
language plpgsql
immutable
set search_path = public
as $$
declare
    v_result jsonb := '[]'::jsonb;
    v_seen text[] := array[]::text[];
    v_elem jsonb;
    v_id text;
    v_name text;
    v_desc text;
    v_enabled boolean;
    v_ord integer := 0;
begin
    if p_categories is null or jsonb_typeof(p_categories) <> 'array' then
        return '[]'::jsonb;
    end if;

    for v_elem in select value from jsonb_array_elements(p_categories)
    loop
        if jsonb_typeof(v_elem) <> 'object' then
            continue;
        end if;
        v_id := coalesce(btrim(v_elem->>'category_id'), btrim(v_elem->>'categoryId'), '');
        v_name := coalesce(btrim(v_elem->>'name'), '');
        if v_id = '' or v_name = '' or v_id = any(v_seen) then
            continue;
        end if;
        v_seen := array_append(v_seen, v_id);
        v_desc := left(coalesce(btrim(v_elem->>'description'), ''), 100);
        v_enabled := case
            when v_elem ? 'enabled' and jsonb_typeof(v_elem->'enabled') = 'boolean' then (v_elem->>'enabled')::boolean
            else true
        end;
        v_ord := v_ord + 1;
        v_result := v_result || jsonb_build_array(
            jsonb_build_object(
                'category_id', left(v_id, 64),
                'name', left(v_name, 80),
                'description', v_desc,
                'enabled', v_enabled,
                'sort_order', v_ord
            )
        );
    end loop;

    return v_result;
end;
$$;

-- 2A. Save guild ticket settings WITHOUT triggering Discord publish
create or replace function public.save_guild_ticket_settings(
    p_guild_id text,
    p_panel_locale text,
    p_panel_title text,
    p_panel_description text,
    p_panel_channel_id text,
    p_open_category_id text,
    p_archive_category_id text,
    p_support_role_ids jsonb,
    p_categories jsonb,
    p_updated_by text
)
returns setof public.guild_ticket_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_locale text := case
        when coalesce(btrim(p_panel_locale), '') in ('zh-TW', 'en-US', 'ja') then btrim(p_panel_locale)
        else 'zh-TW'
    end;
    v_roles jsonb := public.normalize_channel_id_json_array(p_support_role_ids);
    v_cats jsonb := public.normalize_ticket_categories_json(p_categories);
    v_row public.guild_ticket_settings;
begin
    insert into public.guild_ticket_settings (guild_id)
    values (p_guild_id)
    on conflict (guild_id) do nothing;

    select * into v_row
    from public.guild_ticket_settings
    where guild_id = p_guild_id
    for update;

    update public.guild_ticket_settings
    set panel_locale = v_locale,
        panel_title = left(coalesce(btrim(p_panel_title), ''), 120),
        panel_description = left(coalesce(btrim(p_panel_description), ''), 2000),
        panel_channel_id = coalesce(btrim(p_panel_channel_id), ''),
        open_category_id = coalesce(btrim(p_open_category_id), ''),
        archive_category_id = coalesce(btrim(p_archive_category_id), ''),
        support_role_ids = v_roles,
        categories = v_cats,
        settings_version = coalesce(v_row.settings_version, 0) + 1,
        settings_updated_at = v_now,
        settings_updated_by = coalesce(btrim(p_updated_by), ''),
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, action, actor_user_id, detail)
    values (v_now, p_guild_id, 'settings_saved', coalesce(btrim(p_updated_by), ''), format('v%s', v_row.settings_version));

    return next v_row;
end;
$$;

-- 2B. Request Discord panel publish / republish (sets publish_status = 'Pending')
create or replace function public.request_ticket_panel_publish(
    p_guild_id text,
    p_requested_by text
)
returns setof public.guild_ticket_settings
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_pver bigint;
    v_row public.guild_ticket_settings;
begin
    select * into v_row
    from public.guild_ticket_settings
    where guild_id = p_guild_id
    for update;

    if not found then
        raise exception 'Ticket settings not configured for guild %', p_guild_id;
    end if;

    v_pver := greatest(
        coalesce(v_row.next_publish_version, 1),
        coalesce(v_row.publish_version, 0) + 1,
        coalesce(v_row.published_version, 0) + 1
    );

    update public.guild_ticket_settings
    set next_publish_version = v_pver + 1,
        publish_version = v_pver,
        publish_status = 'Pending',
        publish_failure_reason = null,
        publish_updated_at = v_now,
        publish_updated_by = coalesce(btrim(p_requested_by), ''),
        updated_at = v_now
    where guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, action, actor_user_id, detail)
    values (v_now, p_guild_id, 'panel_publish_requested', coalesce(btrim(p_requested_by), ''), format('publish_v%s', v_pver));

    return next v_row;
end;
$$;

-- 2C. Atomic version-checked Bot ACK for panel publish
create or replace function public.ack_ticket_panel_publish(
    p_guild_id text,
    p_publish_version bigint,
    p_success boolean,
    p_channel_id text default null,
    p_message_id text default null,
    p_reason text default null
)
returns boolean
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_reason text := left(coalesce(nullif(btrim(p_reason), ''), 'Bot 發布工單面板時回報未知錯誤'), 300);
    v_row public.guild_ticket_settings;
begin
    select * into v_row
    from public.guild_ticket_settings
    where guild_id = p_guild_id
    for update;

    if not found
       or v_row.publish_version is distinct from p_publish_version
       or v_row.publish_status is distinct from 'Pending' then
        return false;
    end if;

    if coalesce(p_success, false) then
        update public.guild_ticket_settings
        set publish_status = 'Published',
            publish_failure_reason = null,
            publish_updated_at = v_now,
            published_channel_id = coalesce(btrim(p_channel_id), ''),
            published_message_id = coalesce(btrim(p_message_id), ''),
            published_version = p_publish_version,
            published_at = v_now,
            updated_at = v_now
        where guild_id = p_guild_id
          and publish_version = p_publish_version;

        insert into public.guild_ticket_audit_logs (occurred_at, guild_id, action, actor_user_id, detail)
        values (
            v_now,
            p_guild_id,
            'panel_published',
            'bot',
            format('publish_v%s ch=%s msg=%s', p_publish_version, coalesce(btrim(p_channel_id), ''), coalesce(btrim(p_message_id), ''))
        );
    else
        update public.guild_ticket_settings
        set publish_status = 'Failed',
            publish_failure_reason = v_reason,
            publish_updated_at = v_now,
            updated_at = v_now
        where guild_id = p_guild_id
          and publish_version = p_publish_version;

        insert into public.guild_ticket_audit_logs (occurred_at, guild_id, action, actor_user_id, detail)
        values (v_now, p_guild_id, 'panel_publish_failed', 'bot', v_reason);
    end if;

    return true;
end;
$$;

-- 2D. Atomic ticket creation reservation (enforces 1 active ticket per user per guild & enabled category)
create or replace function public.begin_guild_ticket_creation(
    p_guild_id text,
    p_requester_user_id text,
    p_requester_display_name text,
    p_category_id text
)
returns jsonb
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_settings public.guild_ticket_settings;
    v_existing public.guild_tickets;
    v_new_ticket public.guild_tickets;
    v_cat jsonb;
    v_cat_name text := null;
    v_cat_enabled boolean := false;
    v_tnum bigint;
begin
    select * into v_settings
    from public.guild_ticket_settings
    where guild_id = p_guild_id
    for update;

    if not found or btrim(v_settings.published_message_id) = '' then
        return jsonb_build_object('outcome', 'not_configured', 'ticket', null);
    end if;

    select * into v_existing
    from public.guild_tickets
    where guild_id = p_guild_id
      and requester_user_id = btrim(p_requester_user_id)
      and status in ('Creating', 'Open', 'Claimed', 'Archiving', 'ArchiveFailed')
    order by id desc
    limit 1
    for update;

    if found then
        if v_existing.status = 'Creating' then
            return jsonb_build_object('outcome', 'resume_creating', 'ticket', to_jsonb(v_existing));
        end if;
        return jsonb_build_object('outcome', 'existing_active', 'ticket', to_jsonb(v_existing));
    end if;

    for v_cat in select value from jsonb_array_elements(coalesce(v_settings.categories, '[]'::jsonb))
    loop
        if coalesce(v_cat->>'category_id', '') = btrim(p_category_id) then
            v_cat_name := coalesce(v_cat->>'name', btrim(p_category_id));
            v_cat_enabled := coalesce((v_cat->>'enabled')::boolean, false);
            exit;
        end if;
    end loop;

    if v_cat_name is null or not v_cat_enabled then
        return jsonb_build_object('outcome', 'category_disabled', 'ticket', null);
    end if;

    v_tnum := greatest(1, coalesce(v_settings.next_ticket_number, 1));

    update public.guild_ticket_settings
    set next_ticket_number = v_tnum + 1,
        updated_at = v_now
    where guild_id = p_guild_id;

    insert into public.guild_tickets (
        guild_id,
        ticket_number,
        requester_user_id,
        requester_display_name,
        category_id,
        category_name,
        status,
        channel_id,
        control_message_id,
        channel_exists,
        created_at,
        updated_at
    )
    values (
        p_guild_id,
        v_tnum,
        btrim(p_requester_user_id),
        left(coalesce(btrim(p_requester_display_name), ''), 80),
        btrim(p_category_id),
        v_cat_name,
        'Creating',
        '',
        '',
        true,
        v_now,
        v_now
    )
    returning * into v_new_ticket;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
    values (v_now, p_guild_id, v_new_ticket.id, v_new_ticket.ticket_number, 'ticket_creating', btrim(p_requester_user_id), v_cat_name);

    return jsonb_build_object('outcome', 'created', 'ticket', to_jsonb(v_new_ticket));
end;
$$;

-- 2E. Complete or record failure for ticket creation
create or replace function public.complete_guild_ticket_creation(
    p_guild_id text,
    p_ticket_id bigint,
    p_success boolean,
    p_channel_id text default null,
    p_control_message_id text default null,
    p_error text default null,
    p_retryable boolean default false
)
returns jsonb
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_ch text := coalesce(btrim(p_channel_id), '');
    v_msg text := coalesce(btrim(p_control_message_id), '');
    v_err text := left(coalesce(nullif(btrim(p_error), ''), '建立工單頻道失敗'), 300);
    v_row public.guild_tickets;
begin
    select * into v_row
    from public.guild_tickets
    where id = p_ticket_id
      and guild_id = p_guild_id
    for update;

    if not found then
        return jsonb_build_object('outcome', 'not_found', 'ticket', null);
    end if;

    if v_row.status <> 'Creating' then
        return jsonb_build_object('outcome', case when v_row.status = 'Open' then 'opened' else 'invalid_status' end,
                                  'ticket', to_jsonb(v_row));
    end if;

    if coalesce(p_success, false) then
        update public.guild_tickets
        set status = case when v_row.status = 'Creating' then 'Open' else v_row.status end,
            channel_id = case when v_ch <> '' then v_ch else v_row.channel_id end,
            control_message_id = case when v_msg <> '' then v_msg else v_row.control_message_id end,
            channel_exists = true,
            last_error = null,
            updated_at = v_now
        where id = p_ticket_id
          and guild_id = p_guild_id
        returning * into v_row;

        insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
        values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_opened', v_row.requester_user_id, format('ch=%s', v_row.channel_id));

        return jsonb_build_object('outcome', 'opened', 'ticket', to_jsonb(v_row));
    end if;

    -- If a Discord channel was already created before a subsequent step failed, retain Creating + channel_id so retry adopts it!
    if p_retryable or v_ch <> '' or btrim(v_row.channel_id) <> '' then
        update public.guild_tickets
        set status = 'Creating',
            channel_id = case when v_ch <> '' then v_ch else v_row.channel_id end,
            last_error = v_err,
            updated_at = v_now
        where id = p_ticket_id
          and guild_id = p_guild_id
        returning * into v_row;

        insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
        values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_create_partial_failed', 'bot', v_err);

        return jsonb_build_object('outcome', 'partial_failed', 'ticket', to_jsonb(v_row));
    end if;

    update public.guild_tickets
    set status = 'CreateFailed',
        channel_exists = false,
        last_error = v_err,
        updated_at = v_now
    where id = p_ticket_id
      and guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
    values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_create_failed', 'bot', v_err);

    return jsonb_build_object('outcome', 'failed', 'ticket', to_jsonb(v_row));
end;
$$;

-- 2F. Atomic single-winner claim (two concurrent claims -> exactly one succeeds)
create or replace function public.claim_guild_ticket(
    p_guild_id text,
    p_ticket_id bigint,
    p_staff_user_id text,
    p_staff_display_name text
)
returns jsonb
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_row public.guild_tickets;
begin
    select * into v_row
    from public.guild_tickets
    where id = p_ticket_id
      and guild_id = p_guild_id
    for update;

    if not found then
        return jsonb_build_object('outcome', 'not_found', 'ticket', null);
    end if;

    if v_row.status = 'Closed' then
        return jsonb_build_object('outcome', 'already_closed', 'ticket', to_jsonb(v_row));
    end if;

    if v_row.status = 'Claimed' or v_row.claimed_by_user_id is not null then
        return jsonb_build_object('outcome', 'already_claimed', 'ticket', to_jsonb(v_row));
    end if;

    if v_row.status <> 'Open' then
        return jsonb_build_object('outcome', 'invalid_status', 'ticket', to_jsonb(v_row));
    end if;

    update public.guild_tickets
    set status = 'Claimed',
        claimed_by_user_id = btrim(p_staff_user_id),
        claimed_by_display_name = left(coalesce(btrim(p_staff_display_name), ''), 80),
        claimed_at = v_now,
        last_error = null,
        updated_at = v_now
    where id = p_ticket_id
      and guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
    values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_claimed', btrim(p_staff_user_id), null);

    return jsonb_build_object('outcome', 'claimed', 'ticket', to_jsonb(v_row));
end;
$$;

create or replace function public.confirm_ticket_claim_sync(p_guild_id text, p_ticket_id bigint, p_staff_user_id text)
returns jsonb
language sql
set search_path = public
as $$
    with confirmed as (
        update public.guild_tickets set claim_synced = true
        where guild_id = p_guild_id and id = p_ticket_id and status = 'Claimed'
          and claimed_by_user_id = p_staff_user_id
        returning id
    )
    select jsonb_build_object('confirmed', exists(select 1 from confirmed));
$$;
revoke all on function public.confirm_ticket_claim_sync(text, bigint, text) from public, anon, authenticated;
grant execute on function public.confirm_ticket_claim_sync(text, bigint, text) to service_role;

-- 2G. Begin archive (two-phase Discord-first execution: never marks Closed until Discord steps complete)
create or replace function public.begin_guild_ticket_archive(
    p_guild_id text,
    p_ticket_id bigint,
    p_staff_user_id text
)
returns jsonb
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_row public.guild_tickets;
begin
    select * into v_row
    from public.guild_tickets
    where id = p_ticket_id
      and guild_id = p_guild_id
    for update;

    if not found then
        return jsonb_build_object('outcome', 'not_found', 'ticket', null);
    end if;

    if v_row.status = 'Closed' then
        return jsonb_build_object('outcome', 'already_closed', 'ticket', to_jsonb(v_row));
    end if;

    if v_row.status = 'Archiving' then
        return jsonb_build_object('outcome', 'in_progress', 'ticket', to_jsonb(v_row));
    end if;

    if v_row.status not in ('Open', 'Claimed', 'ArchiveFailed') then
        return jsonb_build_object('outcome', 'invalid_status', 'ticket', to_jsonb(v_row));
    end if;

    update public.guild_tickets
    set status = 'Archiving', archive_actor_id = btrim(p_staff_user_id),
        updated_at = v_now
    where id = p_ticket_id
      and guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
    values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_archive_started', btrim(p_staff_user_id), null);

    return jsonb_build_object('outcome', 'started', 'ticket', to_jsonb(v_row));
end;
$$;

-- 2H. Complete archive or record retryable ArchiveFailed state
create or replace function public.complete_guild_ticket_archive(
    p_guild_id text,
    p_ticket_id bigint,
    p_success boolean,
    p_staff_user_id text,
    p_staff_display_name text,
    p_channel_exists boolean default true,
    p_error text default null
)
returns jsonb
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_err text := left(coalesce(nullif(btrim(p_error), ''), '封存 Discord 操作失敗'), 300);
    v_row public.guild_tickets;
begin
    select * into v_row
    from public.guild_tickets
    where id = p_ticket_id
      and guild_id = p_guild_id
    for update;

    if not found then
        return jsonb_build_object('outcome', 'not_found', 'ticket', null);
    end if;

    if v_row.status <> 'Archiving' or v_row.archive_actor_id is distinct from btrim(p_staff_user_id) then
        return jsonb_build_object('outcome', 'invalid_status', 'ticket', to_jsonb(v_row));
    end if;

    if coalesce(p_success, false) then
        update public.guild_tickets
        set status = 'Closed',
            closed_by_user_id = btrim(p_staff_user_id),
            closed_by_display_name = left(coalesce(btrim(p_staff_display_name), ''), 80),
            closed_at = v_now,
            channel_exists = coalesce(p_channel_exists, true),
            last_error = null,
            updated_at = v_now
        where id = p_ticket_id
          and guild_id = p_guild_id
        returning * into v_row;

        insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
        values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_closed', btrim(p_staff_user_id), null);

        return jsonb_build_object('outcome', 'closed', 'ticket', to_jsonb(v_row));
    end if;

    update public.guild_tickets
    set status = 'ArchiveFailed',
        channel_exists = coalesce(p_channel_exists, v_row.channel_exists),
        last_error = v_err,
        updated_at = v_now
    where id = p_ticket_id
      and guild_id = p_guild_id
    returning * into v_row;

    insert into public.guild_ticket_audit_logs (occurred_at, guild_id, ticket_id, ticket_number, action, actor_user_id, detail)
    values (v_now, p_guild_id, v_row.id, v_row.ticket_number, 'ticket_archive_failed', btrim(coalesce(p_staff_user_id, 'bot')), v_err);

    return jsonb_build_object('outcome', 'failed', 'ticket', to_jsonb(v_row));
end;
$$;

-- 2I. Reconcile ticket channel presence so manually deleted channels show "頻道已不存在" in queue
create or replace function public.sync_guild_ticket_channel_presence(
    p_guild_id text,
    p_live_channel_ids jsonb
)
returns integer
language plpgsql
set search_path = public
as $$
declare
    v_now timestamptz := timezone('utc', now());
    v_live text[];
    v_updated integer := 0;
begin
    select coalesce(array_agg(val), array[]::text[])
    into v_live
    from jsonb_array_elements_text(
        case
            when p_live_channel_ids is not null and jsonb_typeof(p_live_channel_ids) = 'array' then p_live_channel_ids
            else '[]'::jsonb
        end
    ) as t(val)
    where btrim(val) <> '';

    update public.guild_tickets
    set channel_exists = (channel_id = any(v_live)),
        updated_at = v_now
    where guild_id = p_guild_id
      and btrim(channel_id) <> ''
      and channel_exists is distinct from (channel_id = any(v_live));

    get diagnostics v_updated = row_count;
    return v_updated;
end;
$$;

-- ============================================================================
-- 3. Strict service_role Access Control
-- ============================================================================

revoke all on table public.guild_ticket_settings from public, anon, authenticated;
revoke all on table public.guild_tickets from public, anon, authenticated;
revoke all on table public.guild_ticket_audit_logs from public, anon, authenticated;

grant select, insert, update on table public.guild_ticket_settings to service_role;
grant select, insert, update on table public.guild_tickets to service_role;
grant insert on table public.guild_ticket_audit_logs to service_role;
grant usage, select on sequence public.guild_tickets_id_seq, public.guild_ticket_audit_logs_id_seq to service_role;

revoke all on function public.normalize_ticket_categories_json(jsonb) from public, anon, authenticated;
revoke all on function public.save_guild_ticket_settings(text, text, text, text, text, text, text, jsonb, jsonb, text) from public, anon, authenticated;
revoke all on function public.request_ticket_panel_publish(text, text) from public, anon, authenticated;
revoke all on function public.ack_ticket_panel_publish(text, bigint, boolean, text, text, text) from public, anon, authenticated;
revoke all on function public.begin_guild_ticket_creation(text, text, text, text) from public, anon, authenticated;
revoke all on function public.complete_guild_ticket_creation(text, bigint, boolean, text, text, text, boolean) from public, anon, authenticated;
revoke all on function public.claim_guild_ticket(text, bigint, text, text) from public, anon, authenticated;
revoke all on function public.begin_guild_ticket_archive(text, bigint, text) from public, anon, authenticated;
revoke all on function public.complete_guild_ticket_archive(text, bigint, boolean, text, text, boolean, text) from public, anon, authenticated;
revoke all on function public.sync_guild_ticket_channel_presence(text, jsonb) from public, anon, authenticated;

grant execute on function public.normalize_ticket_categories_json(jsonb) to service_role;
grant execute on function public.save_guild_ticket_settings(text, text, text, text, text, text, text, jsonb, jsonb, text) to service_role;
grant execute on function public.request_ticket_panel_publish(text, text) to service_role;
grant execute on function public.ack_ticket_panel_publish(text, bigint, boolean, text, text, text) to service_role;
grant execute on function public.begin_guild_ticket_creation(text, text, text, text) to service_role;
grant execute on function public.complete_guild_ticket_creation(text, bigint, boolean, text, text, text, boolean) to service_role;
grant execute on function public.claim_guild_ticket(text, bigint, text, text) to service_role;
grant execute on function public.begin_guild_ticket_archive(text, bigint, text) to service_role;
grant execute on function public.complete_guild_ticket_archive(text, bigint, boolean, text, text, boolean, text) to service_role;
grant execute on function public.sync_guild_ticket_channel_presence(text, jsonb) to service_role;

commit;
