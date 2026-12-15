-- ============================================================================
-- Twitch Chat Tracker — схема Supabase (PostgreSQL)
-- ============================================================================
-- Выполни этот скрипт целиком в Supabase: SQL Editor -> New query -> Run.
-- Скрипт ИДЕМПОТЕНТЕН: CREATE TABLE/INDEX ... IF NOT EXISTS, колонки достраиваются
-- через ALTER TABLE ... ADD COLUMN IF NOT EXISTS, функции — CREATE OR REPLACE,
-- политики пересоздаются через DROP IF EXISTS + CREATE. Его можно (и нужно)
-- запускать повторно после обновлений схемы — данные не пострадают.
--
-- Что создаётся:
--   1) chat_viewer_stats     — агрегат по каждому зрителю за всё время:
--                              сообщения и символы, стримы, СТРИК ПО ПРОВЕДЁННЫМ
--                              СТРИМАМ канала (не по календарным дням!), роли,
--                              display_name, сколько раз был "первым в чате"
--   2) chat_stream_sessions  — сводка по каждой сессии стрима (один запуск бота):
--                              сообщения, уникальные, пик, топ слов, первый чаттер,
--                              caps/вопросы, активность по часам, счётчик мемов,
--                              пульс эфира (5-мин бакеты), эмоциональный радар,
--                              упоминания — всё, что нужно фронту /analytics
--                              одним запросом из одной строки сессии
--   3) record_viewer_activity_batch(p_channel, p_stream_date, p_seen_at, p_deltas)
--                              — ОСНОВНОЙ RPC бота: все зрители flush-а одним
--                                вызовом (1 HTTP-запрос вместо N)
--   4) record_viewer_activity(...) — одиночный адаптер поверх batch (ручные вызовы)
--   5) upsert_stream_session(...) — RPC сводки сессии (upsert по id сессии)
--
-- Логика "честного" стрика (по стримам канала, а не по дням):
--   v_prev_stream_date := максимальная session_date < p_stream_date для канала
--   (предыдущий ПРОВЕДЁННЫЙ стрим, уже сохранённый в chat_stream_sessions;
--    бот шлёт зрителей batch-вызовом до upsert текущей сессии, а строгое "<"
--    защищает и при обратном порядке).
--     - last_stream_date = p_stream_date      -> тот же стрим: стрик и attended без изменений
--     - v_prev_stream_date is null            -> предыдущих стримов не было: streak + 1
--     - last_stream_date >= v_prev_stream_date-> зритель был на прошлом стриме
--                                                (ни одного не пропустил): streak + 1
--     - иначе                                  -> пропустил прошлый стрим: streak = 1
--   streams_attended растёт ровно один раз на новый для зрителя стрим.
--   Пример: стримы раз в неделю — зритель на всех подряд получит стрик 1,2,3...,
--   а календарная логика "дней подряд" дала бы вечный сброс в 1.
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 1) Таблица зрителей (агрегат за всё время)
-- ----------------------------------------------------------------------------
create table if not exists public.chat_viewer_stats (
    -- Ник всегда в нижнем регистре: Twitch отдаёт ники в lower-case.
    username          text primary key check (username = lower(username) and length(username) > 0),
    display_name      text,                                  -- последнее виденное отображаемое имя (тег display-name)
    total_messages    bigint      not null default 0 check (total_messages >= 0),
    total_characters  bigint      not null default 0 check (total_characters >= 0),
    streams_attended  integer     not null default 0 check (streams_attended >= 0),
    current_streak    integer     not null default 0 check (current_streak >= 0),
    longest_streak    integer     not null default 0 check (longest_streak >= 0),
    first_chat_count  integer     not null default 0 check (first_chat_count >= 0),  -- сколько раз был первым в чате сессии
    is_subscriber     boolean     not null default false,  -- последняя известная роль подписчика
    is_moderator      boolean     not null default false,  -- последняя известная роль модератора
    last_stream_date  date,                                  -- дата (UTC) последнего стрима, на котором зритель писал
    first_seen_at     timestamptz not null default now(),
    last_seen_at      timestamptz not null default now(),
    updated_at        timestamptz not null default now()
);

