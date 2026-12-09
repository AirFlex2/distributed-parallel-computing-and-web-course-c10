using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed record CoordinatorStateRecord(
    string Role,
    string Owner,
    long Generation,
    DateTimeOffset RegisteredAt
);

public sealed record CoordinatorHistoryRecord(
    long Seq,
    string EventKind,
    string Role,
    string Owner,
    long Generation,
    long? CurrentRegisteredGeneration,
    bool FencingEnabled,
    Guid? IntentId,
    Guid? RequestId,
    string? StudentId,
    string? TargetGroupId,
    Guid? AssignedEnrollmentId,
    bool Accepted,
    string? Reason,
    bool IsIsolatedTest,
    DateTimeOffset CreatedAt
);

public sealed record PendingSecondChoiceWorkItem(
    Guid IntentId,
    Guid RequestId,
    string UserId,
    string StudentId,
    string PrimaryGroupId,
    string PrimaryDisciplineId,
    Guid? PrimaryEnrollmentId,
    string SecondGroupId,
    string SecondDisciplineId,
    decimal SecondDisciplineEcts
);

public sealed class CoordinatorRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public CoordinatorRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<CoordinatorStateRecord?> GetStateForUpdateAsync(
        string role,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT role, owner, generation, registered_at
            FROM coordinator_state
            WHERE role = @role
            FOR UPDATE;", conn, tx);
        cmd.Parameters.AddWithValue("role", role);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CoordinatorStateRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetFieldValue<DateTimeOffset>(3));
    }

    public async Task UpsertStateAsync(
        string role,
        string owner,
        long generation,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO coordinator_state (role, owner, generation, registered_at)
            VALUES (@role, @owner, @generation, @nowUtc)
            ON CONFLICT (role) DO UPDATE SET
                owner = EXCLUDED.owner,
                generation = EXCLUDED.generation,
                registered_at = EXCLUDED.registered_at;", conn, tx);
        cmd.Parameters.AddWithValue("role", role);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("generation", generation);
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task InsertHistoryAsync(
        string eventKind,
        string role,
        string owner,
        long generation,
        long? currentRegisteredGeneration,
        bool fencingEnabled,
        Guid? intentId,
        Guid? requestId,
        string? studentId,
        string? targetGroupId,
        Guid? assignedEnrollmentId,
        bool accepted,
        string? reason,
        bool isIsolatedTest,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO coordinator_history (
                event_kind, role, owner, generation, current_registered_generation,
                fencing_enabled, intent_id, request_id, student_id, target_group_id,
                assigned_enrollment_id, accepted, reason, is_isolated_test, created_at
            ) VALUES (
                @eventKind, @role, @owner, @generation, @currentGen,
                @fencingEnabled, @intentId, @requestId, @studentId, @targetGroupId,
                @assignedEnrollmentId, @accepted, @reason, @isIsolatedTest, @nowUtc
            );", conn, tx);
        cmd.Parameters.AddWithValue("eventKind", eventKind);
        cmd.Parameters.AddWithValue("role", role);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("generation", generation);
        cmd.Parameters.Add(new NpgsqlParameter("currentGen", NpgsqlDbType.Bigint) { Value = (object?)currentRegisteredGeneration ?? DBNull.Value });
        cmd.Parameters.AddWithValue("fencingEnabled", fencingEnabled);
        cmd.Parameters.Add(new NpgsqlParameter("intentId", NpgsqlDbType.Uuid) { Value = (object?)intentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("requestId", NpgsqlDbType.Uuid) { Value = (object?)requestId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("studentId", NpgsqlDbType.Text) { Value = (object?)studentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("targetGroupId", NpgsqlDbType.Text) { Value = (object?)targetGroupId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("assignedEnrollmentId", NpgsqlDbType.Uuid) { Value = (object?)assignedEnrollmentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("accepted", accepted);
        cmd.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
        cmd.Parameters.AddWithValue("isIsolatedTest", isIsolatedTest);
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordHistoryStandaloneAsync(
        string eventKind,
        string role,
        string owner,
        long generation,
        long? currentRegisteredGeneration,
        bool fencingEnabled,
        Guid? intentId,
        Guid? requestId,
        string? studentId,
        string? targetGroupId,
        Guid? assignedEnrollmentId,
        bool accepted,
        string? reason,
        bool isIsolatedTest,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await InsertHistoryAsync(
            eventKind, role, owner, generation, currentRegisteredGeneration,
            fencingEnabled, intentId, requestId, studentId, targetGroupId,
            assignedEnrollmentId, accepted, reason, isIsolatedTest,
            DateTimeOffset.UtcNow, conn, tx, cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingSecondChoiceWorkItem>> GetEligiblePendingSecondChoicesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT sci.id, sci.request_id, sci.user_id, sci.student_id,
                   sci.primary_group_id, sci.primary_discipline_id, sci.primary_enrollment_id,
                   sci.second_group_id, sci.second_discipline_id, d.ects
            FROM second_choice_intents sci
            JOIN discipline_group pg ON pg.id = sci.primary_group_id
            JOIN discipline d ON d.id = sci.second_discipline_id
            WHERE sci.status = 'pending'
              AND sci.is_isolated_unsafe_test = FALSE
              AND (pg.closed = TRUE OR pg.closes_at <= NOW())
            ORDER BY sci.created_at ASC, sci.id ASC
            LIMIT 50;", conn);

        var items = new List<PendingSecondChoiceWorkItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new PendingSecondChoiceWorkItem(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetDecimal(9)));
        }
        return items;
    }

    public async Task<IReadOnlyList<CoordinatorHistoryRecord>> GetHistoryAsync(
        bool includeIsolatedTest,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT seq, event_kind, role, owner, generation, current_registered_generation,
                   fencing_enabled, intent_id, request_id, student_id, target_group_id,
                   assigned_enrollment_id, accepted, reason, is_isolated_test, created_at
            FROM coordinator_history
            WHERE (@includeTest OR is_isolated_test = FALSE)
            ORDER BY seq ASC
            LIMIT @limit;", conn);
        cmd.Parameters.AddWithValue("includeTest", includeIsolatedTest);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 500));

        var items = new List<CoordinatorHistoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new CoordinatorHistoryRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5),
                reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetGuid(11),
                reader.GetBoolean(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.GetBoolean(14),
                reader.GetFieldValue<DateTimeOffset>(15)));
        }
        return items;
    }
}
