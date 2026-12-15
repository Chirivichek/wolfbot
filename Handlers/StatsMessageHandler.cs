using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using TwitchChatTracker.Models;
using TwitchChatTracker.Services;

namespace TwitchChatTracker.Handlers;

/// <summary>
/// Категории «эмоционального радара» одного сообщения. Флаги, а не enum-значение:
/// сообщение одновременно может быть смешным, хайповым и вопросом.
/// См. StatsMessageHandler.ClassifyMood.
/// </summary>
[Flags]
public enum MoodCategory
{
    None = 0,
    Laughter = 1 << 0,
    Hype = 1 << 1,
    Curiosity = 1 << 2,
    Love = 1 << 3,
    Copypasta = 1 << 4
}

/// <summary>
/// Первый обработчик сообщений: вся статистика сессии, ранее жившая
/// внутри TwitchIrcListener. Слушатель теперь только доставляет сюда
/// распарсенные сообщения, а этот класс считает:
/// сообщения и символы по зрителям (с ролями и display-name), уникальных
/// чаттеров, пик в минуту, топ слов/смайлов, а также расширенные метрики
/// сессии: первого чаттера, caps-сообщения, вопросы, активность по часам
/// UTC и вхождения мемов из TRACKED_MEMES, а также визуальные метрики для
/// фронта /analytics: «пульс эфира» по 5-минутным бакетам от старта сессии
/// (сообщения, уникальные, топ-слово отрезка), «эмоциональный радар» из 5
/// категорий и число сообщений с упоминаниями @ник.
///
/// Дополнительно ведёт кольцевой буфер последних сообщений чата
/// (<see cref="RecentMessages"/>, по умолчанию 30) — готовый контекст
/// для будущего LLM-обработчика: ему не нужен свой источник истории.
///
/// Владеет идентичностью сессии (SessionId/StartedAtUtc): их передаёт
/// composition root (Program), слушатель и синк в Supabase используют те же.
/// </summary>
public sealed class StatsMessageHandler : IChatMessageHandler
{
    /// <summary>Сколько последних сообщений держим в кольцевом буфере (контекст для будущего LLM).</summary>
    public const int DefaultRecentCapacity = 30;

    private static readonly TimeSpan SummaryInterval = TimeSpan.FromSeconds(60);

    private readonly int _recentCapacity;
    private readonly object _recentLock = new();
    private readonly Queue<TwitchChatMessage> _recentMessages = new();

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

    // Расширенные метрики сессии для chat_stream_sessions.
    private readonly HashSet<string> _trackedMemes;
    private readonly ConcurrentDictionary<string, long> _memeCounts =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, long> _hourlyActivity =
        new();

    // Упоминания вида @ник: логин 3-25 символов [a-zA-Z0-9_].
    private static readonly Regex MentionRegex = new("@[A-Za-z0-9_]{3,25}", RegexOptions.Compiled);

    // Маркеры настроения ищутся по тексту в нижнем регистре (подстрокой).
    private static readonly string[] LaughterMarkers =
        { "хаха", "ахах", "kek", "lul", "кек", "ору", "😂", "🤣", ")))" };
    private static readonly string[] HypeMarkers = { "gg", "вау", "omg", "ура", "!!!" };
    private static readonly string[] LoveMarkers =
        { "<3", "❤️", "💜", "💖", "вуф", "мяу", "мило", "красот", "лучшая" };

    // «Пульс эфира»: 5-минутные бакеты от старта сессии -> аккумулятор.
    private readonly ConcurrentDictionary<int, TimelineBucketAccumulator> _timelineBuckets = new();

    private long _totalMessages;
    private long _capsMessages;
    private long _questionsCount;
    private long _mentionsCount;
    private long _moodLaughter;
    private long _moodHype;
    private long _moodCuriosity;
    private long _moodLove;
    private long _moodCopypasta;
    private int _peakUniqueChatters;
    private int _firstChatterRecorded;
    private string? _firstChatterUsername;
    private DateTimeOffset _lastSummaryPrintedUtc = DateTimeOffset.MinValue;

