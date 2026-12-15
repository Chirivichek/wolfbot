-- ============================================================================
-- Twitch Chat Tracker — схема Supabase (PostgreSQL)
-- ============================================================================
-- Выполни этот скрипт целиком в Supabase: SQL Editor -> New query -> Run.
-- Скрипт идемпотентен (CREATE ... IF NOT EXISTS / CREATE OR REPLACE), его можно
-- запускать повторно после обновлений.
--
-- Что создаётся:
--   1) chat_viewer_stats     — агрегат по каждому зрителю за всё время (+ стрик)
--   2) chat_stream_sessions  — сводка по каждой сессии стрима (один запуск бота)
--   3) record_viewer_activity(p_username, p_message_delta, p_stream_date, p_seen_at)
--                              — RPC, который дёргает бот: атомарно прибавляет
--                                сообщения и пересчитывает стрик посещаемости
--   4) upsert_stream_session(...) — RPC сводки сессии (upsert по id сессии)
--
-- Логика стрика:
--   стрим каждый календарный день (UTC):
--     - пришёл в день, следующий за last_stream_date  -> current_streak += 1
--     - пришёл в тот же день, что и last_stream_date  -> стрик без изменений,
--       только растёт total_messages / last_seen_at
--     - был перерыв больше дня                        -> current_streak = 1
--   streams_attended увеличивается ровно один раз в день (по p_stream_date).
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 1) Таблица зрителей (агрегат за всё время)
-- ----------------------------------------------------------------------------
create table if not exists public.chat_viewer_stats (
    -- Ник всегда в нижнем регистре: Twitch отдаёт ники в lower-case.
    username          text primary key check (username = lower(username) and length(username) > 0),
    total_messages    bigint      not null default 0 check (total_messages >= 0),
    streams_attended  integer     not null default 0 check (streams_attended >= 0),
    current_streak    integer     not null default 0 check (current_streak >= 0),
    longest_streak    integer     not null default 0 check (longest_streak >= 0),
    last_stream_date  date,                                  -- дата (UTC) последнего стрима, на котором зритель писал
    first_seen_at     timestamptz not null default now(),   -- когда зрителя впервые увидели вообще
    last_seen_at      timestamptz not null default now(),   -- последнее сообщение зрителя
    updated_at        timestamptz not null default now()
);

comment on table public.chat_viewer_stats is
    'Агрегатная статистика зрителей чата Twitch за всё время: сообщения, посещённые стримы и стрик дней подряд.';

create index if not exists chat_viewer_stats_last_seen_idx
    on public.chat_viewer_stats (last_seen_at desc);
create index if not exists chat_viewer_stats_total_messages_idx
    on public.chat_viewer_stats (total_messages desc);
create index if not exists chat_viewer_stats_current_streak_idx
    on public.chat_viewer_stats (current_streak desc);

-- ----------------------------------------------------------------------------
-- 2) Таблица сессий стрима (один запуск бота = одна строка)
-- ----------------------------------------------------------------------------
create table if not exists public.chat_stream_sessions (
    -- id генерирует приложение (Guid) при старте; стабилен при переподключениях,
    -- поэтому повторные flush-ы одной сессии обновляют ту же строку (upsert).
    id                      uuid primary key,
    channel                 text        not null,
    session_date            date        not null,  -- дата старта сессии (UTC)
    started_at              timestamptz not null,
    ended_at                timestamptz,           -- время последнего flush (null до первого)
    total_messages          bigint      not null default 0 check (total_messages >= 0),
    unique_chatters         integer     not null default 0 check (unique_chatters >= 0),
    peak_unique_chatters    integer     not null default 0 check (peak_unique_chatters >= 0),
    -- Топ слов/смайлов/мемов сессии: {"Kappa": 42, "gg": 17, ...}
    top_words               jsonb       not null default '{}'::jsonb,
    created_at              timestamptz not null default now(),
    updated_at              timestamptz not null default now()
);

