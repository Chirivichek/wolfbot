namespace TwitchChatTracker.Models;

/// <summary>
/// Статистика одного зрителя за текущую сессию (один запуск приложения).
/// Обновляется из многих потоков чтения IRC параллельно не может (чтение идёт
/// одним потоком), но счётчики сделаны потокобезопасными через Interlocked,
/// чтобы снимок можно было снимать в любой момент из фонового цикла синхронизации.
///
/// Помимо счётчиков сообщений здесь лежат последние известные авторские данные
/// (display name, роли) и счётчик символов — они уходят в Supabase вместе
/// с дельтой сообщений (см. ViewerDeltaEntry).
/// </summary>
public sealed class ViewerSessionStats
{
    private long _messageCount;
    private long _characterCount;
    private long _mentionsSent;
    private long _lastSyncedCount;
    private long _lastSyncedCharacterCount;
    private long _lastSeenUtcTicks;

    private string _displayName;
    private volatile bool _isSubscriber;
    private volatile bool _isModerator;

    public ViewerSessionStats(string username, DateTimeOffset firstSeenUtc)
    {
        Username = username;
        FirstSeenUtc = firstSeenUtc;
        _lastSeenUtcTicks = firstSeenUtc.UtcTicks;
        _displayName = username;
    }

    /// <summary>Ник зрителя (Twitch отдаёт его в нижнем регистре).</summary>
    public string Username { get; }

    /// <summary>Всего сообщений зрителя за эту сессию.</summary>
    public long MessageCount => Interlocked.Read(ref _messageCount);

    /// <summary>Всего символов в сообщениях зрителя за эту сессию (длина текста сообщений).</summary>
    public long CharacterCount => Interlocked.Read(ref _characterCount);

    /// <summary>Сколько из этих сообщений уже успешно отправлено в Supabase.</summary>
    public long LastSyncedCount => Interlocked.Read(ref _lastSyncedCount);

    /// <summary>Сколько символов уже успешно отправлено в Supabase.</summary>
    public long LastSyncedCharacterCount => Interlocked.Read(ref _lastSyncedCharacterCount);

    /// <summary>Время первого сообщения зрителя в этой сессии (UTC).</summary>
    public DateTimeOffset FirstSeenUtc { get; }

    /// <summary>Время последнего сообщения зрителя в этой сессии (UTC).</summary>
    public DateTimeOffset LastSeenUtc =>
        new(Interlocked.Read(ref _lastSeenUtcTicks), TimeSpan.Zero);

    /// <summary>
    /// Сколько упоминаний вида @ник отправил зритель за сессию
    /// (вхождения @@: одно сообщение с двумя @ник даст +2 сюда,
    /// а в сессионный MentionsCount — только +1 как сообщение с упоминанием).
    /// </summary>
    public long MentionsSent => Interlocked.Read(ref _mentionsSent);

    /// <summary>Последнее виденное отображаемое имя зрителя (тег display-name), иначе Username.</summary>
    public string DisplayName => Volatile.Read(ref _displayName);

    /// <summary>
    /// Зритель хоть раз в сессии писал с ролью подписчика (sticky: подписка
    /// внутри одного стрима не отзывается, а сообщения без тегов не должны
    /// "гасить" ранее увиденную роль).
    /// </summary>
    public bool IsSubscriber => _isSubscriber;

    /// <summary>Зритель хоть раз в сессии писал с ролью модератора (sticky, см. IsSubscriber).</summary>
    public bool IsModerator => _isModerator;

    /// <summary>Зафиксировать одно новое сообщение: время, счётчик и его длину в символах.</summary>
    public void RecordMessage(DateTimeOffset nowUtc, int characterCount)
    {
        Interlocked.Increment(ref _messageCount);
        if (characterCount > 0)
        {
            Interlocked.Add(ref _characterCount, characterCount);
        }
        Interlocked.Exchange(ref _lastSeenUtcTicks, nowUtc.UtcTicks);
    }

    /// <summary>Зафиксировать одно упоминание @ник в сообщении зрителя.</summary>
    public void RecordMention() => Interlocked.Increment(ref _mentionsSent);

