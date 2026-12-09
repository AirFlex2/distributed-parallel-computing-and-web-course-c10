using Npgsql;

namespace EnrollmentService.Repositories;

public sealed record ExistingRequestRecord(
    Guid Id,
    string StudentId,
    string GroupId,
    string Status,
    DateTimeOffset CreatedAt,
    string? RequestPayloadHash,
    string? IdempotencyKey,
    Guid? EnrollmentId = null,
    Guid? RequestedEnrollmentId = null
);

public sealed record AppliedEffectDecision(
    string Status,
    string? RejectionReason,
    string? AssignedGroupId,
    bool RosterRecorded
);

public sealed class EnrollmentRequestRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public EnrollmentRequestRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<EnrollmentAcceptedResponseDto?> GetAcceptedByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, student_id, group_id, status, created_at FROM enrollment_requests WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new EnrollmentAcceptedResponseDto(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4));
    }

    public async Task<ExistingRequestRecord?> GetRecordByIdAsync(
        Guid id,
        NpgsqlConnection conn,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, student_id, group_id, status, created_at, request_payload_hash, idempotency_key, enrollment_id, requested_enrollment_id
            FROM enrollment_requests
            WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ExistingRequestRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.IsDBNull(8) ? null : reader.GetGuid(8));
    }

    public async Task<ExistingRequestRecord?> GetByIdempotencyKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, student_id, group_id, status, created_at, request_payload_hash, idempotency_key, enrollment_id, requested_enrollment_id
            FROM enrollment_requests
            WHERE idempotency_key = @idempotencyKey;", conn);
        cmd.Parameters.AddWithValue("idempotencyKey", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ExistingRequestRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.IsDBNull(8) ? null : reader.GetGuid(8));
    }

    public async Task<EnrollmentStatusResponseDto?> MarkFirstReadAndGetStatusAsync(
        Guid id,
        DateTimeOffset now,
        CancellationToken cancellationToken = default,
        string? requiredStudentId = null)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment_requests
            SET first_read_at = CASE
                WHEN status IN ('done', 'rejected', 'failed') AND first_read_at IS NULL THEN @now
                ELSE first_read_at
            END
            WHERE id = @id
              AND (@requiredStudentId IS NULL OR student_id = @requiredStudentId)
            RETURNING id, student_id, group_id, status, rejection_reason,
                      created_at, started_at, finished_at, first_read_at,
                      assigned_group_id,
                      EXISTS(SELECT 1 FROM decanate_roster dr WHERE dr.request_id = enrollment_requests.id);", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.Add(new NpgsqlParameter("requiredStudentId", NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(requiredStudentId) ? DBNull.Value : requiredStudentId
        });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var createdAt = reader.GetFieldValue<DateTimeOffset>(5);
        var startedAt = reader.IsDBNull(6) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(6);
        var finishedAt = reader.IsDBNull(7) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(7);
        var firstReadAt = reader.IsDBNull(8) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(8);
        string? assignedGroup = reader.IsDBNull(9) ? null : reader.GetString(9);
        bool recordedInRoster = reader.GetBoolean(10);

        return new EnrollmentStatusResponseDto(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            createdAt,
            startedAt,
            finishedAt,
            firstReadAt,
            null,
            null,
            null,
            assignedGroup,
            recordedInRoster);
    }

    public async Task<EnrollmentStatusResponseDto?> GetStatusByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var selectCmd = new NpgsqlCommand(@"
            SELECT id, student_id, group_id, status, rejection_reason,
                   created_at, started_at, finished_at, first_read_at,
                   assigned_group_id,
                   EXISTS(SELECT 1 FROM decanate_roster dr WHERE dr.request_id = enrollment_requests.id)
            FROM enrollment_requests
            WHERE id = @id;", conn);
        selectCmd.Parameters.AddWithValue("id", id);

        await using var selectReader = await selectCmd.ExecuteReaderAsync(cancellationToken);
        if (!await selectReader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var actCreatedAt = selectReader.GetFieldValue<DateTimeOffset>(5);
        var actStartedAt = selectReader.IsDBNull(6) ? (DateTimeOffset?)null : selectReader.GetFieldValue<DateTimeOffset>(6);
        var actFinishedAt = selectReader.IsDBNull(7) ? (DateTimeOffset?)null : selectReader.GetFieldValue<DateTimeOffset>(7);
        var actFirstReadAt = selectReader.IsDBNull(8) ? (DateTimeOffset?)null : selectReader.GetFieldValue<DateTimeOffset>(8);
        string? actAssignedGroup = selectReader.IsDBNull(9) ? null : selectReader.GetString(9);
        bool actRecordedInRoster = selectReader.GetBoolean(10);

        return new EnrollmentStatusResponseDto(
            selectReader.GetGuid(0),
            selectReader.GetString(1),
            selectReader.GetString(2),
            selectReader.GetString(3),
            selectReader.IsDBNull(4) ? null : selectReader.GetString(4),
            actCreatedAt,
            actStartedAt,
            actFinishedAt,
            actFirstReadAt,
            null,
            null,
            null,
            actAssignedGroup,
            actRecordedInRoster);
    }

    public async Task<bool> HasActiveDpcQueueRequestForEnrollmentAsync(
        Guid enrollmentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT EXISTS(
                SELECT 1
                FROM enrollment_requests
                WHERE (enrollment_id = @eid OR requested_enrollment_id = @eid)
                  AND execution_channel = 'dpc_queue'
                  AND status IN ('queued', 'processing')
            );", conn, tx);
        cmd.Parameters.AddWithValue("eid", enrollmentId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    public async Task<bool> TryInsertQueuedRequestAsync(
        QueuedRequestItem item,
        NpgsqlConnection conn,
        CancellationToken cancellationToken = default) =>
        await TryInsertQueuedRequestAsync(item, conn, null, cancellationToken);

    public async Task<bool> TryInsertQueuedRequestAsync(
        QueuedRequestItem item,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken = default)
    {
        Guid? effectiveRequestedEnrollmentId = item.RequestedEnrollmentId ?? item.EnrollmentId;
        const string SavepointName = "sp_try_insert_req";

        if (tx != null)
        {
            await tx.SaveAsync(SavepointName, cancellationToken);
        }

        try
        {
            await using var insertCmd = new NpgsqlCommand(@"
                INSERT INTO enrollment_requests (
                    id, student_id, group_id, status, created_at, idempotency_key, request_payload_hash, enrollment_id, requested_enrollment_id
                ) VALUES (
                    @id, @studentId, @groupId, 'queued', @createdAt, @idempotencyKey, @payloadHash, @enrollmentId, @requestedEnrollmentId
                )
                ON CONFLICT (id) DO NOTHING
                RETURNING id;", conn, tx);
            insertCmd.Parameters.AddWithValue("id", item.Id);
            insertCmd.Parameters.AddWithValue("studentId", item.StudentId);
            insertCmd.Parameters.AddWithValue("groupId", item.GroupId);
            insertCmd.Parameters.AddWithValue("createdAt", item.CreatedAtUtc);
            insertCmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = (object?)item.IdempotencyKey ?? DBNull.Value
            });
            insertCmd.Parameters.Add(new NpgsqlParameter("payloadHash", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = (object?)item.RequestPayloadHash ?? DBNull.Value
            });
            insertCmd.Parameters.Add(new NpgsqlParameter("enrollmentId", NpgsqlTypes.NpgsqlDbType.Uuid)
            {
                Value = (object?)item.EnrollmentId ?? DBNull.Value
            });
            insertCmd.Parameters.Add(new NpgsqlParameter("requestedEnrollmentId", NpgsqlTypes.NpgsqlDbType.Uuid)
            {
                Value = (object?)effectiveRequestedEnrollmentId ?? DBNull.Value
            });

            var result = await insertCmd.ExecuteScalarAsync(cancellationToken);
            if (tx != null)
            {
                await tx.ReleaseAsync(SavepointName, cancellationToken);
            }
            return result != null;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation &&
                                           string.Equals(ex.ConstraintName, "enrollment_requests_enrollment_id_fkey", StringComparison.OrdinalIgnoreCase))
        {
            if (tx != null)
            {
                await tx.RollbackAsync(SavepointName, cancellationToken);
            }

            // Якщо тільки enrollment_id не існує в enrollment (FK порушено), зберігаємо запис із enrollment_id = NULL,
            // але ОБОВ'ЯЗКОВО зберігаємо requested_enrollment_id, щоб воркер у транзакції надійно виявив невалідний зв'язок
            try
            {
                await using var fallbackCmd = new NpgsqlCommand(@"
                    INSERT INTO enrollment_requests (
                        id, student_id, group_id, status, created_at, idempotency_key, request_payload_hash, enrollment_id, requested_enrollment_id
                    ) VALUES (
                        @id, @studentId, @groupId, 'queued', @createdAt, @idempotencyKey, @payloadHash, NULL, @requestedEnrollmentId
                    )
                    ON CONFLICT (id) DO NOTHING
                    RETURNING id;", conn, tx);
                fallbackCmd.Parameters.AddWithValue("id", item.Id);
                fallbackCmd.Parameters.AddWithValue("studentId", item.StudentId);
                fallbackCmd.Parameters.AddWithValue("groupId", item.GroupId);
                fallbackCmd.Parameters.AddWithValue("createdAt", item.CreatedAtUtc);
                fallbackCmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlTypes.NpgsqlDbType.Text)
                {
                    Value = (object?)item.IdempotencyKey ?? DBNull.Value
                });
                fallbackCmd.Parameters.Add(new NpgsqlParameter("payloadHash", NpgsqlTypes.NpgsqlDbType.Text)
                {
                    Value = (object?)item.RequestPayloadHash ?? DBNull.Value
                });
                fallbackCmd.Parameters.Add(new NpgsqlParameter("requestedEnrollmentId", NpgsqlTypes.NpgsqlDbType.Uuid)
                {
                    Value = (object?)effectiveRequestedEnrollmentId ?? DBNull.Value
                });

                var res = await fallbackCmd.ExecuteScalarAsync(cancellationToken);
                if (tx != null)
                {
                    await tx.ReleaseAsync(SavepointName, cancellationToken);
                }
                return res != null;
            }
            catch (PostgresException fallbackEx) when (fallbackEx.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                if (tx != null)
                {
                    await tx.RollbackAsync(SavepointName, cancellationToken);
                    await tx.ReleaseAsync(SavepointName, cancellationToken);
                }
                return false;
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            if (tx != null)
            {
                await tx.RollbackAsync(SavepointName, cancellationToken);
                await tx.ReleaseAsync(SavepointName, cancellationToken);
            }

            // Глобальний унікальний конфлікт по idempotency_key (idx_enrollment_requests_idempotency_global)
            return false;
        }
    }

    public async Task DeleteRequestAsync(
        Guid id,
        NpgsqlConnection conn,
        CancellationToken cancellationToken = default)
    {
        await using var deleteCmd = new NpgsqlCommand(
            "DELETE FROM enrollment_requests WHERE id = @id;", conn);
        deleteCmd.Parameters.AddWithValue("id", id);
        await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task InsertLinkedOutboxRequestAsync(
        Guid requestId,
        string studentId,
        string groupId,
        Guid enrollmentId,
        DateTimeOffset createdAt,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO enrollment_requests (
                id, student_id, group_id, status, created_at, enrollment_id, requested_enrollment_id, execution_channel
            ) VALUES (
                @id, @studentId, @groupId, 'queued', @createdAt, @enrollmentId, @requestedEnrollmentId, 'kafka_outbox'
            );", conn, tx);
        cmd.Parameters.AddWithValue("id", requestId);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("groupId", groupId);
        cmd.Parameters.AddWithValue("createdAt", createdAt);
        cmd.Parameters.AddWithValue("enrollmentId", enrollmentId);
        cmd.Parameters.AddWithValue("requestedEnrollmentId", enrollmentId);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<List<QueuedRequestItem>> GetQueuedRequestsAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, student_id, group_id, created_at, idempotency_key, request_payload_hash, enrollment_id, requested_enrollment_id
            FROM enrollment_requests
            WHERE status = 'queued'
              AND execution_channel = 'dpc_queue'
            ORDER BY created_at ASC, id ASC
            LIMIT @limit;", conn);
        cmd.Parameters.AddWithValue("limit", limit);

        var list = new List<QueuedRequestItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var createdAt = reader.GetFieldValue<DateTimeOffset>(3);

            list.Add(new QueuedRequestItem
            {
                Id = reader.GetGuid(0),
                StudentId = reader.GetString(1),
                GroupId = reader.GetString(2),
                CreatedAtUtc = createdAt,
                IdempotencyKey = reader.IsDBNull(4) ? null : reader.GetString(4),
                RequestPayloadHash = reader.IsDBNull(5) ? null : reader.GetString(5),
                EnrollmentId = reader.IsDBNull(6) ? null : reader.GetGuid(6),
                RequestedEnrollmentId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
                EnqueueTimestamp = 0,
                IsRecoveredFromDb = true
            });
        }
        return list;
    }

    public async Task<bool> TryMarkStartedAsync(
        Guid id,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment_requests
            SET status = 'processing', started_at = @startedAt
            WHERE id = @id AND status = 'queued';", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("startedAt", startedAt);
        int rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return rows > 0;
    }

    public async Task MarkStartedAsync(
        Guid id,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default)
    {
        await TryMarkStartedAsync(id, startedAt, cancellationToken);
    }

    public async Task<AppliedEffectDecision?> GetAppliedEffectDecisionAsync(
        Guid requestId,
        NpgsqlConnection conn,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT status, rejection_reason, assigned_group_id, roster_recorded
            FROM dpc_applied_effects
            WHERE request_id = @id;", conn);
        cmd.Parameters.AddWithValue("id", requestId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AppliedEffectDecision(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetBoolean(3));
    }

    public async Task UpdateStatusAsync(
        Guid id,
        string status,
        string? rejectionReason,
        string? assignedGroupId,
        DateTimeOffset finishedAt,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        // РПО О1.4 / О3.3: Захищаємо вже зафіксовані термінальні рішення ('done', 'rejected')
        // і журнал dpc_applied_effects від перезапису статусом 'failed' при втраті відповіді Ray.
        string sql = status switch
        {
            "done" => @"UPDATE enrollment_requests
                SET status = @status,
                    rejection_reason = @rejectionReason,
                    assigned_group_id = @assignedGroupId,
                    finished_at = @finishedAt
                WHERE id = @id;",
            "rejected" => @"UPDATE enrollment_requests
                SET status = @status,
                    rejection_reason = @rejectionReason,
                    assigned_group_id = @assignedGroupId,
                    finished_at = @finishedAt
                WHERE id = @id
                  AND status != 'done';",
            _ => @"UPDATE enrollment_requests
                SET status = @status,
                    rejection_reason = @rejectionReason,
                    assigned_group_id = @assignedGroupId,
                    finished_at = @finishedAt
                WHERE id = @id
                  AND status NOT IN ('done', 'rejected')
                  AND NOT EXISTS (
                      SELECT 1 FROM dpc_applied_effects e
                      WHERE e.request_id = @id AND e.status IN ('done', 'rejected')
                  );"
        };

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.Add(new NpgsqlParameter("rejectionReason", NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = (object?)rejectionReason ?? DBNull.Value
        });
        cmd.Parameters.Add(new NpgsqlParameter("assignedGroupId", NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = (object?)assignedGroupId ?? DBNull.Value
        });
        cmd.Parameters.AddWithValue("finishedAt", finishedAt);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> RecoverStuckProcessingRequestsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment_requests r
            SET status = COALESCE(
                    (SELECT e.status FROM dpc_applied_effects e WHERE e.request_id = r.id AND e.status IN ('done', 'rejected')),
                    CASE WHEN EXISTS (SELECT 1 FROM decanate_roster d WHERE d.request_id = r.id) THEN 'done' ELSE 'failed' END
                ),
                rejection_reason = CASE
                    WHEN EXISTS (SELECT 1 FROM dpc_applied_effects e WHERE e.request_id = r.id AND e.status = 'done')
                      OR EXISTS (SELECT 1 FROM decanate_roster d WHERE d.request_id = r.id) THEN NULL
                    WHEN EXISTS (SELECT 1 FROM dpc_applied_effects e WHERE e.request_id = r.id AND e.status = 'rejected')
                      THEN (SELECT e.rejection_reason FROM dpc_applied_effects e WHERE e.request_id = r.id)
                    ELSE 'Обробку перервано аварійним перезапуском сервісу до завершення.'
                END,
                assigned_group_id = COALESCE(
                    r.assigned_group_id,
                    (SELECT e.assigned_group_id FROM dpc_applied_effects e WHERE e.request_id = r.id),
                    (SELECT d.group_id FROM decanate_roster d WHERE d.request_id = r.id LIMIT 1)
                ),
                finished_at = COALESCE(finished_at, NOW())
            WHERE status = 'processing'
              AND execution_channel = 'dpc_queue';", conn);
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ResetRequestsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand("DELETE FROM enrollment_requests;", conn, tx);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
