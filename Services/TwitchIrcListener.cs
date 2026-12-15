using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using TwitchChatTracker.Configuration;
using TwitchChatTracker.Models;

namespace TwitchChatTracker.Services;

/// <summary>
/// Лёгкий отказоустойчивый клиент Twitch IRC поверх стандартного TcpClient.
/// Никаких сторонних библиотек: только System.Net.Sockets из BCL, поэтому
/// приложение стабильно работает в Termux на телефоне и в self-contained сборке.
///
/// Анонимный read-only режим: PASS SCHMOOPIIE + NICK justinfanXXXXX.
/// OAuth-токен стримера не нужен, писать в чат мы не можем (и не нужно).
/// </summary>
public sealed class TwitchIrcListener
{
    public const string IrcHost = "irc.chat.twitch.tv";
    public const int IrcPort = 6667;

    private static readonly TimeSpan SummaryInterval = TimeSpan.FromSeconds(60);

    private readonly BotConfig _config;

    // Потокобезопасные словари статистики.
    private readonly ConcurrentDictionary<string, ViewerSessionStats> _viewers =
        new(StringComparer.OrdinalIgnoreCase);

    // Частота токенов (слов/смайлов/мемов): нормализованный токен -> счётчик.
    private readonly ConcurrentDictionary<string, long> _wordCounts =
        new(StringComparer.Ordinal);

    // Минутные бакеты уникальных зрителей: "yyyyMMddHHmm" -> множество ников.
    // Нужны для оценки пика уникальных чаттеров в минуту.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _minuteBuckets =
        new(StringComparer.Ordinal);

    private long _totalMessages;
    private int _peakUniqueChatters;
    private DateTimeOffset _lastSummaryPrintedUtc = DateTimeOffset.MinValue;

    public TwitchIrcListener(BotConfig config)
    {
        _config = config;
    }

    /// <summary>ID сессии (стабилен на протяжении всего запуска, даже при переподключениях).</summary>
    public Guid SessionId { get; } = Guid.NewGuid();

    /// <summary>Момент запуска сессии (UTC).</summary>
    public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;

    /// <summary>Есть ли сейчас живое соединение с IRC.</summary>
    public volatile bool IsConnected;

    /// <summary>Потокобезопасный словарь статистики зрителей за сессию.</summary>
    public ConcurrentDictionary<string, ViewerSessionStats> Viewers => _viewers;

    public long TotalMessages => Interlocked.Read(ref _totalMessages);

    /// <summary>Снимок сводки по сессии (топ слов обрезан до <paramref name="topWordsCount"/>).</summary>
    public StreamSessionSummary CreateSnapshot(int topWordsCount = 20)
    {
        var topWords = _wordCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(topWordsCount)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var viewers = _viewers.Values
            .Select(v => new ViewerTotalEntry(v.Username, v.MessageCount, v.FirstSeenUtc, v.LastSeenUtc))
            .OrderByDescending(v => v.MessageCount)
            .ToList();

        return new StreamSessionSummary
        {
            SessionId = SessionId,
            Channel = _config.TwitchChannel,
            StartedAtUtc = StartedAtUtc,
            TotalMessages = TotalMessages,
            UniqueChatters = _viewers.Count,
            PeakUniqueChatters = Volatile.Read(ref _peakUniqueChatters),
            TopWords = topWords,
            Viewers = viewers
        };
    }

