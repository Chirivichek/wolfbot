# Twitch Chat Tracker

Консольный бот на C# / .NET: анонимно подключается к публичному Twitch IRC
(`irc.chat.twitch.tv:6667`), считает активность чата в оперативной памяти во время
стрима и раз в `FLUSH_INTERVAL_SECONDS` отправляет статистику в Supabase
(PostgreSQL через PostgREST RPC). Запускается только на время стримов, локально —
на ПК или на Android в Termux. Подробнее: [PROJECT_STATUS.md](PROJECT_STATUS.md),
правила для ИИ-агентов: [AGENTS.md](AGENTS.md).

## Настройка

1. Скопируй шаблон и заполни значениями (`.env` не коммитится):

```bash
cp .env.example .env
# отредактируй .env: TWITCH_CHANNEL, SUPABASE_URL, SUPABASE_KEY
```

2. Выполни `supabase_schema.sql` в Supabase SQL Editor своего проекта.

Без заполненных `SUPABASE_URL`/`SUPABASE_KEY` бот работает в DryRun-режиме:
ничего не отправляет, а пишет сводку в `session_backup.json` — удобно для теста.

## Запуск локально на ПК

Требуется установленный .NET SDK (проект — `net10.0`, проверь `dotnet --version`).

```bash
dotnet build -c Release
dotnet run               # или: dotnet run -c Release
```

В консоли — живой лог чата (`[HH:mm:ss] <ник>: сообщение`), мини-сводка раз в минуту
и лог flush-ей. Остановка — `Ctrl+C`: перед выходом бот сделает финальную отправку.

## Запуск на Android (Termux)

Вариант A — .NET в Termux (проще, но зависит от пакетов Termux на устройстве):

```bash
pkg install dotnet-sdk   # если доступен в репозиториях Termux для твоего устройства
# дальше — как на ПК: dotnet build / dotnet run
```

Вариант B — самодостаточная сборка собирается на ПК, на телефон копируется только бинарь
(рекомендуется — на телефоне не нужен SDK, а мобильный интернет/Termux-ограничения не страшны):

```bash
# на ПК:
dotnet publish -c Release -r linux-arm64 --self-contained true

# скопируй папку bin/Release/net10.0/linux-arm64/publish/ на телефон (понадобятся
# сам бинарь TwitchChatTracker, .env и supabase_schema.sql — код не нужен), затем в Termux:
chmod +x TwitchChatTracker
./TwitchChatTracker
```

> Для телефонов с архитектурой ARM64 нужен именно `linux-arm64`; для x86-эмуляторов — `linux-x64`.

## Как это работает

- Анонимный вход в IRC: `PASS SCHMOOPIIE`, `NICK justinfanXXXXX`, `JOIN #канал` —
  OAuth стримера не нужен, бот только читает чат.
- Ответ `PONG` на `PING` Twitch, иначе соединение разорвут через ~5 минут.
- При обрыве мобильного интернета — переподключение с паузой 1с → 60с.
- Статистика (сообщения по зрителям, уникальные, пик в минуту, топ слов/смайлов)
  хранится в памяти и дельтами уходит в Supabase: таблица `chat_viewer_stats`
  (сообщения, посещённые стримы, текущий стрик) и `chat_stream_sessions`
  (сводка по каждому запуску).
