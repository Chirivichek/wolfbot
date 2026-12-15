using TwitchChatTracker.Models;
using TwitchChatTracker.Services;

namespace TwitchChatTracker.Handlers;

/// <summary>
/// Обработчик входящих сообщений чата. Это точка расширения архитектуры:
/// статистика (<see cref="StatsMessageHandler"/>) — первый обработчик,
/// сюда же в будущем подключатся !команды и AI-ответы на базе LLM
/// без переписывания ядра (TwitchIrcListener о них ничего не знает).
///
/// Контракт вызова:
///  - обработчики вызываются последовательно, в порядке регистрации,
///    в потоке чтения IRC;
///  - исключение в одном обработчике логируется слушателем и не мешает
///    остальным обработчикам и приёму сообщений;
///  - долгие операции (LLM-запросы) НЕЛЬЗЯ выполнять прямо в HandleAsync —
///    это заблокирует чтение IRC и ответы PONG. Такой обработчик должен
///    сам поставить работу в очередь / Task.Run, а HandleAsync вернуть быстро.
/// </summary>
public interface IChatMessageHandler
{
    /// <param name="message">Входящее сообщение чата (уже распарсено, включая IRCv3-теги).</param>
    /// <param name="sender">Канал отправки ответов в чат (TwitchIrcListener в режиме записи
    /// или ReadOnly-заглушка в анонимном режиме).</param>
    /// <param name="ct">Отмена при завершении приложения.</param>
    Task HandleAsync(TwitchChatMessage message, IChatSender sender, CancellationToken ct);
}
