namespace TwitchChatTracker.Models;

/// <summary>
/// Статистика одного зрителя за текущую сессию (один запуск приложения).
/// Обновляется из многих потоков чтения IRC параллельно не может (чтение идёт
/// одним потоком), но счётчики сделаны потокобезопасными через Interlocked,
/// чтобы снимок можно было снимать в любой момент из фонового цикла синхронизации.
/// </summary>
public sealed class ViewerSessionStats
{
    private long _messageCount;
    private long _lastSyncedCount;
    private long _lastSeenUtcTicks;

    public ViewerSessionStats(string username, DateTimeOffset firstSeenUtc)
    {
        Username = username;
        FirstSeenUtc = firstSeenUtc;
        _lastSeenUtcTicks = firstSeenUtc.UtcTicks;
    }

    /// <summary>Ник зрителя (Twitch отдаёт его в нижнем регистре).</summary>
    public string Username { get; }

    /// <summary>Всего сообщений зрителя за эту сессию.</summary>
    public long MessageCount => Interlocked.Read(ref _messageCount);

    /// <summary>Сколько из этих сообщений уже успешно отправлено в Supabase.</summary>
    public long LastSyncedCount => Interlocked.Read(ref _lastSyncedCount);

    /// <summary>Время первого сообщения зрителя в этой сессии (UTC).</summary>
    public DateTimeOffset FirstSeenUtc { get; }

    /// <summary>Время последнего сообщения зрителя в этой сессии (UTC).</summary>
    public DateTimeOffset LastSeenUtc =>
        new(Interlocked.Read(ref _lastSeenUtcTicks), TimeSpan.Zero);

    /// <summary>Зафиксировать одно новое сообщение от зрителя.</summary>
    public void RecordMessage(DateTimeOffset nowUtc)
    {
        Interlocked.Increment(ref _messageCount);
        Interlocked.Exchange(ref _lastSeenUtcTicks, nowUtc.UtcTicks);
    }

    /// <summary>
    /// Неотправленная дельта (прирост с прошлого успешного flush).
    /// null, если новых сообщений с прошлого flush не было.
    /// </summary>
    public ViewerDeltaEntry? GetPendingDelta()
    {
        var total = MessageCount;
        var synced = LastSyncedCount;
        return total > synced
            ? new ViewerDeltaEntry(Username, total - synced, total, FirstSeenUtc, LastSeenUtc)
            : null;
    }

    /// <summary>Отметить, что сообщения вплоть до <paramref name="syncedUpToTotal"/> отправлены.</summary>
    public void MarkSynced(long syncedUpToTotal)
    {
        // Не даём счётчику двигаться назад, если между снимком и отправкой пришло ещё сообщений.
        long current;
        do
        {
            current = Interlocked.Read(ref _lastSyncedCount);
            if (syncedUpToTotal <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _lastSyncedCount, syncedUpToTotal, current) != current);
    }
}

/// <summary>
/// Прирост счётчика одного зрителя с прошлого flush — именно это уходит
/// в RPC record_viewer_activity в Supabase.
/// </summary>
public sealed record ViewerDeltaEntry(
    string Username,
    long MessageCountDelta,
    long SyncedUpToTotal,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>Итоговые (кумулятивные) данные зрителя за сессию — для локального бэкапа.</summary>
public sealed record ViewerTotalEntry(
    string Username,
    long MessageCount,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>
/// Сводка по всей сессии стрима (один запуск приложения = одна сессия).
/// Отправляется в таблицу chat_stream_sessions.
/// </summary>
public sealed class StreamSessionSummary
{
    /// <summary>Стабильный ID сессии; генерируется при старте и не меняется при переподключениях IRC.</summary>
    public required Guid SessionId { get; init; }

    /// <summary>Канал Twitch без '#'.</summary>
    public required string Channel { get; init; }

    /// <summary>Когда приложение запустилось / подключилось к чату (UTC).</summary>
    public required DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>Общее число сообщений за сессию.</summary>
    public long TotalMessages { get; init; }

    /// <summary>Сколько уникальных зрителей писали за сессию.</summary>
    public int UniqueChatters { get; init; }

    /// <summary>
    /// Пик уникальных чаттеров: максимум distinct-зрителей за любую одну минуту сессии
    /// (скользящая точность — по календарным минутным бакетам, см. StatsMessageHandler).
    /// </summary>
    public int PeakUniqueChatters { get; init; }

    /// <summary>Топ слов / смайлов / мемов за сессию: токен -> количество.</summary>
    public IReadOnlyDictionary<string, long> TopWords { get; init; } = new Dictionary<string, long>();

    /// <summary>Кумулятивные данные по зрителям за сессию (для session_backup.json).</summary>
    public IReadOnlyList<ViewerTotalEntry> Viewers { get; init; } = Array.Empty<ViewerTotalEntry>();
}
