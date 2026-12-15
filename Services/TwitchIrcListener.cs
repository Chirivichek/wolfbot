using System.Globalization;
using System.Net.Sockets;
using System.Text;
using TwitchChatTracker.Configuration;
using TwitchChatTracker.Handlers;
using TwitchChatTracker.Models;

namespace TwitchChatTracker.Services;

/// <summary>
/// Лёгкий отказоустойчивый клиент Twitch IRC поверх стандартного TcpClient.
/// Никаких сторонних библиотек: только System.Net.Sockets из BCL, поэтому
/// приложение стабильно работает в Termux на телефоне и в self-contained сборке.
///
/// Роль в архитектуре сужена до транспорта: подключается, авторизуется,
/// отвечает на PING, парсит PRIVMSG (включая IRCv3-теги, запрошенные через
/// CAP REQ :twitch.tv/tags) и раздаёт <see cref="TwitchChatMessage"/> всем
/// зарегистрированным <see cref="IChatMessageHandler"/>. Статистика, !команды
/// и будущие LLM-обработчики живут снаружи и ядро переписывать не требуют.
///
/// Два режима входа:
///  - если заданы BOT_USERNAME и BOT_OAUTH_TOKEN: вход под аккаунтом бота,
///    <see cref="SendMessageAsync"/> реально пишет PRIVMSG в чат;
///  - иначе анонимный read-only: PASS SCHMOOPIIE + NICK justinfanXXXXX,
///    а SendMessageAsync только логирует "[ReadOnly] Пропущена отправка в чат: ...".
/// </summary>
public sealed class TwitchIrcListener : IChatSender
{
    public const string IrcHost = "irc.chat.twitch.tv";
    public const int IrcPort = 6667;

    /// <summary>Лимит длины сообщения Twitch IRC (текст после "PRIVMSG #chan :").</summary>
    private const int MaxChatMessageLength = 500;

    private readonly BotConfig _config;
    private readonly IReadOnlyList<IChatMessageHandler> _handlers;

    // StreamWriter не потокобезопасен: все записи в сокет (PONG, JOIN, PRIVMSG
    // от обработчиков) сериализуются через этот семафор.
    private readonly SemaphoreSlim _writerLock = new(1, 1);

    // Writer текущего соединения; null между переподключениями.
    // Ссылка ставится/снимается только циклом соединения, читается из SendMessageAsync.
    private volatile StreamWriter? _activeWriter;

    public TwitchIrcListener(BotConfig config, IEnumerable<IChatMessageHandler>? handlers = null)
    {
        _config = config;
        _handlers = handlers?.ToArray() ?? Array.Empty<IChatMessageHandler>();
    }

    /// <summary>Зарегистрированные обработчики в порядке вызова (порядок регистрации).</summary>
    public IReadOnlyList<IChatMessageHandler> Handlers => _handlers;

    /// <summary>Есть ли сейчас живое соединение с IRC.</summary>
    public volatile bool IsConnected;

    /// <summary>
    /// Отправить сообщение в чат канала: "PRIVMSG #{channel} :{text}".
    /// В анонимном режиме (нет BOT_USERNAME/BOT_OAUTH_TOKEN) ничего не отправляет,
    /// а пишет "[ReadOnly] Пропущена отправка в чат: {text}" — обработчики могут
    /// спокойно вызывать этот метод, не зная режима.
    /// </summary>
    public async Task SendMessageAsync(string channel, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Console.WriteLine("[Send] Пустое сообщение — отправка пропущена.");
            return;
        }

        // Защита от IRC-инъекций: переводы строк в тексте недопустимы в протоколе.
        var safeText = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (safeText.Length > MaxChatMessageLength)
        {
            safeText = safeText[..MaxChatMessageLength];
        }

        if (!_config.IsBotWriteEnabled)
        {
            Console.WriteLine($"[ReadOnly] Пропущена отправка в чат: {safeText}");
            return;
        }

        var writer = _activeWriter;
        if (writer is null || !IsConnected)
        {
            Console.WriteLine($"[Send] Нет соединения с IRC — сообщение не отправлено: {safeText}");
            return;
        }

        var normalizedChannel = channel.Trim().TrimStart('#').ToLowerInvariant();
        if (normalizedChannel.Length == 0)
        {
            Console.WriteLine("[Send] Пустое имя канала — отправка пропущена.");
            return;
        }

