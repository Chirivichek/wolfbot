using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TwitchChatTracker.Configuration;
using TwitchChatTracker.Handlers;
using TwitchChatTracker.Models;

namespace TwitchChatTracker.Services;

/// <summary>
/// Отправка накопленной статистики в Supabase через PostgREST (стандартный HttpClient,
/// без сторонних SDK — важно для Termux).
///
/// Вызываются RPC-функции из supabase_schema.sql (ровно два POST на flush):
///  - record_viewer_activity_batch(p_channel, p_stream_date, p_seen_at, p_deltas)
///    одним запросом за всех зрителей с дельтами за интервал;
///  - upsert_stream_session(p_session_id, p_channel, p_session_date, p_started_at,
///                           p_ended_at, p_total_messages, p_unique_chatters,
///                           p_peak_unique_chatters, p_top_words,
///                           p_first_chatter_username, p_caps_messages,
///                           p_questions_count, p_hourly_activity, p_meme_counts,
///                           p_timeline_buckets, p_mood_stats, p_mentions_count)
///
/// Если Supabase не настроен (DryRun) — ничего не отправляется, сводка пишется
/// в session_backup.json. Исключений наружу не бросает: любая сетевая ошибка
/// логируется, дельты не помечаются отправленными и уйдут следующим flush-ем.
/// </summary>
public sealed class SupabaseSyncService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions BackupJsonOptions = new() { WriteIndented = true };

    private readonly BotConfig _config;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private bool _disposed;

    public SupabaseSyncService(BotConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Один цикл синхронизации: забрать дельты из StatsMessageHandler, отправить их (или в DryRun —
    /// записать бэкап) и, только при успехе, помечают дельты отправленными.
    /// Возвращает true, если всё отправлено / записано успешно.
    /// </summary>
    public async Task<bool> FlushAsync(StatsMessageHandler statsHandler, CancellationToken cancellationToken)
    {
        var deltas = statsHandler.GetPendingDeltas();
        var summary = statsHandler.CreateSnapshot();

        if (deltas.Count == 0)
        {
            Console.WriteLine("[Sync] Новых сообщений с прошлого flush нет — пропускаем.");
            return true;
        }

        if (!_config.IsSupabaseConfigured)
        {
            return FlushToLocalBackup(statsHandler, summary, deltas);
        }

        try
        {
            var streamDate = summary.StartedAtUtc.UtcDateTime.ToString("yyyy-MM-dd");

            // Все зрители одним batch-запросом (раньше был POST на каждого).
            // Внутри функции дата предыдущего стрима канала считается по уже
            // сохранённым сессиям (< текущей), поэтому порядок вызовов не критичен,
            // но зрителей шлём первыми, сессию — следом (как раньше).
            var payloadDeltas = deltas.Select(delta => new Dictionary<string, object?>
            {
                ["username"] = delta.Username.ToLowerInvariant(),
                ["display_name"] = delta.DisplayName,
                ["message_delta"] = delta.MessageCountDelta,
                ["chars_delta"] = delta.CharacterCountDelta,
                ["is_subscriber"] = delta.IsSubscriber,
                ["is_moderator"] = delta.IsModerator,
                ["is_first_chatter"] = delta.IsFirstChatter,
                // Точное время последнего сообщения зрителя; SQL откатится на p_seen_at, если поля нет.
                ["seen_at"] = delta.LastSeenUtc.ToString("o")
            }).ToList();

            await CallRpcAsync("record_viewer_activity_batch", new Dictionary<string, object?>
            {
                ["p_channel"] = summary.Channel,
                ["p_stream_date"] = streamDate,
                ["p_seen_at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["p_deltas"] = payloadDeltas
            }, cancellationToken).ConfigureAwait(false);

            await CallRpcAsync("upsert_stream_session", new Dictionary<string, object?>
            {
                ["p_session_id"] = summary.SessionId.ToString(),
                ["p_channel"] = summary.Channel,
                ["p_session_date"] = streamDate,
                ["p_started_at"] = summary.StartedAtUtc.ToString("o"),
                ["p_ended_at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["p_total_messages"] = summary.TotalMessages,
                ["p_unique_chatters"] = summary.UniqueChatters,
                ["p_peak_unique_chatters"] = summary.PeakUniqueChatters,
                ["p_top_words"] = summary.TopWords,
                ["p_first_chatter_username"] = summary.FirstChatterUsername,
                ["p_caps_messages"] = summary.CapsMessages,
                ["p_questions_count"] = summary.QuestionsCount,
                ["p_hourly_activity"] = summary.HourlyActivity,
                ["p_meme_counts"] = summary.MemeCounts,
                // «Пульс эфира» для графика на фронте: ключи camelCase ровно как в спецификации JSONB.
                ["p_timeline_buckets"] = summary.TimelineBuckets.Select(bucket => new Dictionary<string, object?>
                {
                    ["minuteOffset"] = bucket.MinuteOffset,
                    ["timestampUtc"] = bucket.TimestampUtc.ToString("o"),
                    ["messages"] = bucket.Messages,
                    ["uniqueChatters"] = bucket.UniqueChatters,
                    ["topWord"] = bucket.TopWord
                }).ToList(),
                ["p_mood_stats"] = new Dictionary<string, object?>
                {
                    ["laughter"] = summary.MoodStats.Laughter,
                    ["hype"] = summary.MoodStats.Hype,
                    ["curiosity"] = summary.MoodStats.Curiosity,
                    ["love"] = summary.MoodStats.Love,
                    ["copypasta"] = summary.MoodStats.Copypasta
                },
                ["p_mentions_count"] = summary.MentionsCount
            }, cancellationToken).ConfigureAwait(false);

            statsHandler.MarkDeltasSynced(deltas);
            Console.WriteLine(
                $"[Sync] Отправлено в Supabase: {deltas.Count} зрителей, всего сообщений за сессию: {summary.TotalMessages}.");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("[Sync] Отправка отменена — дельты не помечены, уйдут следующим flush-ем.");
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            // Не падаем и не помечаем дельты: следующий PeriodicTimer повторит отправку.
            Console.WriteLine($"[Sync] Ошибка отправки в Supabase (повторим через { _config.FlushIntervalSeconds } с): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// DryRun: записать кумулятивную сводку сессии в session_backup.json.
    /// Файл перезаписывается каждой успешной отправкой, в нём всегда последняя
    /// полная картина сессии (общие счётчики любого зрителя можно восстановить
    /// и вручную загрузить в Supabase SQL Editor / через psql при необходимости).
    /// </summary>
    private bool FlushToLocalBackup(
        StatsMessageHandler statsHandler,
        StreamSessionSummary summary,
        IReadOnlyList<ViewerDeltaEntry> deltas)
    {
        try
        {
            var backup = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
                note = "DryRun backup: Supabase не настроен. Заполни SUPABASE_URL/SUPABASE_KEY в .env для реальной отправки.",
                session = new
                {
                    summary.SessionId,
                    summary.Channel,
                    summary.StartedAtUtc,
                    summary.TotalMessages,
                    summary.UniqueChatters,
                    summary.PeakUniqueChatters,
                    summary.TopWords,
                    summary.FirstChatterUsername,
                    summary.CapsMessages,
                    summary.QuestionsCount,
                    summary.HourlyActivity,
                    summary.MemeCounts,
                    summary.TimelineBuckets,
                    summary.MoodStats,
                    summary.MentionsCount,
                    summary.Viewers
                },
                flushedDeltas = deltas
            };

            var json = JsonSerializer.Serialize(backup, BackupJsonOptions);
            File.WriteAllText(
                Path.Combine(Directory.GetCurrentDirectory(), "session_backup.json"),
                json,
                Encoding.UTF8);

            statsHandler.MarkDeltasSynced(deltas);
            Console.WriteLine(
                $"[DryRun] Сводка готова к отправке: сообщений={summary.TotalMessages}, " +
                $"уникальных={summary.UniqueChatters}, зрителей в дельте={deltas.Count} -> session_backup.json");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[DryRun] Не удалось записать session_backup.json: {ex.Message}");
            return false;
        }
    }

    /// <summary>Вызов RPC PostgREST: POST /rest/v1/rpc/{name} с apikey и Authorization Bearer.</summary>
    private async Task CallRpcAsync(
        string functionName,
        Dictionary<string, object?> payload,
        CancellationToken cancellationToken)
    {
        var url = $"{_config.SupabaseUrl}/rest/v1/rpc/{functionName}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("apikey", _config.SupabaseKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.SupabaseKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Supabase RPC {functionName} вернул {(int)response.StatusCode} {response.StatusCode}: {Trim(body)}");
        }
    }

    private static string Trim(string text) =>
        text.Length <= 500 ? text : text[..500] + "…";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }
}
