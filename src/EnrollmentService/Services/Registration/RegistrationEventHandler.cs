using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Предметний обробник подій registration.requested (також сумісний зі схемою v1):
/// перевірка дедуплікації -> виклик external-sim поза TX -> фіксація результату в єдиній TX -> дозвіл на commit Kafka offset.
/// </summary>
public sealed class RegistrationEventHandler
{
    public const string HandlerId = KafkaRegistrationWorkerService.HandlerId;

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ExternalDecanateClient _externalClient;
    private readonly OperationRepository _operationRepo;
    private readonly OutboxRepository _outboxRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly EnrollmentRequestRepository _requestRepo;
    private readonly GroupRepository _groupRepo;
    private readonly DecanateRepository _decanateRepo;
    private readonly ServiceOptions _options;

    public RegistrationEventHandler(
        IDbConnectionFactory connectionFactory,
        ExternalDecanateClient externalClient,
        OperationRepository operationRepo,
        OutboxRepository outboxRepo,
        EnrollmentRepository enrollmentRepo,
        EnrollmentRequestRepository requestRepo,
        GroupRepository groupRepo,
        DecanateRepository decanateRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _externalClient = externalClient;
        _operationRepo = operationRepo;
        _outboxRepo = outboxRepo;
        _enrollmentRepo = enrollmentRepo;
        _requestRepo = requestRepo;
        _groupRepo = groupRepo;
        _decanateRepo = decanateRepo;
        _options = options;
    }

    public async Task<bool> ProcessMessageAsync(string messageJson, CancellationToken cancellationToken = default)
    {
        using var doc = JsonDocument.Parse(messageJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("event_id", out var evtIdEl) || !Guid.TryParse(evtIdEl.GetString(), out Guid eventId))
        {
            StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_message_invalid_event_id", new Dictionary<string, object?>());
            return true;
        }

        string eventType = root.TryGetProperty("event_type", out var evtTypeEl)
            ? (evtTypeEl.GetString() ?? string.Empty)
            : string.Empty;

        if (!string.Equals(eventType, "registration.requested", StringComparison.Ordinal))
        {
            await RecordSkippedEventAsync(eventId, cancellationToken);
            return true;
        }

        var data = root.GetProperty("data");
        Guid operationId = Guid.Parse(data.GetProperty("operation_id").GetString()!);
        Guid requestId = Guid.Parse(data.GetProperty("request_id").GetString()!);
        Guid enrollmentId = Guid.Parse(data.GetProperty("enrollment_id").GetString()!);
        string userId = data.GetProperty("user_id").GetString()!;
        string studentId = data.GetProperty("student_id").GetString()!;
        string groupId = data.GetProperty("group_id").GetString()!;
        string disciplineId = data.GetProperty("discipline_id").GetString()!;
        decimal ects = data.GetProperty("ects").GetDecimal();

        // Крок 2–3: Дедуплікація та переведення операції у 'running' (коротка окрема TX)
        bool shouldContinue = await TryPrepareAndMarkRunningAsync(eventId, operationId, requestId, cancellationToken);
        if (!shouldContinue)
        {
            return true;
        }

        // Крок 4: Виклик зовнішнього симулятора ПОЗА транзакцією PostgreSQL із Idempotency-Key = operation_id
        var externalDecision = await _externalClient.CallWithRetryAsync(
            operationId, enrollmentId, studentId, groupId, disciplineId, cancellationToken);

        // Крок 5 (О4.4 Web): Керована відмова після зовнішнього ефекту, ДО фіксації локальної транзакції
        FaultInjector.MaybeTriggerAfterExternalBeforeCommit(
            _options, operationId, eventId, externalDecision.Status);

        // Крок 6–8: Локальна транзакція фіксації результату, відомості, операції, outbox, processed_messages, notifications
        await using var connFinal = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var txFinal = await connFinal.BeginTransactionAsync(cancellationToken);

        try
        {
            if (await _operationRepo.IsMessageProcessedAsync(HandlerId, eventId, connFinal, txFinal, cancellationToken))
            {
                await txFinal.CommitAsync(cancellationToken);
                return true;
            }

            // Канонічний порядок блокувань: student -> discipline_group -> enrollment -> operations
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, connFinal, txFinal, cancellationToken);
            var groupWithDisc = await _groupRepo.GetGroupWithDisciplineForUpdateAsync(groupId, connFinal, txFinal, cancellationToken);
            var enrollment = await _enrollmentRepo.GetEnrollmentForUpdateAsync(enrollmentId, studentId, connFinal, txFinal, cancellationToken);
            var op = await _operationRepo.GetForUpdateAsync(operationId, connFinal, txFinal, cancellationToken);

            if (op == null || op.Status is "succeeded" or "failed")
            {
                await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, DateTimeOffset.UtcNow, connFinal, txFinal, cancellationToken);
                await txFinal.CommitAsync(cancellationToken);
                return true;
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

            if (string.Equals(externalDecision.Status, "accepted", StringComparison.OrdinalIgnoreCase))
            {
                if (student == null || !groupWithDisc.HasValue || enrollment == null)
                {
                    await MarkOperationFailedInTxAsync(
                        op, requestId, enrollmentId, userId, studentId, groupId, disciplineId,
                        enrollment?.Status ?? "unknown", "entity_missing", "Не знайдено студента, групу або резервування при фіксації результату.",
                        eventId, nowUtc, connFinal, txFinal, cancellationToken, externalDecision.EffectId);
                    await txFinal.CommitAsync(cancellationToken);
                    return true;
                }

                await CompleteAcceptedRegistrationInTxAsync(
                    op, eventId, requestId, enrollmentId, userId, studentId,
                    enrollment, ects, externalDecision, nowUtc, connFinal, txFinal, cancellationToken);
            }
            else
            {
                await CompleteRejectedRegistrationInTxAsync(
                    op, eventId, requestId, enrollmentId, userId, studentId, groupId, disciplineId,
                    enrollment, externalDecision, nowUtc, connFinal, txFinal, cancellationToken);
            }

            await txFinal.CommitAsync(cancellationToken);

            StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_operation_committed", new Dictionary<string, object?>
            {
                ["operation_id"] = operationId.ToString("D"),
                ["event_id"] = eventId.ToString("D"),
                ["external_status"] = externalDecision.Status,
                ["effect_id"] = externalDecision.EffectId
            });

