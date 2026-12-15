using TwitchChatTracker.Configuration;
using TwitchChatTracker.Services;

// Точка входа: загрузить конфиг, запустить IRC-слушатель и фоновый таймер
// синхронизации с Supabase. Ctrl+C => финальная отправка и плавное завершение.

var config = BotConfig.Load();

Console.WriteLine("=== Twitch Chat Tracker ===");
Console.WriteLine($"Канал: #{config.TwitchChannel}");
Console.WriteLine($"Интервал flush: {config.FlushIntervalSeconds} с");
Console.WriteLine($"AUTO_EXIT_WHEN_OFFLINE: {config.AutoExitWhenOffline}");
Console.WriteLine(config.IsSupabaseConfigured
    ? $"Supabase: {config.SupabaseUrl} (режим отправки включён)"
    : "Supabase не настроен (SUPABASE_URL/SUPABASE_KEY пусты или шаблонные) — DryRun, пишем в session_backup.json");
Console.WriteLine("Остановка: Ctrl+C (перед выходом будет финальная отправка статистики).");
Console.WriteLine();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Не даём процессу умереть мгновенно: отменяем токен и даём код ниже
    // сделать финальный flush и закрыть соединение аккуратно.
    e.Cancel = true;
    Console.WriteLine("\n[Shutdown] Получен Ctrl+C, завершаем работу...");
    cts.Cancel();
};

var listener = new TwitchIrcListener(config);
using var syncService = new SupabaseSyncService(config);

var listenerTask = Task.Run(() => listener.RunAsync(cts.Token));

try
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.FlushIntervalSeconds));
    while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
    {
        await syncService.FlushAsync(listener, cts.Token).ConfigureAwait(false);
    }
}
catch (OperationCanceledException)
{
    // Нормальный путь завершения по Ctrl+C.
}

// Финальная отправка — уже отдельным токеном с таймаутом, потому что основной cts отменён.
Console.WriteLine("[Shutdown] Финальная отправка статистики...");
try
{
    using var finalCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await syncService.FlushAsync(listener, finalCts.Token).ConfigureAwait(false);
}
catch (Exception ex)
{
    Console.WriteLine($"[Shutdown] Финальная отправка не удалась: {ex.Message} " +
                      "(если это DryRun — проверь session_backup.json).");
}

// Даём слушателю остановиться (сокет закрывается по отмене), но не висим вечно.
try
{
    await listenerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
}
catch (TimeoutException)
{
    Console.WriteLine("[Shutdown] Слушатель не остановился за 5 с — выходим принудительно.");
}
catch (OperationCanceledException)
{
    // Ожидаемо при отмене.
}

var finalSummary = listener.CreateSnapshot();
Console.WriteLine(
    $"[Shutdown] Готово. Сессия #{finalSummary.SessionId}: сообщений={finalSummary.TotalMessages}, " +
    $"уникальных чаттеров={finalSummary.UniqueChatters}, пик/мин={finalSummary.PeakUniqueChatters}. Пока!");