-- Достройка колонок для уже существующих таблиц (идемпотентно).
alter table public.chat_viewer_stats add column if not exists display_name     text;
alter table public.chat_viewer_stats add column if not exists total_characters bigint      not null default 0 check (total_characters >= 0);
alter table public.chat_viewer_stats add column if not exists first_chat_count integer     not null default 0 check (first_chat_count >= 0);
alter table public.chat_viewer_stats add column if not exists is_subscriber    boolean     not null default false;
alter table public.chat_viewer_stats add column if not exists is_moderator     boolean     not null default false;

comment on table public.chat_viewer_stats is
    'Агрегатная статистика зрителей чата Twitch за всё время: сообщения и символы, посещённые стримы, честный стрик по стримам канала, роли, первый-в-чате.';
comment on column public.chat_viewer_stats.current_streak is
    'Число ПОДРЯД посещённых стримов канала (без пропусков), а не календарных дней подряд.';
comment on column public.chat_viewer_stats.first_chat_count is
    'Сколько раз зритель отправил самое первое сообщение сессии стрима.';

create index if not exists chat_viewer_stats_last_seen_idx
    on public.chat_viewer_stats (last_seen_at desc);
create index if not exists chat_viewer_stats_total_messages_idx
    on public.chat_viewer_stats (total_messages desc);
create index if not exists chat_viewer_stats_current_streak_idx
    on public.chat_viewer_stats (current_streak desc);
create index if not exists chat_viewer_stats_first_chat_idx
    on public.chat_viewer_stats (first_chat_count desc);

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
    -- Топ слов/смайлов сессии: {"Kappa": 42, "gg": 17, ...}
    top_words               jsonb       not null default '{}'::jsonb,
    -- Расширенная аналитика сессии (для сайта):
    first_chatter_username  text,                  -- ник автора самого первого сообщения сессии
    caps_messages           bigint      not null default 0 check (caps_messages >= 0),       -- сообщений ЗАГЛАВНЫМИ (>70% букв, длина >= 4)
    questions_count         bigint      not null default 0 check (questions_count >= 0),     -- сообщений со знаком '?'
    hourly_activity         jsonb       not null default '{}'::jsonb,  -- {"18": 120, "19": 450} по часам UTC
    meme_counts             jsonb       not null default '{}'::jsonb,  -- вхождения мемов из TRACKED_MEMES
    -- Визуальная аналитика для фронта /analytics (график пульса, радар настроения):
    timeline_buckets        jsonb       not null default '[]'::jsonb,  -- [{"minuteOffset":0,"timestampUtc":"...","messages":42,"uniqueChatters":9,"topWord":"вуф"},...] непустые 5-мин отрезки от старта
    mood_stats              jsonb       not null default '{}'::jsonb,  -- {"laughter":12,"hype":30,"curiosity":8,"love":5,"copypasta":2}
    mentions_count          bigint      not null default 0 check (mentions_count >= 0),  -- сообщений с @упоминанием
    created_at              timestamptz not null default now(),
    updated_at              timestamptz not null default now()
);

-- Достройка колонок для уже существующих таблиц (идемпотентно).
alter table public.chat_stream_sessions add column if not exists first_chatter_username text;
alter table public.chat_stream_sessions add column if not exists caps_messages         bigint not null default 0 check (caps_messages >= 0);
alter table public.chat_stream_sessions add column if not exists questions_count        bigint not null default 0 check (questions_count >= 0);
alter table public.chat_stream_sessions add column if not exists hourly_activity        jsonb  not null default '{}'::jsonb;
alter table public.chat_stream_sessions add column if not exists meme_counts            jsonb  not null default '{}'::jsonb;
alter table public.chat_stream_sessions add column if not exists timeline_buckets       jsonb  not null default '[]'::jsonb;
alter table public.chat_stream_sessions add column if not exists mood_stats             jsonb  not null default '{}'::jsonb;
alter table public.chat_stream_sessions add column if not exists mentions_count         bigint not null default 0 check (mentions_count >= 0);

