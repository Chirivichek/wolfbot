# PROJECT_STATUS — twitch-chat-tracker

## Назначение

Консольный бот на C# / .NET: в анонимном read-only режиме подключается к публичному
Twitch IRC (`irc.chat.twitch.tv:6667`), считает активность чата в памяти во время
стрима и периодически сбрасывает статистику в Supabase (PostgreSQL через PostgREST RPC).
Запуск — только на время стримов, локально на ПК или телефоне (Android/Termux).

## Архитектура

```
Twitch IRC (irc.chat.twitch.tv:6667)
   │  PRIVMSG (+ IRCv3-теги), PING -> PONG
   ▼
Services/TwitchIrcListener.cs  (транспорт: подключение, парсинг, раздача сообщений;
   │                             сам реализует IChatSender для ответов в чат)
   │  TwitchChatMessage ──► Handlers/* последовательно, с изоляцией ошибок
   ▼
Handlers/StatsMessageHandler.cs ──► ConcurrentDictionary<string, ViewerSessionStats>
   │  + счётчики слов/смайлов, минутные бакеты пика, кольцевой буфер последних 30 сообщений
   │  GetPendingDeltas() / CreateSnapshot()
   ▼
Services/SupabaseSyncService.cs ──► PostgREST RPC (HttpClient, apikey + Bearer)
   │                                  record_viewer_activity_batch (1 POST за flush) / upsert_stream_session
   ▼
Supabase (PostgreSQL)                или, в DryRun-режиме, session_backup.json
```

- `Program.cs` — точка входа (composition root): загрузка конфига, регистрация
  обработчиков, запуск слушателя, `PeriodicTimer`-цикл синхронизации,
  обработка Ctrl+C с финальным flush. Новые обработчики (!команды, LLM)
  добавляются только сюда, в массив `IChatMessageHandler[]`.
- `Configuration/BotConfig.cs` — настройки из переменных окружения и локального
  `.env` (собственный мини-парсер, без зависимостей; env перекрывает `.env`).
- `Models/TwitchChatMessage.cs` — одно входящее сообщение чата: канал, логин,
  отображаемое имя, текст, время (UTC), роли broadcaster/moderator/subscriber
  и удобные производные для команд (`IsCommand`, `CommandName`, `CommandArguments`).
- `Models/ChatStatsModels.cs` — модели сессии зрителя и сводки сессии стрима,
  включая механизм дельт (`LastSyncedCount`).
- `Handlers/IChatMessageHandler.cs` — контракт расширения: `HandleAsync(message, sender, ct)`.
  Вызываются последовательно в потоке чтения; исключение одного обработчика
  логируется и не мешает остальным. Долгие операции (LLM) внутри `HandleAsync`
  делать нельзя — обработчик сам ставит их в очередь/Task.Run.
- `Handlers/StatsMessageHandler.cs` — первый обработчик: вся статистика сессии
  (сообщения и символы по зрителям с актуальными display-name и sticky-ролями,
  уникальные, пик/мин, топ слов) + живой лог и мини-сводка
  + потокобезопасный кольцевой буфер последних 30 сообщений (`RecentMessages`) —
  готовый контекст для будущего LLM-обработчика. Расширенные метрики сессии:
  первый чаттер (`FirstChatterUsername`, флаг уходит в дельте ровно один раз),
  caps-сообщения (>70% букв в верхнем регистре, длина ≥ 4), сообщения с '?',
  активность по часам UTC и мемы из `TRACKED_MEMES`.
- `Services/TwitchIrcListener.cs` — TCP/IRC-клиент на чистом BCL: авторизация
  (`PASS SCHMOOPIIE`/`NICK justinfanXXXXX` анонимно или `BOT_USERNAME`+`BOT_OAUTH_TOKEN`,
  если заданы), `CAP REQ :twitch.tv/tags` для IRCv3-тегов, `JOIN`, авто-`PONG`,
  парсинг `PRIVMSG` с тегами (display-name, badges, mod, subscriber, tmi-sent-ts;
  без тегов — fallback: broadcaster по равенству логина каналу), раздача сообщения
  обработчикам, reconnect с экспоненциальной паузой 1с→60с.
- `Services/IChatSender.cs` (+ реализация в `TwitchIrcListener`) — отправка
  `PRIVMSG #{channel} :{text}` (сериализация записей семафором, вырезание CR/LF,
  лимит 500 символов). В анонимном режиме вместо отправки — лог
  `[ReadOnly] Пропущена отправка в чат: ...`, обработчики режима не знают.
- `Services/SupabaseSyncService.cs` — раз в `FLUSH_INTERVAL_SECONDS` отправляет одним
  batch-POST дельты всех зрителей (`record_viewer_activity_batch`: username,
  display_name, message_delta, chars_delta, роли, is_first_chatter, seen_at)
  и следом сводку сессии (`upsert_stream_session`, включая расширенную аналитику);
  при отсутствии настроек Supabase пишет DryRun-бэкап `session_backup.json`;
  сетевые ошибки не роняют процесс (дельты уйдут следующим flush-ем).

