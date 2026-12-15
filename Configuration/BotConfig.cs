using System.Globalization;

namespace TwitchChatTracker.Configuration;

/// <summary>
/// Настройки приложения.
///
/// Источники (в порядке приоритета):
/// 1) переменные окружения процесса (Environment.GetEnvironmentVariable);
/// 2) локальный файл .env рядом с запуском (парсится собственным мини-парсером,
///    без сторонних зависимостей — важно для лёгкого запуска в Termux).
///
/// Секреты (SUPABASE_URL / SUPABASE_KEY, BOT_OAUTH_TOKEN) никогда не хардкодятся в коде
/// и не должны коммититься в Git: файл .env внесён в .gitignore.
/// </summary>
public sealed class BotConfig
{
    /// <summary>Канал Twitch без символа '#', всегда в нижнем регистре.</summary>
    public string TwitchChannel { get; }

    /// <summary>URL проекта Supabase, например https://abcd.supabase.co (без trailing '/').</summary>
    public string SupabaseUrl { get; }

    /// <summary>Ключ Supabase: SUPABASE_SERVICE_ROLE_KEY или SUPABASE_ANON_KEY (см. .env.example).</summary>
    public string SupabaseKey { get; }

    /// <summary>Интервал сброса статистики в Supabase, секунд (минимум 5, по умолчанию 120).</summary>
    public int FlushIntervalSeconds { get; }

    /// <summary>
    /// true — после первого обрыва соединения с IRC завершить работу, не переподключаться.
    /// false — переподключаться с экспоненциальной паузой (1с, 2с, 4с, ... до 60с).
    /// Внимание: сам по себе обрыв IRC не означает «стрим закончился» — сырой IRC-протокол
    /// не сообщает статус стрима (для этого нужен официальный Twitch API с OAuth).
    /// </summary>
    public bool AutoExitWhenOffline { get; }

    /// <summary>
    /// Логин аккаунта бота для авторизованного входа в IRC (BOT_USERNAME).
    /// Пусто, пока бот работает в анонимном read-only режиме justinfan...
    /// </summary>
    public string BotUsername { get; }

    /// <summary>
    /// OAuth-токен бота с префиксом "oauth:" (BOT_OAUTH_TOKEN) — секрет, только из env/.env.
    /// Пусто в анонимном режиме. Префикс добавляется автоматически, если его нет.
    /// </summary>
    public string BotOAuthToken { get; }

    /// <summary>
    /// Режим записи в чат включён: заданы и логин бота, и его OAuth-токен
    /// (не шаблонные). Если false — анонимный justinfan..., а отправка
    /// сообщений в чат превращается в лог "[ReadOnly] Пропущена отправка в чат: ...".
    /// </summary>
    public bool IsBotWriteEnabled =>
        !string.IsNullOrWhiteSpace(BotUsername)
        && !string.IsNullOrWhiteSpace(BotOAuthToken)
        && !BotUsername.Contains("your_", StringComparison.OrdinalIgnoreCase)
        && !BotOAuthToken.Contains("your_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Мемы по умолчанию, если TRACKED_MEMES не задана в .env (строка для парсинга).</summary>
    public const string DefaultTrackedMemes = "вуф,мяу,осуждаю,gg,lul,кек,привет";

    /// <summary>
    /// Фирменные слова/мемы для подсчёта в meme_counts сессии (TRACKED_MEMES):
    /// lower-case, без пустых и дублей, в порядке задания. Совпадение в чате —
    /// по токенам без учёта регистра и краевой пунктуации ("ВУФ!" засчитается).
    /// </summary>
    public IReadOnlyList<string> TrackedMemes { get; }

    /// <summary>
    /// Заполнены ли настройки Supabase реальными (а не шаблонными) значениями.
    /// Если false — приложение работает в DryRun-режиме: ничего никуда не отправляет,
    /// а пишет сводку в session_backup.json.
    /// </summary>
    public bool IsSupabaseConfigured =>
        !string.IsNullOrWhiteSpace(SupabaseUrl)
        && !string.IsNullOrWhiteSpace(SupabaseKey)
        && SupabaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && !SupabaseUrl.Contains("your-project", StringComparison.OrdinalIgnoreCase)
        && !SupabaseKey.Contains("your_", StringComparison.OrdinalIgnoreCase);

    private BotConfig(
        string twitchChannel,
        string supabaseUrl,
        string supabaseKey,
        int flushIntervalSeconds,
        bool autoExitWhenOffline,
        string botUsername,
        string botOAuthToken,
        IReadOnlyList<string> trackedMemes)
    {
        TwitchChannel = twitchChannel;
        SupabaseUrl = supabaseUrl;
        SupabaseKey = supabaseKey;
        FlushIntervalSeconds = flushIntervalSeconds;
        AutoExitWhenOffline = autoExitWhenOffline;
        BotUsername = botUsername;
        BotOAuthToken = botOAuthToken;
        TrackedMemes = trackedMemes;
    }

    /// <summary>Загрузить конфигурацию из окружения и .env файла.</summary>
    public static BotConfig Load()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1) Значения из .env файлов (низкий приоритет).
        foreach (var path in FindDotEnvFiles())
        {
            foreach (var (key, value) in ParseDotEnvFile(path))
            {
                values[key] = value;
            }
        }