comment on table public.chat_stream_sessions is
    'Сводка по каждой сессии стрима (один запуск twitch-chat-tracker): сообщения, уникальные и пик чаттеров, топ слов, первый чаттер, caps/вопросы, часы и мемы, пульс эфира (5-мин бакеты), эмоциональный радар и упоминания в JSONB — вся визуальная аналитика /analytics в одной строке.';

comment on column public.chat_stream_sessions.timeline_buckets is
    'Массив непустых 5-минутных бакетов от старта сессии [{minuteOffset,timestampUtc,messages,uniqueChatters,topWord}], сортировка по minuteOffset.';
comment on column public.chat_stream_sessions.mood_stats is
    'Эмоциональный радар стрима {laughter,hype,curiosity,love,copypasta}: сообщения по категориям (одно сообщение может попасть в несколько).';
comment on column public.chat_stream_sessions.mentions_count is
    'Сколько сообщений сессии содержат хотя бы одно упоминание @ник.';

create index if not exists chat_stream_sessions_date_idx
    on public.chat_stream_sessions (session_date desc);
create index if not exists chat_stream_sessions_channel_date_idx
    on public.chat_stream_sessions (channel, session_date desc);

-- ----------------------------------------------------------------------------
-- 3) RPC (ОСНОВНОЙ): batch-активность всех зрителей flush-а одним вызовом
-- ----------------------------------------------------------------------------
-- p_deltas — JSONB-массив объектов (ключи нижним регистром):
--   [{ "username": "alice", "display_name": "Alice", "message_delta": 3,
--      "chars_delta": 42, "is_subscriber": true, "is_moderator": false,
--      "is_first_chatter": true, "seen_at": "2026-01-01T18:05:00Z" }, ...]
-- "seen_at" необязателен: если поля нет — используется общий p_seen_at.
-- Функция SECURITY DEFINER: работает от владельца (postgres), RLS не мешает.
create or replace function public.record_viewer_activity_batch(
    p_channel     text,
    p_stream_date date,
    p_seen_at     timestamptz,
    p_deltas      jsonb
)
returns void
language plpgsql
security definer
set search_path = public
as $$
declare
    v_channel          text := lower(btrim(coalesce(p_channel, '')));
    v_prev_stream_date date;
    d                    jsonb;
    v_old                public.chat_viewer_stats%rowtype;
    v_username           text;
    v_display_name       text;
    v_message_delta      bigint;
    v_chars_delta        bigint;
    v_is_subscriber      boolean;
    v_is_moderator       boolean;
    v_is_first_chatter   boolean;
    v_seen_at            timestamptz;
    v_is_new_stream      boolean;
    v_new_streak         integer;
