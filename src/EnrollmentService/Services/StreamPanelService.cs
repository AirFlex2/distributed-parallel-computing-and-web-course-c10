using System.Globalization;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

public sealed record EnrollmentStreamEvent(
    string EventId,
    string DisciplineId,
    DateTimeOffset EventTimeUtc
);

/// <summary>
/// Сервіс панелі потокової аналітики С10 (РПО ЛР5 О5.1–О5.5):
///   - GetStreamPanelAsync читає фіналізовані вікна, записані Spark Structured Streaming у PostgreSQL;
///   - ComputeBatchPanelFromKafkaAsync виконує НЕЗАЛЕЖНИЙ пакетний розрахунок тих самих 60s/10s вікон
///     безпосередньо з сирих подій Kafka-топіку `enrollments` (без читання таблиці вікон потоку).
/// </summary>
public sealed class StreamPanelService
{
    private readonly StreamPanelRepository _repo;
    private readonly ServiceOptions _options;

    public StreamPanelService(StreamPanelRepository repo, ServiceOptions options)
    {
        _repo = repo;
        _options = options;
    }

    public async Task<object> GetStreamPanelAsync(string? streamKey, CancellationToken cancellationToken = default)
    {
        string effectiveKey = string.IsNullOrWhiteSpace(streamKey) ? _options.StreamKey : streamKey.Trim();
        var rows = await _repo.GetFinalizedWindowsAsync(effectiveKey, cancellationToken);
        return new
        {
            windows = rows.Select(r => new
            {
                discipline_id = r.DisciplineId,
                window_start = FormatUtc(r.WindowStart),
                window_end = FormatUtc(r.WindowEnd),
                count = r.Count
            }).ToList()
        };
    }

    public async Task<object> ComputeBatchPanelFromKafkaAsync(
        string? topicOverride = null,
        int? watermarkSecondsOverride = null,
        CancellationToken cancellationToken = default)
    {
        string topic = string.IsNullOrWhiteSpace(topicOverride)
            ? _options.KafkaEnrollmentsTopic
            : topicOverride.Trim();
        int watermarkSeconds = watermarkSecondsOverride ?? _options.StreamWatermarkSeconds;

        var rawEvents = ReadAllTopicEvents(topic, _options.KafkaBootstrapServers, cancellationToken);
        var windows = ComputeFinalizedSlidingWindows(rawEvents, watermarkSeconds);

        return await Task.FromResult(new
        {
            windows = windows.Select(w => new
            {
                discipline_id = w.DisciplineId,
                window_start = FormatUtc(w.WindowStart),
                window_end = FormatUtc(w.WindowEnd),
                count = w.Count
            }).ToList()
        });
    }