        // 2) Переменные окружения процесса перекрывают .env.
        foreach (var key in new[]
                 {
                     "TWITCH_CHANNEL", "SUPABASE_URL", "SUPABASE_KEY",
                     "SUPABASE_SERVICE_ROLE_KEY", "SUPABASE_ANON_KEY",
                     "FLUSH_INTERVAL_SECONDS", "AUTO_EXIT_WHEN_OFFLINE",
                     "BOT_USERNAME", "BOT_OAUTH_TOKEN", "TRACKED_MEMES"
                 })
        {
            var envValue = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(envValue))
            {
                values[key] = envValue.Trim();
            }
        }

        string Get(string key, string fallback) =>
            values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

        var channel = Get("TWITCH_CHANNEL", "neromorwolfy")
            .TrimStart('#')
            .ToLowerInvariant();

        // SUPABASE_KEY — основное имя; SERVICE_ROLE_KEY / ANON_KEY — синонимы из ТЗ.
        var supabaseKey = Get("SUPABASE_KEY", "");
        if (string.IsNullOrWhiteSpace(supabaseKey))
        {
            supabaseKey = Get("SUPABASE_SERVICE_ROLE_KEY", "");
        }
        if (string.IsNullOrWhiteSpace(supabaseKey))
        {
            supabaseKey = Get("SUPABASE_ANON_KEY", "");
        }

        var flushSeconds = 120;
        if (int.TryParse(Get("FLUSH_INTERVAL_SECONDS", "120"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            flushSeconds = parsed;
        }
        // Слишком частый flush бессмысленен и только жжёт трафик на мобильном интернете.
        flushSeconds = Math.Clamp(flushSeconds, 5, 3600);

        var autoExitRaw = Get("AUTO_EXIT_WHEN_OFFLINE", "false");
        var autoExit = autoExitRaw.Equals("1", StringComparison.OrdinalIgnoreCase)
            || autoExitRaw.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || bool.TryParse(autoExitRaw, out var boolValue) && boolValue;

        // Аккаунт бота (необязателен): пустые значения = анонимный read-only режим.
        // Токен в .env обычно пишут с префиксом oauth: — нормализуем, чтобы слушатель
        // мог подставить его в PASS как есть.
        var botUsername = Get("BOT_USERNAME", "").TrimStart('#').ToLowerInvariant();
        var botToken = Get("BOT_OAUTH_TOKEN", "").Trim();
        if (botToken.Length > 0 && !botToken.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
        {
            botToken = "oauth:" + botToken;
        }

        // TRACKED_MEMES: "вуф,мяу,gg" — нормализуем в lower-case, убираем пустоты и дубли.
        var trackedMemes = Get("TRACKED_MEMES", DefaultTrackedMemes)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.ToLowerInvariant())
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new BotConfig(
            twitchChannel: channel,
            supabaseUrl: Get("SUPABASE_URL", "").TrimEnd('/'),
            supabaseKey: supabaseKey.Trim(),
            flushIntervalSeconds: flushSeconds,
            autoExitWhenOffline: autoExit,
            botUsername: botUsername,
            botOAuthToken: botToken,
            trackedMemes: trackedMemes);
    }

    /// <summary>
    /// Найти файлы .env: в текущей директории, рядом с исполняемым файлом
    /// и в родительских директориях (удобно при запуске из bin/).
    /// </summary>
    private static IEnumerable<string> FindDotEnvFiles()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> Candidates()
        {
            yield return Path.Combine(Directory.GetCurrentDirectory(), ".env");
            yield return Path.Combine(AppContext.BaseDirectory, ".env");

            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            for (var i = 0; i < 5 && dir is not null; i++)
            {
                yield return Path.Combine(dir.FullName, ".env");
                dir = dir.Parent;
            }
        }

        foreach (var candidate in Candidates())
        {
            var full = Path.GetFullPath(candidate);
            if (seen.Add(full) && File.Exists(full))
            {
                yield return full;
            }
        }
    }

    /// <summary>
    /// Простейший парсер .env: строки KEY=VALUE, пустые строки и '#' — комментарии,
    /// допустимы одинарные/двойные кавычки вокруг значения и префикс "export ".
    /// </summary>
    private static Dictionary<string, string> ParseDotEnvFile(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                {
                    line = line["export ".Length..].TrimStart();
                }

                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (value.Length >= 2
                    && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                {
                    value = value[1..^1];
                }

                result[key] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[Config] Не удалось прочитать .env ({path}): {ex.Message}");
        }

        return result;
    }
}
