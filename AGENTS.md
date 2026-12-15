# AGENTS.md — правила для ИИ-агентов

## Проект

`twitch-chat-tracker` — самостоятельный проект на C# / .NET для отслеживания
активности в чате Twitch во время стримов и отправки статистики в Supabase.
Живёт в отдельном Git-репозитории, запускается локально (включая Android/Termux)
только на время стримов.

## Стек

- C# / .NET, консольное приложение **без тяжёлых фреймворков и сторонних NuGet-зависимостей**
  (только BCL: `System.Net.Sockets`, `System.Net.Http`, `System.Text.Json`).
  Это обязательное требование: проект должен гарантированно работать в Termux
  на телефоне и в самодостаточной сборке.
- TargetFramework проверяется по фактически установленному SDK:
  `dotnet --version` (на машине разработки — 10.0.113, также доступен 9.0.x)
  → используется `net10.0` в `TwitchChatTracker.csproj`.
  Не понижай/повышай фреймворк, не проверив `dotnet --list-sdks`.
- Комментарии в коде — на русском языке, содержательные: объяснять «почему», а не пересказывать код.

## Принцип работы

- Бот подключается к публичному Twitch IRC `irc.chat.twitch.tv:6667`
  в анонимном read-only режиме: `PASS SCHMOOPIIE`, `NICK justinfan{5 случайных цифр}`,
  `JOIN #{channel}`. Без OAuth-токенов стримера, писать в чат нельзя и не нужно.
- Обязательно отвечать `PONG` на `PING :tmi.twitch.tv`, иначе Twitch разорвёт
  соединение через ~5 минут.
- Статистика считается в оперативной памяти (`ConcurrentDictionary` в `TwitchIrcListener`)
  и раз в `FLUSH_INTERVAL_SECONDS` (по умолчанию 120 с) сбрасывается в Supabase (PostgREST RPC).
- Отправляются только дельты с прошлого успешного flush; при ошибке сети дельты
  не помечаются отправленными и уйдут следующим flush-ем.
- При обрыве — автоматическое переподключение с экспоненциальной паузой (1с → 60с),
  если `AUTO_EXIT_WHEN_OFFLINE=false`.
- Ctrl+C: финальная отправка статистики отдельным токеном (15 с), плавное завершение.

## Безопасность (строго)

- URL и ключ Supabase (`SUPABASE_URL`, `SUPABASE_KEY` / `SUPABASE_SERVICE_ROLE_KEY` /
  `SUPABASE_ANON_KEY`) читаются **только** из переменных окружения или локального
  `.env` файла. Никаких секретов в коде, тестах, логах и коммитах.
- `.env`, `session_backup.json`, `appsettings.Development.json` — в `.gitignore`,
  никогда не коммитить. В репозитории только `.env.example` с шаблонными значениями.
- Ключ в консоль не печатать (только факт «настроен / DryRun»).
- `service_role` ключ обходит RLS — репозиторий должен оставаться приватным.

## Структура

- `Program.cs` — точка входа, Ctrl+C, `PeriodicTimer`.
- `Configuration/BotConfig.cs` — конфиг из env + собственный парсер `.env`.
- `Models/ChatStatsModels.cs` — `ViewerSessionStats`, `ViewerDeltaEntry`, `StreamSessionSummary`.
- `Services/TwitchIrcListener.cs` — TCP/IRC-клиент, парсинг PRIVMSG, статистика, reconnect.
- `Services/SupabaseSyncService.cs` — PostgREST RPC через HttpClient; DryRun → `session_backup.json`.
- `supabase_schema.sql` — схема БД (выполняется вручную в Supabase SQL Editor).
  При изменении RPC-параметров в C# — обязательно синхронно обновлять SQL и этот файл.

## Проверка перед завершением задачи

```bash
dotnet build -c Release   # обязана проходить без ошибок и предупреждений
```

## Чего не делать

- Не добавлять тяжёлый IRC-клиент / Supabase SDK / ORM — только BCL.
- Не хранить статистику на диске как основной путь (диск — только DryRun-бэкап).
- Не делать из бота «писателя» в чат и не просить OAuth стримера без явной задачи.