begin
    if p_deltas is null or jsonb_typeof(p_deltas) <> 'array' then
        raise exception 'record_viewer_activity_batch: p_deltas должен быть JSONB-массивом';
    end if;
    if jsonb_array_length(p_deltas) = 0 then
        return;
    end if;

    -- Дата предыдущего ПРОВЕДЁННОГО стрима этого канала — база честного стрика:
    -- считаем один раз на весь batch (текущая сессия сюда не попадает из-за строгого "<").
    select max(session_date) into v_prev_stream_date
    from public.chat_stream_sessions
    where channel = v_channel
      and session_date < p_stream_date;

    for d in select value from jsonb_array_elements(p_deltas) loop
        v_username := lower(btrim(coalesce(d ->> 'username', '')));
        if v_username = '' then
            raise warning 'record_viewer_activity_batch: пропуск дельты с пустым username: %', d;
            continue;
        end if;

        v_message_delta    := coalesce((d ->> 'message_delta')::bigint, 0);
        v_chars_delta      := greatest(coalesce((d ->> 'chars_delta')::bigint, 0), 0);
        v_display_name     := nullif(btrim(coalesce(d ->> 'display_name', '')), '');
        v_is_subscriber    := nullif(d ->> 'is_subscriber', '')::boolean;
        v_is_moderator     := nullif(d ->> 'is_moderator', '')::boolean;
        v_is_first_chatter := coalesce(nullif(d ->> 'is_first_chatter', '')::boolean, false);
        v_seen_at          := coalesce(nullif(d ->> 'seen_at', '')::timestamptz, p_seen_at, now());

        if v_message_delta < 0 then
            raise warning 'record_viewer_activity_batch: пропуск % с отрицательным message_delta %', v_username, v_message_delta;
            continue;
        end if;

        -- Блокируем строку (если есть), чтобы конкурентные flush-ы не теряли прибавления.
        select * into v_old
        from public.chat_viewer_stats
        where username = v_username
        for update;

        if not found then
            insert into public.chat_viewer_stats (
                username, display_name, is_subscriber, is_moderator,
                total_messages, total_characters, streams_attended,
                current_streak, longest_streak, first_chat_count,
                last_stream_date, first_seen_at, last_seen_at, updated_at
            ) values (
                v_username, coalesce(v_display_name, v_username),
                coalesce(v_is_subscriber, false), coalesce(v_is_moderator, false),
                v_message_delta, v_chars_delta, 1,
                1, 1, case when v_is_first_chatter then 1 else 0 end,
                p_stream_date, v_seen_at, v_seen_at, now()
            );
            continue;
        end if;

        -- Стрик по стримам канала:
        --   тот же стрим (или устаревший/дублирующий flush с прошлой датой) -> без изменений;
        --   предыдущих стримов у канала не было (v_prev is null)           -> +1;
        --   зритель был на прошлом стриме (last >= v_prev)                 -> +1;
        --   иначе пропустил прошлый стрим                                 -> сброс в 1.
        v_is_new_stream := v_old.last_stream_date is null
                        or v_old.last_stream_date < p_stream_date;

        v_new_streak := case
            when not v_is_new_stream                     then v_old.current_streak
            when v_prev_stream_date is null              then v_old.current_streak + 1
            when v_old.last_stream_date >= v_prev_stream_date then v_old.current_streak + 1
            else 1
        end;

        update public.chat_viewer_stats set
            display_name     = coalesce(v_display_name, display_name),
            is_subscriber    = coalesce(v_is_subscriber, is_subscriber),
            is_moderator     = coalesce(v_is_moderator, is_moderator),
            total_messages   = total_messages + v_message_delta,
            total_characters = total_characters + v_chars_delta,
            streams_attended = streams_attended + (case when v_is_new_stream then 1 else 0 end),
            current_streak   = v_new_streak,
            longest_streak   = greatest(longest_streak, v_new_streak),
            first_chat_count = first_chat_count + (case when v_is_first_chatter then 1 else 0 end),
            last_stream_date = greatest(last_stream_date, p_stream_date),
            first_seen_at    = least(first_seen_at, v_seen_at),
            last_seen_at     = greatest(last_seen_at, v_seen_at),
            updated_at       = now()
        where username = v_username;
    end loop;
end;
$$;

comment on function public.record_viewer_activity_batch(text, date, timestamptz, jsonb) is
    'Batch-вариант record_viewer_activity: все дельты зрителей flush-а одним вызовом; стрик считается по предыдущим стримам канала из chat_stream_sessions.';

-- ----------------------------------------------------------------------------
-- 4) RPC: одиночная активность зрителя (тонкий адаптер поверх batch)
-- ----------------------------------------------------------------------------
-- ВНИМАНИЕ: у старой версии функции была другая сигнатура
-- (text, integer, date, timestamptz) — в PostgreSQL это была бы ОТДЕЛЬНАЯ функция,
-- поэтому старую сначала удаляем, иначе PostgREST получил бы перегрузку и неоднозначность.
drop function if exists public.record_viewer_activity(text, integer, date, timestamptz);

