using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed record SecondChoiceIntentRecord(
    Guid Id,
    Guid RequestId,
    string UserId,
    string StudentId,
    string PrimaryGroupId,
    string PrimaryDisciplineId,
    Guid? PrimaryEnrollmentId,
    string? PrimaryFailureCode,
    string SecondGroupId,
    string SecondDisciplineId,
    string Status,
    string? IdempotencyKey,
    string? RequestPayloadHash,
    Guid? AssignedEnrollmentId,
    string? AssignedByOwner,
    long? AssignedGeneration,
    string? RejectionReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
)
{
    public SecondChoiceIntentResponseDto ToDto(string instanceId) => new(
        Id.ToString("D"),
        RequestId.ToString("D"),
        StudentId,
        PrimaryGroupId,
        PrimaryDisciplineId,
        PrimaryEnrollmentId?.ToString("D"),
        PrimaryFailureCode,
        SecondGroupId,
        SecondDisciplineId,
        Status,
        AssignedEnrollmentId?.ToString("D"),
        AssignedByOwner,
        AssignedGeneration,
        RejectionReason,
        CreatedAt,
        UpdatedAt,
        instanceId);
}

public sealed class SecondChoiceRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public SecondChoiceRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<SecondChoiceIntentRecord?> GetByIdempotencyKeyAsync(
        string studentId,
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                   primary_enrollment_id, primary_failure_code, second_group_id, second_discipline_id,
                   status, idempotency_key, request_payload_hash, assigned_enrollment_id,
                   assigned_by_owner, assigned_generation, rejection_reason, created_at, updated_at
            FROM second_choice_intents
            WHERE student_id = @studentId
              AND idempotency_key = @key
            LIMIT 1;", conn, tx);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task<SecondChoiceIntentRecord?> GetByIdForStudentAsync(
        Guid intentId,
        string studentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                   primary_enrollment_id, primary_failure_code, second_group_id, second_discipline_id,
                   status, idempotency_key, request_payload_hash, assigned_enrollment_id,
                   assigned_by_owner, assigned_generation, rejection_reason, created_at, updated_at
            FROM second_choice_intents
            WHERE id = @id AND student_id = @studentId
            LIMIT 1;", conn);
        cmd.Parameters.AddWithValue("id", intentId);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task<IReadOnlyList<SecondChoiceIntentRecord>> ListForStudentAsync(
        string studentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                   primary_enrollment_id, primary_failure_code, second_group_id, second_discipline_id,
                   status, idempotency_key, request_payload_hash, assigned_enrollment_id,
                   assigned_by_owner, assigned_generation, rejection_reason, created_at, updated_at
            FROM second_choice_intents
            WHERE student_id = @studentId
              AND is_isolated_unsafe_test = FALSE
            ORDER BY created_at DESC, id DESC
            LIMIT 50;", conn);
        cmd.Parameters.AddWithValue("studentId", studentId);

        var items = new List<SecondChoiceIntentRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapRecord(reader));
        }
        return items;
    }

    public async Task InsertIntentAsync(
        Guid id,
        Guid requestId,
        string userId,
        string studentId,
        string primaryGroupId,
        string primaryDisciplineId,
        Guid? primaryEnrollmentId,
        string? primaryFailureCode,
        string secondGroupId,
        string secondDisciplineId,
        string status,
        string? idempotencyKey,
        string? requestPayloadHash,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO second_choice_intents (
                id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                primary_enrollment_id, primary_failure_code, second_group_id, second_discipline_id,
                status, idempotency_key, request_payload_hash, created_at, updated_at
            ) VALUES (
                @id, @requestId, @userId, @studentId, @primaryGroupId, @primaryDisciplineId,
                @primaryEnrollmentId, @primaryFailureCode, @secondGroupId, @secondDisciplineId,
                @status, @idempotencyKey, @requestPayloadHash, @nowUtc, @nowUtc
            );", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("requestId", requestId);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("primaryGroupId", primaryGroupId);
        cmd.Parameters.AddWithValue("primaryDisciplineId", primaryDisciplineId);
        cmd.Parameters.Add(new NpgsqlParameter("primaryEnrollmentId", NpgsqlDbType.Uuid) { Value = (object?)primaryEnrollmentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("primaryFailureCode", NpgsqlDbType.Text) { Value = (object?)primaryFailureCode ?? DBNull.Value });
        cmd.Parameters.AddWithValue("secondGroupId", secondGroupId);
        cmd.Parameters.AddWithValue("secondDisciplineId", secondDisciplineId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlDbType.Text) { Value = (object?)idempotencyKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("requestPayloadHash", NpgsqlDbType.Text) { Value = (object?)requestPayloadHash ?? DBNull.Value });
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SecondChoiceIntentRecord?> CancelIntentAsync(
        Guid intentId,
        string studentId,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                   primary_enrollment_id, primary_failure_code, second_group_id, second_discipline_id,
                   status, idempotency_key, request_payload_hash, assigned_enrollment_id,
                   assigned_by_owner, assigned_generation, rejection_reason, created_at, updated_at
            FROM second_choice_intents
            WHERE id = @id AND student_id = @studentId
            FOR UPDATE;", conn, tx);
        cmd.Parameters.AddWithValue("id", intentId);
        cmd.Parameters.AddWithValue("studentId", studentId);

        SecondChoiceIntentRecord? existing = null;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = MapRecord(reader);
            }
        }

        if (existing == null || existing.Status is "assigned" or "skipped_primary_obtained")
        {
            return existing;
        }

        if (existing.Status == "cancelled")
        {
            return existing;
        }

        await using var updCmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = 'cancelled',
                updated_at = @nowUtc
            WHERE id = @id;", conn, tx);
        updCmd.Parameters.AddWithValue("id", intentId);
        updCmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await updCmd.ExecuteNonQueryAsync(cancellationToken);

        return existing with { Status = "cancelled", UpdatedAt = nowUtc };
    }

    public async Task MarkLinkedIntentSkippedIfPrimaryObtainedAsync(
        Guid primaryEnrollmentId,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = 'skipped_primary_obtained',
                updated_at = @nowUtc
            WHERE primary_enrollment_id = @eid
              AND status = 'standby_primary_held';", conn, tx);
        cmd.Parameters.AddWithValue("eid", primaryEnrollmentId);
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SecondChoiceIntentRecord MapRecord(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetGuid(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetString(8),
        reader.GetString(9),
        reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetGuid(13),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetInt64(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.GetFieldValue<DateTimeOffset>(17),
        reader.GetFieldValue<DateTimeOffset>(18));
}