    /// <summary>Дельты сообщений, ещё не отправленные в Supabase.</summary>
    public IReadOnlyList<ViewerDeltaEntry> GetPendingDeltas() =>
        _viewers.Values
            .Select(v => v.GetPendingDelta())
            .Where(d => d is not null)
            .Select(d => d!)
            .OrderBy(d => d.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Отметить дельты как отправленные (вызывать только после успешной отправки).</summary>
    public void MarkDeltasSynced(IEnumerable<ViewerDeltaEntry> deltas)
    {
        foreach (var delta in deltas)
        {
            if (_viewers.TryGetValue(delta.Username, out var stats))
            {
                stats.MarkSynced(delta.SyncedUpToTotal);
            }
        }
    }

    /// <summary>
    /// Главный цикл: подключение -> чтение -> при обрыве переподключение
    /// с экспоненциальной паузой 1с, 2с, 4с ... до 60с. Сброс паузы — после
    /// успешного установления соединения.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var delaySeconds = 1;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(cancellationToken).ConfigureAwait(false);
                delaySeconds = 1;

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (_config.AutoExitWhenOffline)
                {
                    Console.WriteLine("[IRC] Соединение закрыто. AUTO_EXIT_WHEN_OFFLINE=true — завершаем работу.");
                    return;
                }

                Console.WriteLine("[IRC] Соединение закрыто сервером. Переподключение...");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                Console.WriteLine($"[IRC] Обрыв соединения: {ex.Message}");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            Console.WriteLine($"[IRC] Следующая попытка через {delaySeconds} с...");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delaySeconds = Math.Min(delaySeconds * 2, 60);
        }
    }

    /// <summary>Одно TCP-соединение: авторизация, JOIN канала, чтение строк до обрыва.</summary>
    private async Task RunConnectionAsync(CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        // При отмене (Ctrl+C) закрываем сокет, чтобы блокирующее чтение завершилось сразу.
        using var cancelRegistration = cancellationToken.Register(() =>
        {
            try { client.Dispose(); } catch (ObjectDisposedException) { /* уже закрыт */ }
        });

        Console.WriteLine($"[IRC] Подключение к {IrcHost}:{IrcPort} ...");
        await client.ConnectAsync(IrcHost, IrcPort, cancellationToken).ConfigureAwait(false);

        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true, NewLine = "\r\n" };

        async Task SendLineAsync(string line)
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        // Анонимный вход Twitch IRC (документация Twitch: justinfan + случайные цифры).
        var nick = $"justinfan{Random.Shared.Next(10000, 100000)}";
        await SendLineAsync("PASS SCHMOOPIIE").ConfigureAwait(false);
        await SendLineAsync($"NICK {nick}").ConfigureAwait(false);
        await SendLineAsync($"JOIN #{_config.TwitchChannel}").ConfigureAwait(false);

        IsConnected = true;
        Console.WriteLine($"[IRC] Подключено как {nick}, канал #{_config.TwitchChannel}");

        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                // Twitch каждые ~5 минут шлёт PING и рвёт соединение, если не ответить PONG.
                if (line.StartsWith("PING ", StringComparison.Ordinal))
                {
                    var argument = line["PING ".Length..];
                    await SendLineAsync($"PONG {argument}").ConfigureAwait(false);
                    continue;
                }

                // Сервер сам просит переподключиться (например, при плановых работах).
                if (line.Contains(" RECONNECT", StringComparison.Ordinal))
                {
                    Console.WriteLine("[IRC] Сервер запросил RECONNECT — переподключаемся.");
                    return;
                }

                if (TryParsePrivmsg(line, _config.TwitchChannel, out var username, out var message))
                {
                    RecordMessage(username, message);
                }
                // Остальные строки (001 Welcome, JOIN/PART-эхо, NOTICE, ROOMSTATE и т.д.) игнорируем:
                // для статистики нужны только PRIVMSG.
            }
        }
        finally
        {
            IsConnected = false;
        }
    }

    /// <summary>
    /// Распарсить строку вида ":nick!nick@host PRIVMSG #channel :текст".
    /// Возвращает false для любых других строк IRC.
    /// </summary>
    public static bool TryParsePrivmsg(
        string line,
        string channel,
        out string username,
        out string message)
    {
        username = string.Empty;
        message = string.Empty;

        if (string.IsNullOrEmpty(line) || line[0] != ':')
        {
            return false;
        }

        var bangIndex = line.IndexOf('!', StringComparison.Ordinal);
        if (bangIndex <= 1)
        {
            return false;
        }

        username = line[1..bangIndex];

        var marker = $" PRIVMSG #{channel} :";
        var markerIndex = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return false;
        }

        message = line[(markerIndex + marker.Length)..];
        return true;
    }

    /// <summary>Обновить статистику по одному сообщению и вывести живой лог + редкую сводку.</summary>
    private void RecordMessage(string username, string message)
    {
        var nowUtc = DateTimeOffset.UtcNow;

        var stats = _viewers.GetOrAdd(username, name => new ViewerSessionStats(name, nowUtc));
        stats.RecordMessage(nowUtc);
        Interlocked.Increment(ref _totalMessages);

        CountWords(message);
        TrackMinuteBucket(username, nowUtc);

        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] <{username}>: {message}");

        // Мини-сводка не чаще раза в минуту, чтобы не засорять лог.
        if (nowUtc - _lastSummaryPrintedUtc >= SummaryInterval)
        {
            _lastSummaryPrintedUtc = nowUtc;
            PrintSummary();
        }
    }

    /// <summary>Считать частоту слов/смайлов: токены длиннее 1 символа, без ссылок.</summary>
    private void CountWords(string message)
    {
        foreach (var rawToken in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.Trim();
            if (token.Length < 2
                || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Чисто буквенные токены нормализуем в нижний регистр ("GG" и "gg" — одно слово),
            // смайлы Twitch (Kappa, LUL) и эмодзи считаем как есть.
            var key = token.All(char.IsLetter) ? token.ToLowerInvariant() : token;
            _wordCounts.AddOrUpdate(key, 1, (_, count) => count + 1);
        }
    }

    /// <summary>Добавить зрителя в минутный бакет и обновить пик уникальных чаттеров.</summary>
    private void TrackMinuteBucket(string username, DateTimeOffset nowUtc)
    {
        var minuteKey = nowUtc.UtcDateTime.ToString("yyyyMMddHHmm");
        var bucket = _minuteBuckets.GetOrAdd(minuteKey, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        bucket.TryAdd(username, 0);

        var count = bucket.Count;
        int peak;
        while (count > (peak = Volatile.Read(ref _peakUniqueChatters)))
        {
            if (Interlocked.CompareExchange(ref _peakUniqueChatters, count, peak) == peak)
            {
                break;
            }
        }
    }

    private void PrintSummary()
    {
        var snapshot = CreateSnapshot();
        Console.WriteLine(
            $"[Сводка] Сообщений за стрим: {snapshot.TotalMessages}, " +
            $"уникальных чаттеров: {snapshot.UniqueChatters}, " +
            $"пик/мин: {snapshot.PeakUniqueChatters}, " +
            $"топ: {string.Join(", ", snapshot.TopWords.Take(3).Select(kv => $"{kv.Key}×{kv.Value}"))}");
    }
}
