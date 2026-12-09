using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed class NotificationRepository
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly OutboxRepository _outboxRepo;

    public NotificationRepository(IDbConnectionFactory connectionFactory, OutboxRepository outboxRepo)
    {
        _connectionFactory = connectionFactory;
        _outboxRepo = outboxRepo;
    }

    /// <summary>
    /// Транзакційне створення сповіщення з монотонною безпропускною позицією (user_notification_counters)
    /// та синхронним записом у transactional outbox (тема Kafka `notifications`).
    /// </summary>
    public async Task<NotificationDto?> InsertNotificationWithOutboxAsync(
        string userId,
        string? studentId,
        Guid? enrollmentId,
        Guid? operationId,
        string kind,
        string title,
        string message,
        object payload,
        DateTimeOffset createdAt,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default,
        string? dedupKey = null)
    {
        string payloadJson = payload is string rawStr
            ? rawStr
            : JsonSerializer.Serialize(payload);

        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO notifications (
                user_id, student_id, enrollment_id, operation_id, kind, title, message, payload, created_at, dedup_key
            ) VALUES (
                @userId, @studentId, @enrollmentId, @operationId, @kind, @title, @message, @payload::jsonb, @createdAt, @dedupKey
            )
            ON CONFLICT DO NOTHING
            RETURNING position, created_at;", conn, tx);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.Add(new NpgsqlParameter("studentId", NpgsqlDbType.Text) { Value = (object?)studentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("enrollmentId", NpgsqlDbType.Uuid) { Value = (object?)enrollmentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("operationId", NpgsqlDbType.Uuid) { Value = (object?)operationId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("title", title);
        cmd.Parameters.AddWithValue("message", message);
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Text) { Value = payloadJson });
        cmd.Parameters.AddWithValue("createdAt", createdAt);
        cmd.Parameters.Add(new NpgsqlParameter("dedupKey", NpgsqlDbType.Text) { Value = (object?)dedupKey ?? DBNull.Value });

        long assignedPosition;
        DateTimeOffset persistedAt;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }
            assignedPosition = reader.GetInt64(0);
            persistedAt = reader.GetFieldValue<DateTimeOffset>(1);
        }

        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var payloadElement = payloadDoc.RootElement.Clone();

        var notifDto = new NotificationDto(
            assignedPosition,
            kind,
            title,
            message,
            payloadElement,
            persistedAt);

        await _outboxRepo.InsertEventAsync(
            Guid.NewGuid(),
            kind,
            "notification",
            userId,
            (int)Math.Min(int.MaxValue, assignedPosition),
            persistedAt,
            new
            {
                message_type = "notification",
                user_id = userId,
                notification = notifDto
            },
            conn,
            tx,
            cancellationToken,
            topic: "notifications",
            partitionKey: userId);

        return notifDto;
    }

    public async Task<IReadOnlyList<NotificationDto>> ListAfterAsync(
        string userId,
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT position, kind, title, message, payload::text, created_at
            FROM notifications
            WHERE user_id = @userId
              AND position > @after
            ORDER BY position ASC
            LIMIT @limit;", conn);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("after", Math.Max(0, afterPosition));
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 50));

        var items = new List<NotificationDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            using var payloadDoc = JsonDocument.Parse(reader.GetString(4));
            items.Add(new NotificationDto(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                payloadDoc.RootElement.Clone(),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return items;
    }

    public async Task<long> GetHeadPositionAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT COALESCE(last_position, 0)
            FROM user_notification_counters
            WHERE user_id = @userId;", conn);
        cmd.Parameters.AddWithValue("userId", userId);
        var val = await cmd.ExecuteScalarAsync(cancellationToken);
        if (val is long l)
        {
            return l;
        }
        return 0L;
    }

    public async Task SubscribeToGroupAsync(
        string userId,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO group_notification_subscriptions (user_id, group_id, created_at)
            VALUES (@userId, @groupId, NOW())
            ON CONFLICT (user_id, group_id) DO NOTHING;", conn);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("groupId", groupId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UnsubscribeFromGroupAsync(
        string userId,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            DELETE FROM group_notification_subscriptions
            WHERE user_id = @userId AND group_id = @groupId;", conn);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("groupId", groupId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Авторизовані отримувачі сповіщень про групу (підписники, очікуючі другого вибору
    /// та активні учасники групи без розкриття приватних даних інших студентів).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetGroupWatcherUserIdsAsync(
        string groupId,
        string? excludeUserId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT DISTINCT uid
            FROM (
                SELECT user_id AS uid
                FROM group_notification_subscriptions
                WHERE group_id = @groupId
                UNION
                SELECT user_id AS uid
                FROM second_choice_intents
                WHERE (second_group_id = @groupId OR primary_group_id = @groupId)
                  AND status IN ('standby_primary_held', 'pending')
                  AND is_isolated_unsafe_test = FALSE
                UNION
                SELECT wu.id AS uid
                FROM enrollment e
                JOIN web_users wu ON wu.student_id = e.student_id
                WHERE e.group_id = @groupId
                  AND e.status IN ('held', 'confirmed')
            ) sub
            WHERE (@excludeUserId IS NULL OR uid <> @excludeUserId)
            ORDER BY uid ASC;", conn, tx);
        cmd.Parameters.AddWithValue("groupId", groupId);
        cmd.Parameters.Add(new NpgsqlParameter("excludeUserId", NpgsqlDbType.Text) { Value = (object?)excludeUserId ?? DBNull.Value });

        var users = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(reader.GetString(0));
        }

        return users;
    }

    /// <summary>
    /// Узгоджене транзакційне очищення сповіщень та лічильників позицій при адміністративному скиданні
    /// з публікацією події notifications.reset у топік notifications для активних WebSocket-клієнтів.
    /// </summary>
    public async Task ResetNotificationsAndCountersAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using (var cmd = new NpgsqlCommand(@"
            DELETE FROM notifications;
            DELETE FROM user_notification_counters;
            DELETE FROM outbox_events WHERE topic = 'notifications' AND published_at IS NULL;", conn, tx))
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        await _outboxRepo.InsertEventAsync(
            eventId: Guid.NewGuid(),
            eventType: "notifications.reset",
            entityType: "system",
            entityId: "notifications",
            entityVersion: 1,
            occurredAt: now,
            payloadData: new
            {
                message_type = "notifications.reset",
                reason = "admin_reset",
                reset_at = now.UtcDateTime.ToString("O")
            },
            conn: conn,
            tx: tx,
            cancellationToken: cancellationToken,
            topic: "notifications",
            partitionKey: "notifications");
    }
}