comment on table public.chat_stream_sessions is
    'Сводка по каждой сессии стрима (один запуск twitch-chat-tracker): сообщения, уникальные чаттеры, топ слов в JSONB.';

create index if not exists chat_stream_sessions_date_idx
    on public.chat_stream_sessions (session_date desc);
create index if not exists chat_stream_sessions_channel_date_idx
    on public.chat_stream_sessions (channel, session_date desc);

-- ----------------------------------------------------------------------------
-- 3) RPC: активность зрителя (прибавление счётчиков + расчёт стрика)
-- ----------------------------------------------------------------------------
-- Вызывается ботом из SupabaseSyncService на каждый flush за каждого зрителя,
-- у которого были сообщения с прошлого flush (дельта, а не кумулятивный тотал).
-- Функция SECURITY DEFINER: работает от владельца (postgres), RLS не мешает.
create or replace function public.record_viewer_activity(
    p_username      text,
    p_message_delta integer,
    p_stream_date   date,
    p_seen_at       timestamptz
)
returns void
language plpgsql
security definer
set search_path = public
as $$
declare
    v_username text := lower(btrim(p_username));
    v_old      public.chat_viewer_stats%rowtype;
    v_is_new_day boolean;
    v_is_consecutive boolean;
    v_new_streak integer;
begin
    if v_username is null or length(v_username) = 0 then
        raise exception 'record_viewer_activity: пустой username';
    end if;
    if p_message_delta is null or p_message_delta < 0 then
        raise exception 'record_viewer_activity: некорректный p_message_delta %', p_message_delta;
    end if;

    -- Блокируем строку (если есть), чтобы конкурентные flush-ы не теряли прибавления.
    select * into v_old
    from public.chat_viewer_stats
    where username = v_username
    for update;

    if not found then
        insert into public.chat_viewer_stats (
            username, total_messages, streams_attended,
            current_streak, longest_streak,
            last_stream_date, first_seen_at, last_seen_at, updated_at
        ) values (
            v_username, p_message_delta, 1,
            1, 1,
            p_stream_date, p_seen_at, p_seen_at, now()
        );
        return;
    end if;

    v_is_new_day      := v_old.last_stream_date is null or v_old.last_stream_date < p_stream_date;
    v_is_consecutive  := v_old.last_stream_date = p_stream_date - 1;

    v_new_streak := case
        when not v_is_new_day   then v_old.current_streak  -- уже считали этот стрим сегодня
        when v_is_consecutive   then v_old.current_streak + 1
        else 1                                             -- перерыв больше дня — стрик с нуля
    end;

    update public.chat_viewer_stats set
        total_messages   = total_messages + p_message_delta,
        streams_attended = streams_attended + (case when v_is_new_day then 1 else 0 end),
        current_streak   = v_new_streak,
        longest_streak   = greatest(longest_streak, v_new_streak),
        last_stream_date = greatest(last_stream_date, p_stream_date),
        last_seen_at     = greatest(last_seen_at, p_seen_at),
        updated_at       = now()
    where username = v_username;
end;
$$;

comment on function public.record_viewer_activity(text, integer, date, timestamptz) is
    'Атомарно прибавляет p_message_delta к total_messages зрителя и пересчитывает стрик посещаемости по дате стрима.';

-- ----------------------------------------------------------------------------
-- 4) RPC: upsert сводки сессии стрима
-- ----------------------------------------------------------------------------
create or replace function public.upsert_stream_session(
    p_session_id           uuid,
    p_channel              text,
    p_session_date         date,
    p_started_at           timestamptz,
    p_ended_at             timestamptz,
    p_total_messages       bigint,
    p_unique_chatters      integer,
    p_peak_unique_chatters integer,
    p_top_words            jsonb
)
returns void
language plpgsql
security definer
set search_path = public
as $$
begin
    insert into public.chat_stream_sessions (
        id, channel, session_date, started_at, ended_at,
        total_messages, unique_chatters, peak_unique_chatters, top_words
    ) values (
        p_session_id, p_channel, p_session_date, p_started_at, p_ended_at,
        coalesce(p_total_messages, 0), coalesce(p_unique_chatters, 0),
        coalesce(p_peak_unique_chatters, 0), coalesce(p_top_words, '{}'::jsonb)
    )
    on conflict (id) do update set
        channel              = excluded.channel,
        session_date         = excluded.session_date,
        started_at           = excluded.started_at,
        ended_at             = excluded.ended_at,
        total_messages       = excluded.total_messages,
        unique_chatters      = excluded.unique_chatters,
        peak_unique_chatters = excluded.peak_unique_chatters,
        top_words            = excluded.top_words,
        updated_at           = now();
