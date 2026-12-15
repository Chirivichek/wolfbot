namespace TwitchChatTracker.Models;

/// <summary>
/// Одно входящее сообщение чата Twitch (PRIVMSG).
/// Единая модель, которую получают все <see cref="Handlers.IChatMessageHandler"/>:
/// статистика, будущие !команды и LLM-обработчики работают именно с ней,
/// а не с сырыми строками IRC.
///
/// Роли пользователя (<see cref="IsBroadcaster"/>/<see cref="IsModerator"/>/<see cref="IsSubscriber"/>)
/// и <see cref="DisplayName"/> берутся из IRCv3-тегов, которые Twitch присылает,
/// если бот запросил capabilities командой <c>CAP REQ :twitch.tv/tags</c>.
/// Если конкретных тегов в строке нет (старый формат без тегов), поля ролей
/// остаются false (кроме fallback для стримера, см. TwitchIrcListener),
/// а DisplayName равен Username.
/// </summary>
/// <param name="Channel">Канал без символа '#', в нижнем регистре.</param>
/// <param name="Username">Логин автора (из префикса ника, всегда lower-case у Twitch).</param>
/// <param name="DisplayName">Отображаемое имя из тега display-name, иначе совпадает с Username.</param>
/// <param name="Message">Текст сообщения как есть (может начинаться с '!' — это будущие !команды).</param>
/// <param name="TimestampUtc">Время сообщения: из тега tmi-sent-ts, иначе момент парсинга (UTC).</param>
/// <param name="IsBroadcaster">Автор — владелец канала (тег badges=broadcaster/... или логин равен каналу).</param>
/// <param name="IsModerator">Автор — модератор канала (тег mod=1 или badges=moderator/...).</param>
/// <param name="IsSubscriber">Автор — подписчик канала (тег subscriber=1 или badges=subscriber/...).</param>
public sealed record TwitchChatMessage(
    string Channel,
    string Username,
    string DisplayName,
    string Message,
    DateTimeOffset TimestampUtc,
    bool IsBroadcaster,
    bool IsModerator,
    bool IsSubscriber)
{
    /// <summary>Сообщение начинается с '!' — кандидат в !команду для будущих обработчиков.</summary>
    public bool IsCommand => Message.StartsWith('!');

    /// <summary>
    /// Имя команды без '!' в нижнем регистре (только первое слово), либо null,
    /// если сообщение не является командой. Удобство для будущего обработчика !команд:
    /// "!stats foo bar" → CommandName="stats", CommandArguments="foo bar".
    /// </summary>
    public string? CommandName
    {
        get
        {
            if (!IsCommand)
            {
                return null;
            }

            var rest = Message[1..];
            var spaceIndex = rest.IndexOf(' ');
            var name = spaceIndex >= 0 ? rest[..spaceIndex] : rest;
            return name.Length == 0 ? null : name.ToLowerInvariant();
        }
    }

    /// <summary>Аргументы команды (всё после первого слова), пустая строка для обычных сообщений.</summary>
    public string CommandArguments
    {
        get
        {
            if (!IsCommand)
            {
                return string.Empty;
            }

            var spaceIndex = Message.IndexOf(' ');
            return spaceIndex >= 0 ? Message[(spaceIndex + 1)..] : string.Empty;
        }
    }
}