create or replace function public.record_viewer_activity(
    p_channel          text,
    p_username         text,
    p_display_name     text,
    p_message_delta    integer,
    p_chars_delta      bigint,
    p_is_subscriber    boolean,
    p_is_moderator     boolean,
    p_is_first_chatter boolean,
    p_stream_date      date,
    p_seen_at          timestamptz
)
returns void
language plpgsql
security definer
set search_path = public
as $$
begin
    perform public.record_viewer_activity_batch(
        p_channel,
        p_stream_date,
        p_seen_at,
        jsonb_build_array(jsonb_build_object(
            'username',         p_username,
            'display_name',     p_display_name,
            'message_delta',    p_message_delta,
            'chars_delta',      p_chars_delta,
            'is_subscriber',    p_is_subscriber,
            'is_moderator',     p_is_moderator,
            'is_first_chatter', p_is_first_chatter,
            'seen_at',          p_seen_at
        ))
    );
end;
$$;

comment on function public.record_viewer_activity(text, text, text, integer, bigint, boolean, boolean, boolean, date, timestamptz) is
    'Одиночная версия batch-RPC для ручных вызовов из SQL Editor; бот использует record_viewer_activity_batch.';

-- ----------------------------------------------------------------------------
-- 5) RPC: upsert сводки сессии стрима
-- ----------------------------------------------------------------------------
-- Аналогично: сначала удаляем СТАРЫЕ сигнатуры (10 и 14 аргументов версий прошлых
-- схем), чтобы не плодить перегрузки, от которых страдает разрешение имён в PostgREST.
-- У новой версии последние три параметра — с DEFAULT, поэтому старые вызовы
-- с 14 аргументами (без пульса/радара/упоминаний) продолжают работать:
-- новые колонки просто получат значения по умолчанию.
drop function if exists public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb);
drop function if exists public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb, text, bigint, bigint, jsonb, jsonb);

create or replace function public.upsert_stream_session(
    p_session_id              uuid,
    p_channel                 text,
    p_session_date            date,
    p_started_at              timestamptz,
    p_ended_at                timestamptz,
    p_total_messages          bigint,
    p_unique_chatters         integer,
    p_peak_unique_chatters    integer,
    p_top_words               jsonb,
    p_first_chatter_username  text,
    p_caps_messages           bigint,
    p_questions_count         bigint,
    p_hourly_activity         jsonb,
    p_meme_counts             jsonb,
    -- Визуальная аналитика (добавлены в конце с DEFAULT = обратная совместимость
    -- со старыми 14-аргументными вызовами, в том числе из C# старых версий).
    p_timeline_buckets        jsonb  default '[]'::jsonb,
    p_mood_stats              jsonb  default '{}'::jsonb,
    p_mentions_count          bigint default 0
)
returns void
language plpgsql
security definer
set search_path = public
as $$
begin
    insert into public.chat_stream_sessions (
        id, channel, session_date, started_at, ended_at,
        total_messages, unique_chatters, peak_unique_chatters, top_words,
        first_chatter_username, caps_messages, questions_count,
        hourly_activity, meme_counts,
        timeline_buckets, mood_stats, mentions_count
    ) values (
        p_session_id, p_channel, p_session_date, p_started_at, p_ended_at,
        coalesce(p_total_messages, 0), coalesce(p_unique_chatters, 0),
        coalesce(p_peak_unique_chatters, 0), coalesce(p_top_words, '{}'::jsonb),
        p_first_chatter_username, coalesce(p_caps_messages, 0),
        coalesce(p_questions_count, 0),
        coalesce(p_hourly_activity, '{}'::jsonb), coalesce(p_meme_counts, '{}'::jsonb),
        coalesce(p_timeline_buckets, '[]'::jsonb), coalesce(p_mood_stats, '{}'::jsonb),
        coalesce(p_mentions_count, 0)
    )
    on conflict (id) do update set
        channel                 = excluded.channel,
        session_date            = excluded.session_date,
        started_at              = excluded.started_at,
        ended_at                = excluded.ended_at,
        total_messages          = excluded.total_messages,
        unique_chatters         = excluded.unique_chatters,
        peak_unique_chatters    = excluded.peak_unique_chatters,
        top_words               = excluded.top_words,
        first_chatter_username  = excluded.first_chatter_username,
        caps_messages           = excluded.caps_messages,
        questions_count         = excluded.questions_count,
        hourly_activity         = excluded.hourly_activity,
        meme_counts             = excluded.meme_counts,
        timeline_buckets        = excluded.timeline_buckets,
        mood_stats              = excluded.mood_stats,
        mentions_count          = excluded.mentions_count,
        updated_at              = now();
end;
$$;

comment on function public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb, text, bigint, bigint, jsonb, jsonb, jsonb, jsonb, bigint) is
    'Создаёт или обновляет сводку сессии стрима по её id, включая расширенную и визуальную аналитику (пульс эфира, эмоциональный радар, упоминания). Последние 3 параметра с DEFAULT — старые вызовы без них работают.';