    public static IReadOnlyList<StreamWindowRow> ComputeFinalizedSlidingWindows(
        IEnumerable<EnrollmentStreamEvent> events,
        int watermarkSeconds)
    {
        var eventList = events.ToList();
        if (eventList.Count == 0)
        {
            return Array.Empty<StreamWindowRow>();
        }

        // 1. Максимальний event_time по всьому вхідному набору (включно з технічною подією tick/__tick__)
        DateTimeOffset maxEventTime = eventList.Max(e => e.EventTimeUtc);
        DateTimeOffset watermarkThreshold = maxEventTime.AddSeconds(-Math.Max(0, watermarkSeconds));

        // 2. Дедуплікація за event_id (усі події з непустим event_id, незалежно від порядку в партиціях Kafka)
        var dedupById = new Dictionary<string, EnrollmentStreamEvent>(StringComparer.Ordinal);
        foreach (var evt in eventList)
        {
            if (string.IsNullOrWhiteSpace(evt.EventId) || string.IsNullOrWhiteSpace(evt.DisciplineId))
            {
                continue;
            }

            if (!dedupById.TryGetValue(evt.EventId, out var prev) || evt.EventTimeUtc < prev.EventTimeUtc)
            {
                dedupById[evt.EventId] = evt;
            }
        }

        // 3. Розкладання предметних подій (без tick/__tick__) у 6 ковзних 60-секундних вікон із кроком 10 с: [start, end)
        const long windowMs = 60_000L;
        const long slideMs = 10_000L;
        long watermarkMs = watermarkThreshold.ToUnixTimeMilliseconds();

        var counts = new Dictionary<(string DisciplineId, long StartMs, long EndMs), long>();

        foreach (var evt in dedupById.Values)
        {
            if (string.Equals(evt.DisciplineId, "tick", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(evt.DisciplineId, "__tick__", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long tMs = evt.EventTimeUtc.ToUnixTimeMilliseconds();
            long alignedMs = Math.DivRem(tMs, slideMs, out long rem) * slideMs;
            if (rem < 0) alignedMs -= slideMs;

            for (int k = 0; k < 6; k++)
            {
                long startMs = alignedMs - (k * slideMs);
                long endMs = startMs + windowMs;
                if (endMs <= watermarkMs)
                {
                    var key = (evt.DisciplineId, startMs, endMs);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }

        return counts
            .OrderBy(kv => kv.Key.StartMs)
            .ThenBy(kv => kv.Key.EndMs)
            .ThenBy(kv => kv.Key.DisciplineId, StringComparer.Ordinal)
            .Select(kv => new StreamWindowRow(
                kv.Key.DisciplineId,
                DateTimeOffset.FromUnixTimeMilliseconds(kv.Key.StartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(kv.Key.EndMs),
                kv.Value))
            .ToList();
    }

    private static List<EnrollmentStreamEvent> ReadAllTopicEvents(
        string topic,
        string bootstrapServers,
        CancellationToken cancellationToken)
    {
        var results = new List<EnrollmentStreamEvent>();

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        var meta = admin.GetMetadata(topic, TimeSpan.FromSeconds(5));
        var topicMeta = meta.Topics.FirstOrDefault(t => string.Equals(t.Topic, topic, StringComparison.Ordinal));
        if (topicMeta == null || topicMeta.Error.IsError || topicMeta.Partitions.Count == 0)
        {
            return results;
        }

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = $"panel-batch-reader-{Guid.NewGuid():N}",
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest
        }).Build();

        var targets = new Dictionary<int, long>();
        var assignments = new List<TopicPartitionOffset>();

        foreach (var p in topicMeta.Partitions)
        {
            var tp = new TopicPartition(topic, new Partition(p.PartitionId));
            var wm = consumer.QueryWatermarkOffsets(tp, TimeSpan.FromSeconds(3));
            if (wm.High.Value > wm.Low.Value)
            {
                targets[p.PartitionId] = wm.High.Value - 1;
                assignments.Add(new TopicPartitionOffset(tp, wm.Low));
            }
        }

        if (assignments.Count == 0)
        {
            return results;
        }

        consumer.Assign(assignments);
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (targets.Count > 0 && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var cr = consumer.Consume(TimeSpan.FromMilliseconds(250));
            if (cr == null)
            {
                continue;
            }

            if (cr.Message?.Value != null && TryParseEvent(cr.Message.Value, out var parsed) && parsed != null)
            {
                results.Add(parsed);
            }

            if (targets.TryGetValue(cr.Partition.Value, out long targetOffset) && cr.Offset.Value >= targetOffset)
            {
                targets.Remove(cr.Partition.Value);
            }
        }

        return results;
    }

    public static bool TryParseEvent(string json, out EnrollmentStreamEvent? parsed)
    {
        parsed = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? eventId = root.TryGetProperty("event_id", out var eid) ? eid.GetString() : null;
            string? discId = root.TryGetProperty("discipline_id", out var did) ? did.GetString() : null;
            string? timeStr = root.TryGetProperty("event_time", out var et) ? et.GetString() : null;
            if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(discId) || string.IsNullOrWhiteSpace(timeStr))
            {
                return false;
            }

            if (!DateTimeOffset.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                return false;
            }

            parsed = new EnrollmentStreamEvent(eventId.Trim(), discId.Trim(), dto);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatUtc(DateTimeOffset dt)
        => dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
