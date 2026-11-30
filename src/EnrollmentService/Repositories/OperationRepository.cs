using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed record OperationRecord(
    Guid Id,
    string UserId,
    string StudentId,
    Guid EnrollmentId,
    Guid RequestId,
    string OperationType,
    string Status,
    int Version,
    string? IdempotencyKey,
    string? RequestPayloadHash,
    string? EffectId,
    string? ResultJson,
    string? ErrorCode,
    string? ErrorReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string GroupId
)
{
    public OperationResponseDto ToDto()
    {
        OperationResultDto? resultDto = null;
        if (!string.IsNullOrWhiteSpace(ResultJson))
        {
            try
            {
                resultDto = JsonSerializer.Deserialize<OperationResultDto>(ResultJson);
            }
            catch
            {
                resultDto = null;
            }
        }

        return new OperationResponseDto(
            Id.ToString("D"),
            OperationType,
            Status,
            Version,
            EnrollmentId.ToString("D"),
            RequestId.ToString("D"),
            StudentId,
            GroupId,
            resultDto,
            ErrorReason,
            ErrorReason,
            CreatedAt,
            UpdatedAt,
            StartedAt,
            FinishedAt);
    }
}

public sealed class OperationRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public OperationRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<OperationRecord?> GetByIdForOwnerAsync(
        Guid operationId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT o.id, o.user_id, o.student_id, o.enrollment_id, o.request_id, o.operation_type,
                   o.status, o.version, o.idempotency_key, o.request_payload_hash, o.effect_id,
                   o.result_json, o.error_code, o.error_reason, o.created_at, o.updated_at,
                   o.started_at, o.finished_at, e.group_id
            FROM operations o
            JOIN enrollment e ON e.id = o.enrollment_id
            WHERE o.id = @id AND o.user_id = @userId;", conn);
        cmd.Parameters.AddWithValue("id", operationId);
        cmd.Parameters.AddWithValue("userId", userId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task<OperationRecord?> GetByIdempotencyKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT o.id, o.user_id, o.student_id, o.enrollment_id, o.request_id, o.operation_type,
                   o.status, o.version, o.idempotency_key, o.request_payload_hash, o.effect_id,
                   o.result_json, o.error_code, o.error_reason, o.created_at, o.updated_at,
                   o.started_at, o.finished_at, e.group_id
            FROM operations o
            JOIN enrollment e ON e.id = o.enrollment_id
            WHERE o.idempotency_key = @key;", conn, tx);
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task<bool> HasActiveOperationForEnrollmentAsync(
        Guid enrollmentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT EXISTS(
                SELECT 1
                FROM operations
                WHERE enrollment_id = @enrollmentId
                  AND status IN ('pending', 'running')
            );", conn, tx);
        cmd.Parameters.AddWithValue("enrollmentId", enrollmentId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    public async Task InsertPendingOperationAsync(
        Guid operationId,
        string userId,
        string studentId,
        Guid enrollmentId,
        Guid requestId,
        string? idempotencyKey,
        string? requestPayloadHash,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO operations (
                id, user_id, student_id, enrollment_id, request_id, operation_type,
                status, version, idempotency_key, request_payload_hash, created_at, updated_at
            ) VALUES (
                @id, @userId, @studentId, @enrollmentId, @requestId, 'enrollment.registration',
                'pending', 1, @idempotencyKey, @requestPayloadHash, @nowUtc, @nowUtc
            );", conn, tx);
        cmd.Parameters.AddWithValue("id", operationId);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("enrollmentId", enrollmentId);
        cmd.Parameters.AddWithValue("requestId", requestId);
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlDbType.Text) { Value = (object?)idempotencyKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("requestPayloadHash", NpgsqlDbType.Text) { Value = (object?)requestPayloadHash ?? DBNull.Value });
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OperationRecord?> GetForUpdateAsync(
        Guid operationId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT o.id, o.user_id, o.student_id, o.enrollment_id, o.request_id, o.operation_type,
                   o.status, o.version, o.idempotency_key, o.request_payload_hash, o.effect_id,
                   o.result_json, o.error_code, o.error_reason, o.created_at, o.updated_at,
                   o.started_at, o.finished_at, e.group_id
            FROM operations o
            JOIN enrollment e ON e.id = o.enrollment_id
            WHERE o.id = @id
            FOR UPDATE OF o;", conn, tx);
        cmd.Parameters.AddWithValue("id", operationId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task MarkRunningAsync(
        Guid operationId,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE operations
            SET status = 'running',
                version = version + 1,
                started_at = COALESCE(started_at, @nowUtc),
                updated_at = @nowUtc
            WHERE id = @id
              AND status = 'pending';", conn, tx);
        cmd.Parameters.AddWithValue("id", operationId);
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkCompletedAsync(
        Guid operationId,
        string status,
        string? effectId,
        string? resultJson,
        string? errorCode,
        string? errorReason,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE operations
            SET status = @status,
                version = version + 1,
                effect_id = COALESCE(@effectId, effect_id),
                result_json = @resultJson,
                error_code = @errorCode,
                error_reason = @errorReason,
                started_at = COALESCE(started_at, @nowUtc),
                finished_at = COALESCE(finished_at, @nowUtc),
                updated_at = @nowUtc
            WHERE id = @id
              AND status IN ('pending', 'running');", conn, tx);
        cmd.Parameters.AddWithValue("id", operationId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.Add(new NpgsqlParameter("effectId", NpgsqlDbType.Text) { Value = (object?)effectId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("resultJson", NpgsqlDbType.Text) { Value = (object?)resultJson ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("errorCode", NpgsqlDbType.Text) { Value = (object?)errorCode ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("errorReason", NpgsqlDbType.Text) { Value = (object?)errorReason ?? DBNull.Value });
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> IsMessageProcessedAsync(
        string handlerId,
        Guid eventId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT EXISTS(
                SELECT 1
                FROM processed_messages
                WHERE handler_id = @handlerId AND event_id = @eventId
            );", conn, tx);
        cmd.Parameters.AddWithValue("handlerId", handlerId);
        cmd.Parameters.AddWithValue("eventId", eventId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    public async Task InsertProcessedMessageAsync(
        string handlerId,
        Guid eventId,
        DateTimeOffset processedAt,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO processed_messages (handler_id, event_id, processed_at)
            VALUES (@handlerId, @eventId, @processedAt)
            ON CONFLICT (handler_id, event_id) DO NOTHING;", conn, tx);
        cmd.Parameters.AddWithValue("handlerId", handlerId);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("processedAt", processedAt);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task InsertNotificationIdempotentAsync(
        string userId,
        string studentId,
        Guid enrollmentId,
        Guid operationId,
        string kind,
        string title,
        string message,
        object payload,
        DateTimeOffset createdAt,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        string payloadJson = JsonSerializer.Serialize(payload);

        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO notifications (
                user_id, student_id, enrollment_id, operation_id, kind, title, message, payload, created_at
            ) VALUES (
                @userId, @studentId, @enrollmentId, @operationId, @kind, @title, @message, @payload::jsonb, @createdAt
            )
            ON CONFLICT (operation_id, kind) WHERE operation_id IS NOT NULL DO NOTHING;", conn, tx);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("enrollmentId", enrollmentId);
        cmd.Parameters.AddWithValue("operationId", operationId);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("title", title);
        cmd.Parameters.AddWithValue("message", message);
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Text) { Value = payloadJson });
        cmd.Parameters.AddWithValue("createdAt", createdAt);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static OperationRecord MapRecord(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetGuid(3),
        reader.GetGuid(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetInt32(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.GetFieldValue<DateTimeOffset>(14),
        reader.GetFieldValue<DateTimeOffset>(15),
        reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
        reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
        reader.GetString(18));
}