-- ----------------------------------------------------------------------------
-- 6) Права доступа и RLS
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

-- Прямая запись в таблицы — только service_role (например, для ручной правки
-- из SQL Editor ты и так работаешь от postgres).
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
grant execute on function public.record_viewer_activity_batch(text, date, timestamptz, jsonb)
    to anon, authenticated, service_role;
grant execute on function public.record_viewer_activity(text, text, text, integer, bigint, boolean, boolean, boolean, date, timestamptz)
    to anon, authenticated, service_role;
grant execute on function public.upsert_stream_session(uuid, text, date, timestamptz, timestamptz, bigint, integer, integer, jsonb, text, bigint, bigint, jsonb, jsonb, jsonb, jsonb, bigint)
    to anon, authenticated, service_role;

-- ----------------------------------------------------------------------------
-- 7) Полезные проверки после установки (необязательные запросы для SQL Editor)
-- ----------------------------------------------------------------------------
-- Топ зрителей по сообщениям:
--   select username, display_name, total_messages, total_characters, streams_attended,
--          current_streak, longest_streak, first_chat_count, is_subscriber, is_moderator, last_seen_at
--   from public.chat_viewer_stats order by total_messages desc limit 20;
--
-- Самые преданные (текущий стрик по стримам):
--   select username, current_streak, longest_streak, streams_attended, total_messages
--   from public.chat_viewer_stats order by current_streak desc, total_messages desc limit 20;
--
-- Чемпионы "первый в чате":
--   select username, display_name, first_chat_count from public.chat_viewer_stats
--   order by first_chat_count desc limit 20;
--
-- Последние сессии с расширенной аналитикой:
--   select session_date, channel, total_messages, unique_chatters, peak_unique_chatters,
--          first_chatter_username, caps_messages, questions_count, hourly_activity, meme_counts, top_words
--   from public.chat_stream_sessions order by started_at desc limit 10;
--
-- Данные для графиков /analytics (одна строка сессии — без дополнительных запросов):
--   select session_date,
--          timeline_buckets,           -- [{minuteOffset,timestampUtc,messages,uniqueChatters,topWord}] график пульса эфира
--          mood_stats,                 -- {laughter,hype,curiosity,love,copypasta} эмоциональный радар
--          mentions_count,
--          hourly_activity, meme_counts, top_words
--   from public.chat_stream_sessions order by started_at desc limit 10;
--
-- ----------------------------------------------------------------------------
-- Примечание про идемпотентность синхронизации:
-- batch-RPC атомарен внутри транзакции, но повторная отправка той же дельты
-- после потерянного HTTP-ответа прибавит счётчики второй раз (семантика
-- at-least-once, дельты в C# помечаются только после успешной отправки).
-- Если понадобится строго ровно-один-раз — следующим шагом стоит добавить
-- таблицу принятых дельт с ключом (session_id, username, synced_up_to) и проверку в batch.
-- ----------------------------------------------------------------------------