        await _writerLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // AutoFlush=true у writer: WriteLine сразу уходит в сокет.
            await writer.WriteLineAsync($"PRIVMSG #{normalizedChannel} :{safeText}").ConfigureAwait(false);
            Console.WriteLine($"[Send] #{normalizedChannel}: {safeText}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Обрыв произошёл между проверкой соединения и записью: не падаем,
            // обработает цикл переподключения.
            Console.WriteLine($"[Send] Не удалось отправить сообщение (соединение оборвалось): {ex.Message}");
        }
        finally
        {
            _writerLock.Release();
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

    /// <summary>Одно TCP-соединение: авторизация, запрос тегов, JOIN канала, чтение строк до обрыва.</summary>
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
            // Протокольные записи (PONG ниже) идут тем же путём, что и PRIVMSG
            // от обработчиков, — через общий замок, чтобы строки не перемешались.
            await _writerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            finally
            {
                _writerLock.Release();
            }
        }

        try
        {
            _activeWriter = writer;

            // Авторизация: аккаунт бота с OAuth, если настроен; иначе аноним justinfan.
            var useBotAccount = _config.IsBotWriteEnabled;
            var nick = useBotAccount
                ? _config.BotUsername
                : $"justinfan{Random.Shared.Next(10000, 100000)}";
            var pass = useBotAccount ? _config.BotOAuthToken : "SCHMOOPIIE";

            await SendLineAsync($"PASS {pass}").ConfigureAwait(false);
            await SendLineAsync($"NICK {nick}").ConfigureAwait(false);
            // Запрашиваем IRCv3-теги (display-name, badges, mod, subscriber, tmi-sent-ts):
            // без этого Twitch шлёт голые PRIVMSG без ролей и отображаемых имён.
            await SendLineAsync("CAP REQ :twitch.tv/tags").ConfigureAwait(false);
            await SendLineAsync($"JOIN #{_config.TwitchChannel}").ConfigureAwait(false);

            IsConnected = true;
            Console.WriteLine(useBotAccount
                ? $"[IRC] Подключено как {nick} (режим записи в чат), канал #{_config.TwitchChannel}"
                : $"[IRC] Подключено анонимно как {nick} (read-only), канал #{_config.TwitchChannel}");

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

                if (TryParsePrivmsg(line, out var message) && message is not null)
                {
                    await DispatchMessageAsync(message, cancellationToken).ConfigureAwait(false);
                }
                // Остальные строки (001 Welcome, JOIN/PART-эхо, NOTICE, ROOMSTATE и т.д.) игнорируем:
                // обработчикам нужны только PRIVMSG.
            }
        }
        finally
        {
            IsConnected = false;
            if (ReferenceEquals(_activeWriter, writer))
            {
                _activeWriter = null;
            }
        }
    }

    /// <summary>
    /// Раздать сообщение всем обработчикам последовательно, в порядке регистрации.
    /// Ошибка одного обработчика изолируется: логируется и не мешает остальным
    /// и приёму сообщений. Отмену (Ctrl+C) пробрасываем наверх.
    /// </summary>
    private async Task DispatchMessageAsync(TwitchChatMessage message, CancellationToken cancellationToken)
    {
        foreach (var handler in _handlers)
        {
            try
            {
                await handler.HandleAsync(message, this, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[Handler] {handler.GetType().Name} упал на сообщении от {message.Username}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Распарсить строку PRIVMSG в <see cref="TwitchChatMessage"/>.
    /// Поддерживает необязательный префикс IRCv3-тегов:
    /// "@display-name=Имя;badges=broadcaster/1,subscriber/12;mod=1;subscriber=0;tmi-sent-ts=1700000000000 :nick!nick@host PRIVMSG #channel :текст".
    /// Роли: broadcaster/moderator/subscriber — из тегов badges, mod, subscriber;
    /// если тегов нет, broadcaster дополнительно определяется равенством логина каналу.
    /// </summary>
    public static bool TryParsePrivmsg(string line, out TwitchChatMessage? message)
    {
        message = null;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        var rest = line;
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Необязательные IRCv3-теги в начале строки: "@k=v;k2=v2 ".
        if (rest[0] == '@')
        {
            var spaceIndex = rest.IndexOf(' ');
            if (spaceIndex < 0)
            {
                return false;
            }

            foreach (var pair in rest[1..spaceIndex].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    tags[pair[..eq]] = UnescapeTagValue(pair[(eq + 1)..]);
                }
                else
                {
                    tags[pair] = string.Empty;
                }
            }

            rest = rest[(spaceIndex + 1)..];
        }

        // Префикс отправителя: ":nick!nick@host".
        if (rest.Length == 0 || rest[0] != ':')
        {
            return false;
        }

        var bangIndex = rest.IndexOf('!', StringComparison.Ordinal);
        if (bangIndex <= 1)
        {
            return false;
        }

        var username = rest[1..bangIndex];

        var privmsgMarker = " PRIVMSG ";
        var privmsgIndex = rest.IndexOf(privmsgMarker, StringComparison.OrdinalIgnoreCase);
        if (privmsgIndex < 0)
        {
            return false;
        }

        var targetStart = privmsgIndex + privmsgMarker.Length;
        var colonIndex = rest.IndexOf(':', targetStart);
        if (colonIndex < 0)
        {
            return false;
        }

        // Цель вида "#channel " (перед ':' хвостового параметра обычно пробел) — обрезаем оба края.
        var channel = rest[targetStart..colonIndex].Trim().TrimStart('#').ToLowerInvariant();
        if (channel.Length == 0)
        {
            return false;
        }

        var text = rest[(colonIndex + 1)..];

        var displayName = tags.TryGetValue("display-name", out var tagDisplayName) && tagDisplayName.Length > 0
            ? tagDisplayName
            : username;

        var badges = tags.TryGetValue("badges", out var tagBadges) ? tagBadges : string.Empty;
        var isBroadcaster = HasBadge(badges, "broadcaster")
            || string.Equals(username, channel, StringComparison.OrdinalIgnoreCase);
        var isModerator = HasBadge(badges, "moderator")
            || tags.TryGetValue("mod", out var mod) && mod == "1";
        var isSubscriber = HasBadge(badges, "subscriber")
            || tags.TryGetValue("subscriber", out var subscriber) && subscriber == "1";

        // tmi-sent-ts — миллисекунды с эпохи; без тега берём момент парсинга.
        var timestampUtc = tags.TryGetValue("tmi-sent-ts", out var sentTs)
            && long.TryParse(sentTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var millis)
            ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
            : DateTimeOffset.UtcNow;

        message = new TwitchChatMessage(
            Channel: channel,
            Username: username,
            DisplayName: displayName,
            Message: text,
            TimestampUtc: timestampUtc,
            IsBroadcaster: isBroadcaster,
            IsModerator: isModerator,
            IsSubscriber: isSubscriber);
        return true;
    }

    /// <summary>
    /// Совместимость со старой сигнатурой парсера (ник + текст).
    /// Новый код должен использовать <see cref="TryParsePrivmsg(string, out TwitchChatMessage?)"/>.
    /// </summary>
    public static bool TryParsePrivmsg(
        string line,
        string channel,
        out string username,
        out string message)
    {
        username = string.Empty;
        message = string.Empty;

        if (!TryParsePrivmsg(line, out var parsed) || parsed is null
            || !string.Equals(parsed.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        username = parsed.Username;
        message = parsed.Message;
        return true;
    }

    /// <summary>Есть ли бейдж вида "name/level" в теге badges ("broadcaster/1,subscriber/12").</summary>
    private static bool HasBadge(string badges, string badgeName)
    {
        if (badges.Length == 0)
        {
            return false;
        }

        foreach (var badge in badges.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var slash = badge.IndexOf('/');
            var name = slash >= 0 ? badge[..slash] : badge;
            if (string.Equals(name, badgeName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Экранирование IRCv3: "\s" → пробел, "\:" → ';', "\\" → '\',
    /// "\r" → CR, "\n" → LF (порядок и обратные слэши обрабатываются в один проход).
    /// </summary>
    private static string UnescapeTagValue(string value)
    {
        if (!value.Contains('\\'))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                builder.Append(value[++i] switch
                {
                    's' => ' ',
                    ':' => ';',
                    '\\' => '\\',
                    'r' => '\r',
                    'n' => '\n',
                    var other => other
                });
            }
            else
            {
                builder.Append(value[i]);
            }
        }

        return builder.ToString();
    }
}