Только стандартная библиотека .NET: сторонних пакетов нет, поэтому проект
собирается и запускается в Termux и в self-contained режиме.

## Структура классов

| Класс | Ответственность |
|---|---|
| `BotConfig` | Канал, URL/ключ Supabase, интервал flush, `AUTO_EXIT_WHEN_OFFLINE`, опциональный аккаунт бота (`BOT_USERNAME`/`BOT_OAUTH_TOKEN`), `TRACKED_MEMES`; чтение env + `.env` |
| `TwitchChatMessage` | Входящее PRIVMSG: канал, логин, display-name, текст, время UTC, роли (broadcaster/moderator/subscriber), производные для !команд |
| `IChatMessageHandler` | Контракт обработчика: `HandleAsync(message, sender, ct)`; сюда подключаются статистика, !команды, LLM |
| `StatsMessageHandler` | Статистика сессии (зрители+символы+роли, слова, пик/мин), кольцевой буфер 30 сообщений, первый чаттер, caps/вопросы/часы UTC/мемы, живой лог; источник дельт/снимка для синка |
| `IChatSender` | Отправка PRIVMSG в канал; реализация в `TwitchIrcListener` (реальная или ReadOnly-лог) |
| `ViewerSessionStats` | Ник, display-name, `MessageCount`/`CharacterCount`, sticky-роли, `FirstSeenUtc`/`LastSeenUtc`, счётчики отправленного; потокобезопасно (Interlocked) |
| `ViewerDeltaEntry` | Дельта зрителя с прошлого flush: сообщения, символы, display-name, роли, `IsFirstChatter`, `seen_at` (то, что уходит в batch-RPC) |
| `StreamSessionSummary` | ID и дата сессии, канал, всего сообщений, уникальных чаттеров, пик/мин, топ слов (JSONB), первый чаттер, caps, вопросы, `hourly_activity`/`meme_counts` (JSONB) |
| `TwitchIrcListener` | Транспорт: подключение/переподключение к IRC, CAP REQ тегов, парсинг PRIVMSG+тегов, раздача обработчикам, отправка PRIVMSG |
| `SupabaseSyncService` | PostgREST-вызовы RPC, DryRun-бэкап, пометка дельт только после успешной отправки |

## Схема Supabase (`supabase_schema.sql`)

Выполняется вручную в Supabase SQL Editor (идемпотентна).

- **`chat_viewer_stats`** — ник (PK, lower-case), `display_name`, `total_messages`,
  `total_characters`, `streams_attended`, `current_streak`, `longest_streak`,
  `first_chat_count`, `is_subscriber`, `is_moderator`, `last_stream_date`,
  `first_seen_at`, `last_seen_at`, `updated_at`.
- **`chat_stream_sessions`** — `id` (UUID сессии из приложения, PK), `channel`,
  `session_date`, `started_at`, `ended_at`, `total_messages`, `unique_chatters`,
  `peak_unique_chatters`, `top_words` (JSONB), `first_chatter_username`,
  `caps_messages`, `questions_count`, `hourly_activity`/`meme_counts` (JSONB), timestamps.
- **RPC `record_viewer_activity_batch(p_channel, p_stream_date, p_seen_at, p_deltas)`** —
  основной путь бота: все дельты flush-а одним вызовом; атомарно прибавляет
  сообщения/символы/роли/display_name/`first_chat_count` (с блокировкой строки
  на зрителя) и пересчитывает **честный стрик по проведённым стримам канала**:
  предыдущий стрим = `max(session_date) < p_stream_date` из `chat_stream_sessions`;
  тот же стрим → стрик без изменений; не пропустил прошлый стрим (или прошлых
  не было) → streak+1; пропустил → streak=1. Для нового зрителя создаёт строку.
- **RPC `record_viewer_activity(...)`** — одиночный адаптер поверх batch для ручных
  вызовов (старая 4-аргументная сигнатура удаляется `DROP FUNCTION IF EXISTS`).
- **RPC `upsert_stream_session(...)`** — создание/обновление сводки сессии по её id
  с расширенной аналитикой (старая сигнатура также удаляется перед созданием новой).
- Схема полностью идемпотентна (`ADD COLUMN IF NOT EXISTS`, `CREATE OR REPLACE`,
  пересоздание политик); проверено двойным применением на PostgreSQL 16 + сценарием
  стриков (недельные стримы, пропуск, повторный flush в тот же день).
- RLS включён: чтение разрешено `anon/authenticated/service_role`, прямая запись —
  только `service_role`; RPC — `SECURITY DEFINER`, доступны по ключу бота.

## Конфигурация

Шаблон — `.env.example` → скопировать в `.env` (не коммитить):