            return true;
        }
        catch
        {
            await txFinal.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task RecordSkippedEventAsync(Guid eventId, CancellationToken cancellationToken)
    {
        await using var connSkip = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var txSkip = await connSkip.BeginTransactionAsync(cancellationToken);
        await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, DateTimeOffset.UtcNow, connSkip, txSkip, cancellationToken);
        await txSkip.CommitAsync(cancellationToken);
    }

    private async Task<bool> TryPrepareAndMarkRunningAsync(
        Guid eventId,
        Guid operationId,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        await using var connPre = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var txPre = await connPre.BeginTransactionAsync(cancellationToken);

        if (await _operationRepo.IsMessageProcessedAsync(HandlerId, eventId, connPre, txPre, cancellationToken))
        {
            await txPre.CommitAsync(cancellationToken);
            StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_duplicate_message_ignored", new Dictionary<string, object?>
            {
                ["event_id"] = eventId.ToString("D"),
                ["operation_id"] = operationId.ToString("D")
            });
            return false;
        }

        var op = await _operationRepo.GetForUpdateAsync(operationId, connPre, txPre, cancellationToken);
        if (op == null || op.Status is "succeeded" or "failed")
        {
            await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, DateTimeOffset.UtcNow, connPre, txPre, cancellationToken);
            await txPre.CommitAsync(cancellationToken);
            return false;
        }

        DateTimeOffset nowPre = DateTimeOffset.UtcNow;
        await _operationRepo.MarkRunningAsync(operationId, nowPre, connPre, txPre, cancellationToken);
        await _requestRepo.TryMarkStartedAsync(requestId, nowPre, cancellationToken);
        await txPre.CommitAsync(cancellationToken);
        return true;
    }

    private async Task CompleteAcceptedRegistrationInTxAsync(
        OperationRecord op,
        Guid eventId,
        Guid requestId,
        Guid enrollmentId,
        string userId,
        string studentId,
        WebEnrollmentResponseDto enrollment,
        decimal ects,
        ExternalSimulatorResult externalDecision,
        DateTimeOffset nowUtc,
        NpgsqlConnection connFinal,
        NpgsqlTransaction txFinal,
        CancellationToken cancellationToken)
    {
        string finalEnrollmentStatus = enrollment.Status;
        bool shouldCompleteSuccess = true;
        const string RosterSavepoint = "sp_roster_insert";
        await txFinal.SaveAsync(RosterSavepoint, cancellationToken);

        try
        {
            await _decanateRepo.InsertRosterEntryAsync(
                requestId,
                studentId,
                enrollment.GroupId,
                enrollment.DisciplineId,
                enrollment.Ects > 0 ? enrollment.Ects : ects,
                enrollmentId,
                "primary_roster",
                nowUtc,
                connFinal,
                txFinal,
                cancellationToken);

            await txFinal.ReleaseAsync(RosterSavepoint, cancellationToken);
        }
        catch (DecanateConflictException dce)
        {
            await txFinal.RollbackAsync(RosterSavepoint, cancellationToken);
            await txFinal.ReleaseAsync(RosterSavepoint, cancellationToken);

            await using var sameEnrCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", connFinal, txFinal);
            sameEnrCmd.Parameters.AddWithValue("eid", enrollmentId);
            long sameEnrCount = (long)(await sameEnrCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);

            if (sameEnrCount > 0 || string.Equals(dce.ConflictType, "duplicate_enrollment", StringComparison.Ordinal))
            {
                StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_roster_already_present_for_enrollment", new Dictionary<string, object?>
                {
                    ["operation_id"] = op.Id.ToString("D"),
                    ["enrollment_id"] = enrollmentId.ToString("D"),
                    ["conflict_type"] = dce.ConflictType,
                    ["effect_id"] = externalDecision.EffectId
                });
            }
            else
            {
                shouldCompleteSuccess = false;
                StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_roster_conflict_after_external_accept", new Dictionary<string, object?>
                {
                    ["operation_id"] = op.Id.ToString("D"),
                    ["enrollment_id"] = enrollmentId.ToString("D"),
                    ["conflict_type"] = dce.ConflictType,
                    ["effect_id"] = externalDecision.EffectId
                });

                await MarkOperationFailedInTxAsync(
                    op, requestId, enrollmentId, userId, studentId, enrollment.GroupId, enrollment.DisciplineId,
                    enrollment.Status, dce.ConflictType, dce.Message,
                    eventId, nowUtc, connFinal, txFinal, cancellationToken, externalDecision.EffectId);
            }
        }

        if (!shouldCompleteSuccess)
        {
            return;
        }

        if (string.Equals(enrollment.Status, "held", StringComparison.Ordinal))
        {
            int nextVersion = enrollment.Version + 1;
            await using var confirmCmd = new NpgsqlCommand(@"
                UPDATE enrollment
                SET status = 'confirmed', version = @version
                WHERE id = @id AND status = 'held';", connFinal, txFinal);
            confirmCmd.Parameters.AddWithValue("id", enrollmentId);
            confirmCmd.Parameters.AddWithValue("version", nextVersion);
            await confirmCmd.ExecuteNonQueryAsync(cancellationToken);
            finalEnrollmentStatus = "confirmed";
        }

        await UpsertAppliedEffectAsync(
            requestId, studentId, enrollment.GroupId, "done", null, enrollment.GroupId, true, connFinal, txFinal, cancellationToken);

        await _requestRepo.UpdateStatusAsync(
            requestId, "done", null, enrollment.GroupId, nowUtc, connFinal, txFinal, cancellationToken);

        var successResult = new OperationResultDto(
            "succeeded",
            enrollmentId.ToString("D"),
            finalEnrollmentStatus,
            enrollment.GroupId,
            enrollment.DisciplineId,
            externalDecision.EffectId,
            null);

        await _operationRepo.MarkCompletedAsync(
            op.Id,
            "succeeded",
            externalDecision.EffectId,
            JsonSerializer.Serialize(successResult),
            null,
            null,
            nowUtc,
            connFinal,
            txFinal,
            cancellationToken);

        await _outboxRepo.InsertEventAsync(
            Guid.NewGuid(),
            "registration.done",
            "enrollment",
            enrollmentId.ToString("D"),
            enrollment.Version + 1,
            nowUtc,
            new
            {
                operation_id = op.Id.ToString("D"),
                request_id = requestId.ToString("D"),
                enrollment_id = enrollmentId.ToString("D"),
                student_id = studentId,
                group_id = enrollment.GroupId,
                discipline_id = enrollment.DisciplineId,
                effect_id = externalDecision.EffectId,
                enrollment_status = finalEnrollmentStatus
            },
            connFinal,
            txFinal,
            cancellationToken);

        await _operationRepo.InsertNotificationIdempotentAsync(
            userId,
            studentId,
            enrollmentId,
            op.Id,
            "registration.succeeded",
            "Зареєстровано у відомості деканату",
            $"Студента {studentId} зареєстровано у відомості групи {enrollment.GroupId} (ефект {externalDecision.EffectId}).",
            new
            {
                operation_id = op.Id.ToString("D"),
                enrollment_id = enrollmentId.ToString("D"),
                group_id = enrollment.GroupId,
                discipline_id = enrollment.DisciplineId,
                effect_id = externalDecision.EffectId
            },
            nowUtc,
            connFinal,
            txFinal,
            cancellationToken);

        Guid streamEventId = Guid.NewGuid();
        string streamEventJson = JsonSerializer.Serialize(new
        {
            event_id = streamEventId.ToString("D"),
            request_id = requestId.ToString("D"),
            student_id = studentId,
            discipline_id = enrollment.DisciplineId,
            group_id = enrollment.GroupId,
            event_time = nowUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        });
        await _outboxRepo.InsertRawEventAsync(
            streamEventId,
            "enrollment.stream_recorded",
            "enrollment",
            enrollmentId.ToString("D"),
            enrollment.Version + 1,
            nowUtc,
            streamEventJson,
            "enrollments",
            enrollment.DisciplineId,
            connFinal,
            txFinal,
            cancellationToken);

        await using (var skipScCmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = 'skipped_primary_obtained',
                updated_at = @nowUtc
            WHERE primary_enrollment_id = @eid
              AND status = 'standby_primary_held';", connFinal, txFinal))
        {
            skipScCmd.Parameters.AddWithValue("eid", enrollmentId);
            skipScCmd.Parameters.AddWithValue("nowUtc", nowUtc);
            await skipScCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, nowUtc, connFinal, txFinal, cancellationToken);
    }

    private async Task CompleteRejectedRegistrationInTxAsync(
        OperationRecord op,
        Guid eventId,
        Guid requestId,
        Guid enrollmentId,
        string userId,
        string studentId,
        string groupId,
        string disciplineId,
        WebEnrollmentResponseDto? enrollment,
        ExternalSimulatorResult externalDecision,
        DateTimeOffset nowUtc,
        NpgsqlConnection connFinal,
        NpgsqlTransaction txFinal,
        CancellationToken cancellationToken)
    {
        string reason = string.IsNullOrWhiteSpace(externalDecision.Reason)
            ? "Академічна заборгованість"
            : externalDecision.Reason!;

        string finalEnrollmentStatus = enrollment?.Status ?? "unknown";

        if (enrollment != null && string.Equals(enrollment.Status, "held", StringComparison.Ordinal) && enrollment.ExpiresAt < nowUtc)
        {
            await using var expCmd = new NpgsqlCommand(@"
                UPDATE enrollment
                SET status = 'expired', version = version + 1
                WHERE id = @id AND status = 'held';", connFinal, txFinal);
            expCmd.Parameters.AddWithValue("id", enrollmentId);
            int expRows = await expCmd.ExecuteNonQueryAsync(cancellationToken);
            if (expRows > 0)
            {
                await _groupRepo.IncrementAvailableAsync(enrollment.GroupId, connFinal, txFinal, cancellationToken);
                await _enrollmentRepo.UpdateStudentStatsAsync(studentId, -1, -enrollment.Ects, connFinal, txFinal, cancellationToken);
                finalEnrollmentStatus = "expired";
            }
        }

        await MarkOperationFailedInTxAsync(
            op, requestId, enrollmentId, userId, studentId, groupId, disciplineId,
            finalEnrollmentStatus, "decanate_rejected", reason,
            eventId, nowUtc, connFinal, txFinal, cancellationToken);
    }

    private async Task MarkOperationFailedInTxAsync(
        OperationRecord op,
        Guid requestId,
        Guid enrollmentId,
        string userId,
        string studentId,
        string groupId,
        string disciplineId,
        string enrollmentStatus,
        string errorCode,
        string reason,
        Guid eventId,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken,
        string? externalEffectId = null)
    {
        await UpsertAppliedEffectAsync(
            requestId, studentId, groupId, "rejected", reason, null, false, conn, tx, cancellationToken);

        await _requestRepo.UpdateStatusAsync(
            requestId, "rejected", reason, null, nowUtc, conn, tx, cancellationToken);

        var failedResult = new OperationResultDto(
            "failed",
            enrollmentId.ToString("D"),
            enrollmentStatus,
            groupId,
            disciplineId,
            externalEffectId,
            reason);

        await _operationRepo.MarkCompletedAsync(
            op.Id,
            "failed",
            externalEffectId,
            JsonSerializer.Serialize(failedResult),
            errorCode,
            reason,
            nowUtc,
            conn,
            tx,
            cancellationToken);

        await _operationRepo.InsertNotificationIdempotentAsync(
            userId,
            studentId,
            enrollmentId,
            op.Id,
            "registration.failed",
            "Відмова реєстрації у відомості деканату",
            reason,
            new
            {
                operation_id = op.Id.ToString("D"),
                enrollment_id = enrollmentId.ToString("D"),
                group_id = groupId,
                error_code = errorCode,
                reason
            },
            nowUtc,
            conn,
            tx,
            cancellationToken);

        await using (var pendingScCmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = 'pending',
                primary_failure_code = @errorCode,
                updated_at = @nowUtc
            WHERE primary_enrollment_id = @eid
              AND status = 'standby_primary_held';", conn, tx))
        {
            pendingScCmd.Parameters.AddWithValue("eid", enrollmentId);
            pendingScCmd.Parameters.AddWithValue("errorCode", errorCode);
            pendingScCmd.Parameters.AddWithValue("nowUtc", nowUtc);
            await pendingScCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, nowUtc, conn, tx, cancellationToken);
    }

    private static async Task UpsertAppliedEffectAsync(
        Guid requestId,
        string studentId,
        string groupId,
        string status,
        string? rejectionReason,
        string? assignedGroupId,
        bool rosterRecorded,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO dpc_applied_effects (
                request_id, student_id, group_id, status, rejection_reason, assigned_group_id, roster_recorded, delivery_count, ray_attempt, worker_id
            ) VALUES (
                @reqId, @studentId, @groupId, @status, @reason, @assignedGroup, @rosterRecorded, 1, 1, 'kafka-worker'
            )
            ON CONFLICT (request_id) DO UPDATE SET
                delivery_count = dpc_applied_effects.delivery_count + 1,
                updated_at = NOW();", conn, tx);
        cmd.Parameters.AddWithValue("reqId", requestId);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("groupId", groupId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.Add(new NpgsqlParameter("reason", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)rejectionReason ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("assignedGroup", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)assignedGroupId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("rosterRecorded", rosterRecorded);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