end;
$$;

comment on function public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb) is
    'Создаёт или обновляет сводку сессии стрима по её id (бот шлёт её на каждый flush).';

-- ----------------------------------------------------------------------------
-- 5) Права доступа и RLS
-- ----------------------------------------------------------------------------
-- ВАЖНО про ключи:
--  * service_role key обходит RLS полностью -> политики ниже на него не влияют,
--    и он один даёт боту полный доступ к RPC выше. Его НЕЛЬЗЯ светить публично.
--  * anon key работает через RLS: для него нужны политики ниже. anonKey при этом
--    безопасно публиковать в клиентских приложениях, но он даёт доступ только
--    в рамках заданных политик.
-- Рекомендация для этого бота (он запускается только на своих устройствах):
-- используй service_role и держи репозиторий приватным, .env — в .gitignore.

alter table public.chat_viewer_stats    enable row level security;
alter table public.chat_stream_sessions enable row level security;

-- Чтение: разрешаем всем ролям (статистика чата — публичная по смыслу).
-- Прямые INSERT/UPDATE в таблицы закрыты: писать можно только через RPC-функции.
drop policy if exists "viewer_stats read"  on public.chat_viewer_stats;
drop policy if exists "sessions read"     on public.chat_stream_sessions;

create policy "viewer_stats read"
    on public.chat_viewer_stats for select
    to anon, authenticated, service_role
    using (true);

create policy "sessions read"
    on public.chat_stream_sessions for select
    to anon, authenticated, service_role
    using (true);

-- Прямая запись в таблицы — только service_role (например, для ручных исправлений
-- из SQL Editor / Table Editor ты и так работаешь от postgres).
drop policy if exists "viewer_stats write service_role" on public.chat_viewer_stats;
drop policy if exists "sessions write service_role"     on public.chat_stream_sessions;

create policy "viewer_stats write service_role"
    on public.chat_viewer_stats for all
    to service_role
    using (true) with check (true);

create policy "sessions write service_role"
    on public.chat_stream_sessions for all
    to service_role
    using (true) with check (true);

-- Выполнение RPC: бот ходит с apikey = anon или service_role.
grant execute on function public.record_viewer_activity(text, integer, date, timestamptz)
    to anon, authenticated, service_role;
grant execute on function public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb)
    to anon, authenticated, service_role;

-- ----------------------------------------------------------------------------
-- 6) Полезные проверки после установки (необязательные запросы для SQL Editor)
-- ----------------------------------------------------------------------------
-- Топ зрителей по сообщениям:
--   select username, total_messages, streams_attended, current_streak, longest_streak, last_seen_at
--   from public.chat_viewer_stats order by total_messages desc limit 20;
--
-- Самые преданные (текущий стрик):
--   select username, current_streak, longest_streak, streams_attended
--   from public.chat_viewer_stats order by current_streak desc, total_messages desc limit 20;
--
-- Последние сессии:
--   select session_date, channel, total_messages, unique_chatters, peak_unique_chatters, top_words
--   from public.chat_stream_sessions order by started_at desc limit 10;
--
-- TODO(масштаб): если чат станет очень большим, добавь batch-RPC вида
-- record_viewer_activity_batch(p_deltas jsonb), принимающий массив всех дельт
-- flush-а одним запросом — это уменьшит число HTTP-запросов с p_message_delta
-- на каждый flush с одного на зрителя до одного на flush.