- `TWITCH_CHANNEL=neromorwolfy`
- `SUPABASE_URL`, `SUPABASE_KEY` (или `SUPABASE_SERVICE_ROLE_KEY` / `SUPABASE_ANON_KEY`)
- `FLUSH_INTERVAL_SECONDS=120`
- `AUTO_EXIT_WHEN_OFFLINE=false`
- `BOT_USERNAME`, `BOT_OAUTH_TOKEN` — необязательно: если оба заданы, бот заходит
  под этим аккаунтом и может писать в чат; если пустые — анонимный read-only
  `justinfan...`, а отправка превращается в лог `[ReadOnly] Пропущена отправка в чат: ...`
- `TRACKED_MEMES=вуф,мяу,осуждаю,gg,lul,кек,привет` — мемы для `meme_counts`
  (через запятую; совпадение по токенам без учёта регистра и краевой пунктуации)

Если URL/ключ не заполнены или шаблонные — DryRun: консольный лог
`[DryRun] Сводка готова к отправке: ...` + `session_backup.json`.

## Статус разработки

- [x] Git-репозиторий инициализирован, `.gitignore` для .NET/Rider/секретов
- [x] `AGENTS.md`, `.env.example`, этот файл
- [x] Конфиг из env/`.env` без сторонних зависимостей
- [x] IRC-клиент: анонимный вход, PING/PONG, парсинг PRIVMSG, reconnect с паузой
- [x] Статистика в памяти: сообщения, уникальные, пик/мин, топ слов/смайлов
- [x] Синхронизация в Supabase через PostgREST RPC + DryRun-бэкап
- [x] SQL-схема: таблицы зрителей/сессий, RPC прибавки и стрика, RLS и гранты
- [x] Ctrl+C с финальной отправкой, `dotnet build` без ошибок и предупреждений
- [x] Модель `TwitchChatMessage` + парсинг IRCv3-тегов (`CAP REQ :twitch.tv/tags`:
      display-name, badges, mod, subscriber, tmi-sent-ts; fallback без тегов)
- [x] Цепочка обработчиков `IChatMessageHandler`: статистика вынесена в
      `StatsMessageHandler` с кольцевым буфером последних 30 сообщений
      (контекст для будущего LLM); ошибки обработчиков изолируются
- [x] `IChatSender`: реальный PRIVMSG при заданных `BOT_USERNAME`/`BOT_OAUTH_TOKEN`,
      иначе `[ReadOnly] Пропущена отправка в чат: ...` (проверено тестом)
- [x] Честные стрики по проведённым стримам канала (не календарным дням) в batch-RPC
- [x] Batch-синхронизация: 1 POST `record_viewer_activity_batch` на flush вместо N
- [x] `display_name`, роли, `total_characters`, `first_chat_count` в `chat_viewer_stats`
- [x] Расширенная аналитика сессии: первый чаттер, caps, вопросы, часы UTC, мемы
      (`TRACKED_MEMES` в конфиге); SQL проверен на PostgreSQL 16 (двойное применение
      + сценарий стриков), C#-метрики — тестом
- [ ] Обработчик !команд (следующий шаг расширения, регистрируется в `Program.cs`)
- [ ] LLM-обработчик ответов (следующий шаг; контекст — `StatsMessageHandler.RecentMessages`)
- [ ] Выполнить `supabase_schema.sql` в своём Supabase-проекте
- [ ] Заполнить `.env` реальными `SUPABASE_URL` / `SUPABASE_KEY`
- [ ] Первый живой прогон на реальном стриме и сверка строк в таблицах

## Известные ограничения

- Сырой IRC не сообщает, идёт ли стрим: `AUTO_EXIT_WHEN_OFFLINE=true` означает
  лишь «не переподключаться после обрыва IRC», а не «стрим офлайн»
  (для офлайн-детекта нужен Twitch API с OAuth).
- Пик уникальных чаттеров — по календарным минутным бакетам, не скользящее окно.
- Синхронизация — at-least-once: повторная отправка дельты после потерянного
  HTTP-ответа прибавит счётчики второй раз (batch-RPC атомарен, но не идемпотентен
  по ключу дельты; для ровно-один-раз нужна таблица принятых дельт — см. примечание
  в конце `supabase_schema.sql`).
- Честный стрик зависит от сохранённых сессий канала: до первого стрима в таблице
  `v_prev` пуст (стрик просто растёт), а `chat_viewer_stats` не привязан к каналу —
  PK только username, поэтому схема рассчитана на один канал (текущая конфигурация бота).
- Обработчики вызываются последовательно в потоке чтения IRC: будущий LLM-обработчик
  обязан сам уходить в фон (очередь/Task.Run), иначе заблокирует чтение и ответы PONG.
- Роли из тегов зависят от того, что прислал Twitch: анонимный justinfan получает
  теги после `CAP REQ` в обычном режиме; при пустых тегах broadcaster определяется
  по равенству логина каналу, moderator/subscriber остаются false.