    /// <summary>
    /// Обновить авторские данные по свежему сообщению: актуальный display-name
    /// (последнее непустое значение) и sticky-флаги ролей.
    /// </summary>
    public void UpdateAuthorInfo(string displayName, bool isSubscriber, bool isModerator)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            Volatile.Write(ref _displayName, displayName);
        }

        if (isSubscriber)
        {
            _isSubscriber = true;
        }

        if (isModerator)
        {
            _isModerator = true;
        }
    }

    /// <summary>
    /// Неотправленная дельта (прирост с прошлого успешного flush).
    /// null, если новых сообщений с прошлого flush не было.
    /// Поле IsFirstChatter здесь не выставляется: его заполняет StatsMessageHandler,
    /// который знает первого зрителя сессии.
    /// </summary>
    public ViewerDeltaEntry? GetPendingDelta()
    {
        var total = MessageCount;
        var synced = LastSyncedCount;
        var totalChars = CharacterCount;
        var syncedChars = LastSyncedCharacterCount;

        if (total <= synced && totalChars <= syncedChars)
        {
            return null;
        }

        return new ViewerDeltaEntry(
            Username: Username,
            DisplayName: DisplayName,
            MessageCountDelta: Math.Max(0, total - synced),
            CharacterCountDelta: Math.Max(0, totalChars - syncedChars),
            SyncedUpToTotal: total,
            SyncedUpToCharacters: totalChars,
            FirstSeenUtc: FirstSeenUtc,
            LastSeenUtc: LastSeenUtc,
            IsSubscriber: IsSubscriber,
            IsModerator: IsModerator,
            IsFirstChatter: false);
    }

    /// <summary>Отметить, что сообщения и символы вплоть до указанных итогов отправлены.</summary>
    public void MarkSynced(long syncedUpToTotal, long syncedUpToCharacters)
    {
        MarkSyncedCounter(ref _lastSyncedCount, syncedUpToTotal);
        MarkSyncedCounter(ref _lastSyncedCharacterCount, syncedUpToCharacters);
    }

    private static void MarkSyncedCounter(ref long field, long syncedUpTo)
    {
        // Не даём счётчику двигаться назад, если между снимком и отправкой пришло ещё сообщений.
        long current;
        do
        {
            current = Interlocked.Read(ref field);
            if (syncedUpTo <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref field, syncedUpTo, current) != current);
    }
}

/// <summary>
/// Прирост счётчиков одного зрителя с прошлого flush одним объектом —
/// именно массив таких дельт уходит в batch-RPC record_viewer_activity_batch:
/// { username, display_name, message_delta, chars_delta,
///   is_subscriber, is_moderator, is_first_chatter, seen_at }.
/// </summary>
/// <param name="Username">Логин зрителя.</param>
/// <param name="DisplayName">Актуальное отображаемое имя на момент снимка.</param>
/// <param name="MessageCountDelta">Новые сообщения с прошлого flush.</param>
/// <param name="CharacterCountDelta">Новые символы (суммарная длина новых сообщений) с прошлого flush.</param>
/// <param name="SyncedUpToTotal">Итог сообщений за сессию на момент снимка (для MarkSynced).</param>
/// <param name="SyncedUpToCharacters">Итог символов за сессию на момент снимка (для MarkSynced).</param>
/// <param name="FirstSeenUtc">Первое сообщение зрителя в этой сессии (UTC).</param>
/// <param name="LastSeenUtc">Последнее сообщение зрителя в этой сессии (UTC) — уходит как seen_at.</param>
/// <param name="IsSubscriber">Sticky-роль подписчика за сессию.</param>
/// <param name="IsModerator">Sticky-роль модератора за сессию.</param>
/// <param name="IsFirstChatter">Зритель — первый в этой сессии; выставляется ровно один раз,
/// в первую успешную синхронизацию его дельты (см. StatsMessageHandler).</param>
public sealed record ViewerDeltaEntry(
    string Username,
    string DisplayName,
    long MessageCountDelta,
    long CharacterCountDelta,
    long SyncedUpToTotal,
    long SyncedUpToCharacters,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    bool IsSubscriber,
    bool IsModerator,
    bool IsFirstChatter);

/// <summary>
/// Итоговые (кумулятивные) данные зрителя за сессию — для локального бэкапа
/// и расширенной аналитики на сайте.
/// </summary>
/// <param name="MentionsSent">Сколько упоминаний @ник отправил зритель за сессию (вхождения).</param>
public sealed record ViewerTotalEntry(
    string Username,
    string DisplayName,
    long MessageCount,
    long CharacterCount,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    bool IsSubscriber,
    bool IsModerator,
    long MentionsSent);