    public StatsMessageHandler(
        string channel,
        Guid sessionId,
        DateTimeOffset startedAtUtc,
        int recentCapacity = DefaultRecentCapacity,
        IEnumerable<string>? trackedMemes = null)
    {
        Channel = channel.TrimStart('#').ToLowerInvariant();
        SessionId = sessionId;
        StartedAtUtc = startedAtUtc;
        _recentCapacity = Math.Clamp(recentCapacity, 1, 1000);
        _trackedMemes = new HashSet<string>(
            (trackedMemes ?? Array.Empty<string>())
                .Select(m => m.Trim().ToLowerInvariant())
                .Where(m => m.Length > 0),
            StringComparer.Ordinal);
    }

    /// <summary>Отслеживаемые мемы (TRACKED_MEMES) в нижнем регистре.</summary>
    public IReadOnlyCollection<string> TrackedMemes => _trackedMemes;

    /// <summary>
    /// Ник зрителя, отправившего самое первое сообщение сессии ("первый в чате");
    /// null, пока сообщений в сессии не было.
    /// </summary>
    public string? FirstChatterUsername => Volatile.Read(ref _firstChatterUsername);

    public long CapsMessages => Interlocked.Read(ref _capsMessages);

    public long QuestionsCount => Interlocked.Read(ref _questionsCount);

    /// <summary>Канал сессии стрима без '#'.</summary>
    public string Channel { get; }

    /// <summary>Стабильный ID сессии; генерируется при старте и не меняется при переподключениях IRC.</summary>
    public Guid SessionId { get; }

    /// <summary>Момент запуска сессии (UTC).</summary>
    public DateTimeOffset StartedAtUtc { get; }

    /// <summary>Потокобезопасный словарь статистики зрителей за сессию.</summary>
    public ConcurrentDictionary<string, ViewerSessionStats> Viewers => _viewers;

    public long TotalMessages => Interlocked.Read(ref _totalMessages);

    /// <summary>
    /// Снимок кольцевого буфера последних сообщений (от старых к новым).
    /// Потокобезопасно: возвращает копию, которую можно отдавать LLM-контекстом,
    /// не блокируя приём новых сообщений.
    /// </summary>
    public IReadOnlyList<TwitchChatMessage> RecentMessages
    {
        get
        {
            lock (_recentLock)
            {
                return _recentMessages.ToArray();
            }
        }
    }

    /// <summary>Снимок сводки по сессии (топ слов обрезан до <paramref name="topWordsCount"/>).</summary>
    public StreamSessionSummary CreateSnapshot(int topWordsCount = 20)
    {
        var topWords = _wordCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(topWordsCount)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var viewers = _viewers.Values
            .Select(v => new ViewerTotalEntry(
                v.Username, v.DisplayName, v.MessageCount, v.CharacterCount,
                v.FirstSeenUtc, v.LastSeenUtc, v.IsSubscriber, v.IsModerator, v.MentionsSent))
            .OrderByDescending(v => v.MessageCount)
            .ToList();

        var timelineBuckets = _timelineBuckets.Values
            .OrderBy(b => b.MinuteOffset)
            .Select(b => new TimelineBucket(
                MinuteOffset: b.MinuteOffset,
                TimestampUtc: StartedAtUtc.AddMinutes(b.MinuteOffset),
                Messages: Volatile.Read(ref b.Messages),
                UniqueChatters: b.Users.Count,
                TopWord: b.Words
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .FirstOrDefault().Key))
            .ToList();

        // Ключи часов — без ведущих нулей ("18", как в примере {"18": 120}).
        var hourlyActivity = _hourlyActivity
            .OrderBy(kv => kv.Key)
            .ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value);

