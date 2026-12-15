namespace TwitchChatTracker.Services;

/// <summary>
/// Отправка сообщений в чат Twitch. Реализуется TwitchIrcListener:
/// если в .env заданы BOT_USERNAME и BOT_OAUTH_TOKEN, бот залогинился
/// под этим аккаунтом и PRIVMSG реально уходит в канал; если не заданы
/// (анонимный режим justinfan...), отправка не выполняется, а только
/// пишется в лог "[ReadOnly] Пропущена отправка в чат: ...".
/// Обработчики (<see cref="Handlers.IChatMessageHandler"/>) зависят только
/// от этого интерфейса и не знают, какой режим активен.
/// </summary>
public interface IChatSender
{
    /// <param name="channel">Канал без символа '#' (символ на входе допустим и будет срезан).</param>
    /// <param name="text">Текст сообщения (переводы строки вырезаются, защита от IRC-инъекций).</param>
    /// <param name="ct">Отмена при завершении приложения.</param>
    Task SendMessageAsync(string channel, string text, CancellationToken ct);
}