/// <summary>
/// Один непустой 5-минутный бакет «пульса эфира» относительно старта сессии.
/// В JSONB уходит объектами вида:
/// {"minuteOffset": 15, "timestampUtc": "2026-01-01T18:15:00.0000000+00:00",
///  "messages": 42, "uniqueChatters": 9, "topWord": "вуф"}
/// Пустые бакеты не создаются: массив содержит только отрезки с активностью,
/// фронт сам может достроить нули между ними по minuteOffset.
/// </summary>
/// <param name="MinuteOffset">Минута от старта сессии, кратная 5 (0, 5, 10, 15...).</param>
/// <param name="TimestampUtc">Время начала бакета (StartedAtUtc + MinuteOffset).</param>
/// <param name="Messages">Сообщений в этом 5-минутном отрезке.</param>
/// <param name="UniqueChatters">Уникальных авторов сообщений в отрезке.</param>
/// <param name="TopWord">Самое популярное значимое слово/мем/смайл отрезка
/// (та же нормализация, что у топ-слов сессии; при равенстве — первое по алфавиту),
/// null, если в отрезке не было токенов достаточной длины.</param>
public sealed record TimelineBucket(
    int MinuteOffset,
    DateTimeOffset TimestampUtc,
    int Messages,
    int UniqueChatters,
    string? TopWord);

/// <summary>
/// «Эмоциональный радар» стрима: сколько сообщений попало в каждую из 5 категорий
/// настроения (одно сообщение может попасть в несколько категорий сразу,
/// но не более одного раза в каждую). В JSONB:
/// {"laughter": 12, "hype": 30, "curiosity": 8, "love": 5, "copypasta": 2}.
/// </summary>
/// <param name="Laughter">Смех/мемы: хаха, ахах, kek, lul, кек, ору, 😂, 🤣, )))</param>
/// <param name="Hype">Хайп: caps-сообщение или gg, вау, omg, ура, !!!</param>
/// <param name="Curiosity">Вопросы: содержит '?' (совпадает со счётчиком questions_count сессии).</param>
/// <param name="Love">Милота/поддержка: &lt;3, ❤️, 💜, 💖, вуф, мяу, мило, красот, лучшая</param>
/// <param name="Copypasta">Длинные пасты: длина сообщения больше 100 символов.</param>
public sealed record MoodStats(
    long Laughter,
    long Hype,
    long Curiosity,
    long Love,
    long Copypasta)
{
    /// <summary>Нулевой радар (сессия без сообщений).</summary>
    public static MoodStats Empty => new(0, 0, 0, 0, 0);
}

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

    /// <summary>
    /// Ник зрителя, отправившего самое первое сообщение сессии ("первый в чате",
    /// ему в Supabase прибавляется first_chat_count); null, пока сообщений не было.
    /// </summary>
    public string? FirstChatterUsername { get; init; }

    /// <summary>Сообщений преимущественно ЗАГЛАВНЫМИ буквами (длина ≥ 4, >70% букв в верхнем регистре).</summary>
    public long CapsMessages { get; init; }

    /// <summary>Сообщений, содержащих знак вопроса '?'.</summary>
    public long QuestionsCount { get; init; }

    /// <summary>
    /// Распределение сообщений по часам UTC: ключ — час "0".."23" без ведущих нулей
    /// (как в примере {"18": 120, "19": 450}), присутствуют только часы с активностью.
    /// </summary>
    public IReadOnlyDictionary<string, long> HourlyActivity { get; init; } = new Dictionary<string, long>();

    /// <summary>
    /// Вхождения фирменных мемов из настройки TRACKED_MEMES: мем (lower-case) -> количество.
    /// Присутствуют только мемы, встретившиеся за сессию хотя бы раз.
    /// </summary>
    public IReadOnlyDictionary<string, long> MemeCounts { get; init; } = new Dictionary<string, long>();

    /// <summary>
    /// «Пульс эфира»: непустые 5-минутные бакеты от старта сессии,
    /// отсортированы по MinuteOffset. График на фронте строится одним запросом
    /// из этой JSONB-колонки; пики хайпа подсвечиваются по TopWord бакета.
    /// </summary>
    public IReadOnlyList<TimelineBucket> TimelineBuckets { get; init; } = Array.Empty<TimelineBucket>();

    /// <summary>«Эмоциональный радар»: счётчики 5 категорий настроения сообщений сессии.</summary>
    public MoodStats MoodStats { get; init; } = MoodStats.Empty;

    /// <summary>
    /// Количество сообщений сессии, содержащих хотя бы одно упоминание вида @ник
    /// (по вхождениям у отдельных зрителей см. ViewerSessionStats.MentionsSent).
    /// </summary>
    public long MentionsCount { get; init; }

    /// <summary>Кумулятивные данные по зрителям за сессию (для session_backup.json).</summary>
    public IReadOnlyList<ViewerTotalEntry> Viewers { get; init; } = Array.Empty<ViewerTotalEntry>();
}
