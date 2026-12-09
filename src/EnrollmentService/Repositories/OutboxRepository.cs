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
    int PublishAttempts,
    string Topic = "domain-events",
    string? PartitionKey = null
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
        CancellationToken cancellationToken = default,
        string topic = "domain-events",
        string? partitionKey = null)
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

        await InsertSerializedAsync(
            eventId,
            eventType,
            entityType,
            entityId,
            entityVersion,
            occurredAt,
            envelopeJson,
            topic,
            partitionKey ?? entityId,
            conn,
            tx,
            cancellationToken);
    }

    public async Task InsertRawEventAsync(
        Guid eventId,
        string eventType,
        string entityType,
        string entityId,
        int entityVersion,
        DateTimeOffset occurredAt,
        string payloadJson,
        string topic,
        string partitionKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await InsertSerializedAsync(
            eventId,
            eventType,
            entityType,
            entityId,
            entityVersion,
            occurredAt,
            payloadJson,
            topic,
            partitionKey,
            conn,
            tx,
            cancellationToken);
    }

    private static async Task InsertSerializedAsync(
        Guid eventId,
        string eventType,
        string entityType,
        string entityId,
        int entityVersion,
        DateTimeOffset occurredAt,
        string payloadJson,
        string topic,
        string partitionKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO outbox_events (
                event_id, event_type, entity_type, entity_id, entity_version, occurred_at, payload, topic, partition_key
            ) VALUES (
                @eventId, @eventType, @entityType, @entityId, @entityVersion, @occurredAt, @payload::jsonb, @topic, @partitionKey
            )
            ON CONFLICT (event_id) DO NOTHING;", conn, tx);

        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("eventType", eventType);
        cmd.Parameters.AddWithValue("entityType", entityType);
        cmd.Parameters.AddWithValue("entityId", entityId);
        cmd.Parameters.AddWithValue("entityVersion", entityVersion);
        cmd.Parameters.AddWithValue("occurredAt", occurredAt);
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Text) { Value = payloadJson });
        cmd.Parameters.AddWithValue("topic", string.IsNullOrWhiteSpace(topic) ? "domain-events" : topic.Trim());
        cmd.Parameters.AddWithValue("partitionKey", string.IsNullOrWhiteSpace(partitionKey) ? entityId : partitionKey);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxEventRecord>> LockUnpublishedBatchAsync(
        int batchSize,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default,
        string? topicFilter = null)
    {
        string whereTopic = string.IsNullOrWhiteSpace(topicFilter)
            ? string.Empty
            : "AND COALESCE(topic, 'domain-events') = @topicFilter";

        await using var cmd = new NpgsqlCommand($@"
            SELECT seq_id, event_id, event_type, entity_type, entity_id, entity_version, occurred_at, payload::text, publish_attempts,
                   COALESCE(topic, 'domain-events') AS topic,
                   COALESCE(partition_key, entity_id) AS partition_key
            FROM outbox_events
            WHERE published_at IS NULL
              {whereTopic}
            ORDER BY occurred_at ASC, seq_id ASC
            FOR UPDATE SKIP LOCKED
            LIMIT @limit;", conn, tx);
        cmd.Parameters.AddWithValue("limit", Math.Max(1, batchSize));
        if (!string.IsNullOrWhiteSpace(topicFilter))
        {
            cmd.Parameters.AddWithValue("topicFilter", topicFilter.Trim());
        }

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
                reader.GetInt32(8),
                reader.GetString(9),
                reader.GetString(10)));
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
