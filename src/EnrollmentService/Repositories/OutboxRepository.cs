using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed record OutboxEventRecord(
    long SeqId,
    Guid EventId,
    string EventType,
    string EntityType,
    string EntityId,
    int EntityVersion,
    DateTimeOffset OccurredAt,
    string PayloadJson,
    int PublishAttempts
);

public sealed class OutboxRepository
{
    public async Task InsertEventAsync(
        Guid eventId,
        string eventType,
        string entityType,
        string entityId,
        int entityVersion,
        DateTimeOffset occurredAt,
        object payloadData,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        string envelopeJson = JsonSerializer.Serialize(new
        {
            event_id = eventId.ToString("D"),
            event_type = eventType,
            entity_type = entityType,
            entity_id = entityId,
            entity_version = entityVersion,
            occurred_at = occurredAt.UtcDateTime.ToString("O"),
            data = payloadData
        });

        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO outbox_events (
                event_id, event_type, entity_type, entity_id, entity_version, occurred_at, payload
            ) VALUES (
                @eventId, @eventType, @entityType, @entityId, @entityVersion, @occurredAt, @payload::jsonb
            );", conn, tx);

        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("eventType", eventType);
        cmd.Parameters.AddWithValue("entityType", entityType);
        cmd.Parameters.AddWithValue("entityId", entityId);
        cmd.Parameters.AddWithValue("entityVersion", entityVersion);
        cmd.Parameters.AddWithValue("occurredAt", occurredAt);
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Text) { Value = envelopeJson });

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxEventRecord>> LockUnpublishedBatchAsync(
        int batchSize,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT seq_id, event_id, event_type, entity_type, entity_id, entity_version, occurred_at, payload::text, publish_attempts
            FROM outbox_events
            WHERE published_at IS NULL
            ORDER BY occurred_at ASC, seq_id ASC
            FOR UPDATE SKIP LOCKED
            LIMIT @limit;", conn, tx);
        cmd.Parameters.AddWithValue("limit", Math.Max(1, batchSize));

        var items = new List<OutboxEventRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new OutboxEventRecord(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.GetString(7),
                reader.GetInt32(8)));
        }

        return items;
    }

    public async Task MarkPublishedAsync(
        IReadOnlyCollection<Guid> eventIds,
        DateTimeOffset publishedAt,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        if (eventIds.Count == 0)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(@"
            UPDATE outbox_events
            SET published_at = @publishedAt,
                publish_attempts = publish_attempts + 1,
                last_error = NULL
            WHERE event_id = ANY(@eventIds)
              AND published_at IS NULL;", conn, tx);
        cmd.Parameters.AddWithValue("publishedAt", publishedAt);
        cmd.Parameters.AddWithValue("eventIds", eventIds.ToArray());

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordPublishFailureAsync(
        IReadOnlyCollection<Guid> eventIds,
        string errorMessage,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        if (eventIds.Count == 0)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(@"
            UPDATE outbox_events
            SET publish_attempts = publish_attempts + 1,
                last_error = @lastError
            WHERE event_id = ANY(@eventIds)
              AND published_at IS NULL;", conn, tx);
        cmd.Parameters.AddWithValue("eventIds", eventIds.ToArray());
        cmd.Parameters.AddWithValue("lastError", errorMessage.Length > 500 ? errorMessage[..500] : errorMessage);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