        return new StreamSessionSummary
        {
            SessionId = SessionId,
            Channel = Channel,
            StartedAtUtc = StartedAtUtc,
            TotalMessages = TotalMessages,
            UniqueChatters = _viewers.Count,
            PeakUniqueChatters = Volatile.Read(ref _peakUniqueChatters),
            TopWords = topWords,
            Viewers = viewers,
            FirstChatterUsername = FirstChatterUsername,
            CapsMessages = CapsMessages,
            QuestionsCount = QuestionsCount,
            HourlyActivity = hourlyActivity,
            MemeCounts = _memeCounts.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            TimelineBuckets = timelineBuckets,
            MoodStats = new MoodStats(
                Laughter: Interlocked.Read(ref _moodLaughter),
                Hype: Interlocked.Read(ref _moodHype),
                Curiosity: Interlocked.Read(ref _moodCuriosity),
                Love: Interlocked.Read(ref _moodLove),
                Copypasta: Interlocked.Read(ref _moodCopypasta)),
            MentionsCount = Interlocked.Read(ref _mentionsCount)
        };
    }

    /// <summary>
    /// Дельты сообщений, ещё не отправленные в Supabase.
    /// Флаг IsFirstChatter выставляется здесь и только для самой первой
    /// (ещё не синхронизированной) дельты первого зрителя сессии:
    /// после успешного MarkSynced его LastSyncedCount > 0, и флаг больше не придёт.
    /// </summary>
    public IReadOnlyList<ViewerDeltaEntry> GetPendingDeltas()
    {
        var firstChatter = FirstChatterUsername;
        return _viewers.Values
            .Select(v =>
            {
                var delta = v.GetPendingDelta();
                if (delta is null)
                {
                    return null;
                }

                var isFirstChatter = firstChatter is not null
                    && string.Equals(delta.Username, firstChatter, StringComparison.OrdinalIgnoreCase)
                    && v.LastSyncedCount == 0;
                return delta with { IsFirstChatter = isFirstChatter };
            })
            .Where(d => d is not null)
            .Select(d => d!)
            .OrderBy(d => d.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Отметить дельты как отправленные (вызывать только после успешной отправки).</summary>
    public void MarkDeltasSynced(IEnumerable<ViewerDeltaEntry> deltas)
    {
        foreach (var delta in deltas)
        {
            if (_viewers.TryGetValue(delta.Username, out var stats))
            {
                stats.MarkSynced(delta.SyncedUpToTotal, delta.SyncedUpToCharacters);
            }
        }
    }

    /// <summary>
    /// Обновить статистику по одному сообщению, положить его в кольцевой буфер
    /// и вывести живой лог + редкую сводку. Отправка в чат здесь не нужна:
    /// sender не используется (статистика — пассивный обработчик).
    /// </summary>
    public Task HandleAsync(TwitchChatMessage message, IChatSender sender, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var nowUtc = message.TimestampUtc;

        // "Первый в чате": только самое первое сообщение сессии, ровно один раз
        // (CAS-флаг защищает и на случай параллельных вызовов в будущем).
        if (Interlocked.CompareExchange(ref _firstChatterRecorded, 1, 0) == 0)
        {
            Volatile.Write(ref _firstChatterUsername, message.Username);
        }

        var stats = _viewers.GetOrAdd(message.Username, name => new ViewerSessionStats(name, nowUtc));
        stats.RecordMessage(nowUtc, message.Message.Length);
        stats.UpdateAuthorInfo(message.DisplayName, message.IsSubscriber, message.IsModerator);
        Interlocked.Increment(ref _totalMessages);

        CountWords(message.Message);
        CountMemes(message.Message);
        TrackMinuteBucket(message.Username, nowUtc);
        TrackSessionMetrics(message, nowUtc);
        TrackTimelineBucket(message, nowUtc);
        TrackMood(message);
        TrackMentions(message, stats);
        AddToRecentBuffer(message);

        Console.WriteLine($"[{nowUtc.ToLocalTime():HH:mm:ss}] <{message.Username}>: {message.Message}");

        // Мини-сводка не чаще раза в минуту, чтобы не засорять лог.
        if (nowUtc - _lastSummaryPrintedUtc >= SummaryInterval)
        {
            _lastSummaryPrintedUtc = nowUtc;
            PrintSummary();
        }

        return Task.CompletedTask;
    }

    /// <summary>Положить сообщение в кольцевой буфер, вытеснив самое старое при переполнении.</summary>
    private void AddToRecentBuffer(TwitchChatMessage message)
    {
        lock (_recentLock)
        {
            _recentMessages.Enqueue(message);
            while (_recentMessages.Count > _recentCapacity)
            {
                _recentMessages.Dequeue();
            }
        }
    }

    /// <summary>Считать частоту слов/смайлов: токены длиннее 1 символа, без ссылок.</summary>
    private void CountWords(string message)
    {
        foreach (var key in GetCountedTokens(message))
        {
            _wordCounts.AddOrUpdate(key, 1, (_, count) => count + 1);
        }
    }

    /// <summary>
    /// Токены, участвующие в частотных словарях (сессия и бакеты пульса — одна нормализация):
    /// длина от 2 символов, без ссылок; чисто буквенные — в нижнем регистре
    /// ("GG" и "gg" — одно слово), смайлы Twitch (Kappa, LUL) и эмодзи — как есть.
    /// </summary>
    private static IEnumerable<string> GetCountedTokens(string message)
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

            yield return token.All(char.IsLetter) ? token.ToLowerInvariant() : token;
        }
    }

    /// <summary>
    /// Классифицировать сообщение по категориям настроения (можно несколько сразу).
    /// Маркеры ищутся подстрокой по тексту в нижнем регистре; hype также засчитывает
    /// caps-сообщение. Публичный статик — для тестов и возможного переиспользования.
    /// </summary>
    public static MoodCategory ClassifyMood(string text)
    {
        var lower = text.ToLowerInvariant();
        var mood = MoodCategory.None;

        if (LaughterMarkers.Any(marker => lower.Contains(marker)))
        {
            mood |= MoodCategory.Laughter;
        }

        if (IsCapsMessage(text) || HypeMarkers.Any(marker => lower.Contains(marker)))
        {
            mood |= MoodCategory.Hype;
        }

        if (text.Contains('?'))
        {
            mood |= MoodCategory.Curiosity;
        }

        if (LoveMarkers.Any(marker => lower.Contains(marker)))
        {
            mood |= MoodCategory.Love;
        }

        if (text.Length > 100)
        {
            mood |= MoodCategory.Copypasta;
        }

        return mood;
    }

    /// <summary>Прибавить сообщение ко всем категориям настроения, которые оно задело (по разу в каждую).</summary>
    private void TrackMood(TwitchChatMessage message)
    {
        var mood = ClassifyMood(message.Message);
        if (mood.HasFlag(MoodCategory.Laughter))
        {
            Interlocked.Increment(ref _moodLaughter);
        }
        if (mood.HasFlag(MoodCategory.Hype))
        {
            Interlocked.Increment(ref _moodHype);
        }
        if (mood.HasFlag(MoodCategory.Curiosity))
        {
            Interlocked.Increment(ref _moodCuriosity);
        }
        if (mood.HasFlag(MoodCategory.Love))
        {
            Interlocked.Increment(ref _moodLove);
        }
        if (mood.HasFlag(MoodCategory.Copypasta))
        {
            Interlocked.Increment(ref _moodCopypasta);
        }
    }

    /// <summary>
    /// Упоминания @ник: сессионный MentionsCount считает сообщения с упоминанием (раз за сообщение),
    /// а MentionsSent зрителя — каждое вхождение (@bob @carol → +1 сессии и +2 зрителю).
    /// </summary>
    private void TrackMentions(TwitchChatMessage message, ViewerSessionStats stats)
    {
        var mentions = MentionRegex.Matches(message.Message).Count;
        if (mentions == 0)
        {
            return;
        }

        for (var i = 0; i < mentions; i++)
        {
            stats.RecordMention();
        }

        Interlocked.Increment(ref _mentionsCount);
    }

    /// <summary>
    /// Положить сообщение в его 5-минутный бакет пульса от старта сессии.
    /// Сообщения с меткой раньше старта (рассинхрон часов Twitch/локальные) кладутся в бакет 0.
    /// </summary>
    private void TrackTimelineBucket(TwitchChatMessage message, DateTimeOffset nowUtc)
    {
        var minuteOffset = (int)((nowUtc - StartedAtUtc).TotalMinutes / 5) * 5;
        if (minuteOffset < 0)
        {
            minuteOffset = 0;
        }

        var bucket = _timelineBuckets.GetOrAdd(
            minuteOffset,
            offset => new TimelineBucketAccumulator { MinuteOffset = offset });

        Interlocked.Increment(ref bucket.Messages);
        bucket.Users.TryAdd(message.Username, 0);
        foreach (var key in GetCountedTokens(message.Message))
        {
            bucket.Words.AddOrUpdate(key, 1, (_, count) => count + 1);
        }
    }

    /// <summary>Аккумулятор одного 5-минутного бакета пульса (потокобезопасный).</summary>
    private sealed class TimelineBucketAccumulator
    {
        public required int MinuteOffset { get; init; }

        public int Messages;

        public ConcurrentDictionary<string, byte> Users { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<string, long> Words { get; } =
            new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Сообщение преимущественно ЗАГЛАВНЫМИ буквами: длина текста не меньше 4 символов
    /// и больше 70% букв — в верхнем регистре. Небуквенные символы в знаменатель не входят.
    /// </summary>
    public static bool IsCapsMessage(string text)
    {
        if (text.Length < 4)
        {
            return false;
        }

        var letters = 0;
        var uppercase = 0;
        foreach (var c in text)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            letters++;
            if (char.IsUpper(c))
            {
                uppercase++;
            }
        }

        return letters > 0 && (double)uppercase / letters > 0.7;
    }

    /// <summary>
    /// Подсчитать вхождения отслеживаемых мемов (TRACKED_MEMES) в сообщении:
    /// по токенам, без учёта регистра и краевой пунктуации ("ВУФ!" → "вуф").
    /// </summary>
    private void CountMemes(string message)
    {
        if (_trackedMemes.Count == 0)
        {
            return;
        }

        foreach (var rawToken in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = TrimTokenEdges(rawToken).ToLowerInvariant();
            if (key.Length > 0 && _trackedMemes.Contains(key))
            {
                _memeCounts.AddOrUpdate(key, 1, (_, count) => count + 1);
            }
        }
    }

    /// <summary>Срезать с краёв токена всё, что не буква и не цифра (пунктуацию, эмодзи-обёртки).</summary>
    private static string TrimTokenEdges(string token)
    {
        var start = 0;
        var end = token.Length;
        while (start < end && !char.IsLetterOrDigit(token[start]))
        {
            start++;
        }
        while (end > start && !char.IsLetterOrDigit(token[end - 1]))
        {
            end--;
        }

        return token[start..end];
    }

    /// <summary>Метрики сессии по одному сообщению: caps, вопросы и час UTC.</summary>
    private void TrackSessionMetrics(TwitchChatMessage message, DateTimeOffset nowUtc)
    {
        if (IsCapsMessage(message.Message))
        {
            Interlocked.Increment(ref _capsMessages);
        }

        if (message.Message.Contains('?'))
        {
            Interlocked.Increment(ref _questionsCount);
        }

        var hourUtc = nowUtc.UtcDateTime.Hour;
        _hourlyActivity.AddOrUpdate(hourUtc, 1, (_, count) => count + 1);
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
            $"первый в чате: {snapshot.FirstChatterUsername ?? "—"}, " +
            $"топ: {string.Join(", ", snapshot.TopWords.Take(3).Select(kv => $"{kv.Key}×{kv.Value}"))}");
    }
}
