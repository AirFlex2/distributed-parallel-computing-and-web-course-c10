using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Захищене поколінням призначення другого вибору координатором РПО (О6.2).
/// Перевірка fencing, інваріантів K/30.0 ECTS/унікальності, резервування місця та запис історії
/// виконуються строго в одній транзакції PostgreSQL.
/// </summary>
public sealed class SecondChoiceAssignmentService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly CoordinatorRepository _coordRepo;
    private readonly GroupRepository _groupRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly DecanateRepository _decanateRepo;
    private readonly NotificationRepository _notificationRepo;
    private readonly OutboxRepository _outboxRepo;
    private readonly ServiceOptions _options;

    public SecondChoiceAssignmentService(
        IDbConnectionFactory connectionFactory,
        CoordinatorRepository coordRepo,
        GroupRepository groupRepo,
        EnrollmentRepository enrollmentRepo,
        DecanateRepository decanateRepo,
        NotificationRepository notificationRepo,
        OutboxRepository outboxRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _coordRepo = coordRepo;
        _groupRepo = groupRepo;
        _enrollmentRepo = enrollmentRepo;
        _decanateRepo = decanateRepo;
        _notificationRepo = notificationRepo;
        _outboxRepo = outboxRepo;
        _options = options;
    }

    public async Task<ServiceResult<object>> AssignSecondChoiceAsync(
        CoordinatorAssignRequestDto req,
        CancellationToken cancellationToken = default)
    {
        if (!_options.SecondChoiceEnabled)
        {
            return ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "second_choice_disabled",
                "Розподіл другого вибору вимкнений прапорцем SECOND_CHOICE_ENABLED",
                "Увімкніть SECOND_CHOICE_ENABLED=true для призначення другого вибору.");
        }

        string role = string.IsNullOrWhiteSpace(req.Role) ? _options.CoordinatorRoleName : req.Role.Trim();
        string owner = req.Owner?.Trim() ?? string.Empty;

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            // 1. Блокуємо coordinator_state та перевіряємо fencing (owner + generation) у ТІЙ САМІЙ транзакції
            var (state, fencingError) = await ValidateGenerationInTxAsync(role, owner, req, conn, tx, cancellationToken);
            if (fencingError != null)
            {
                return fencingError;
            }

            // 2. Читаємо та блокуємо намір другого вибору
            var (intent, intentResult) = await ReadAndValidateIntentForUpdateInTxAsync(
                role, owner, state!, req, conn, tx, cancellationToken);
            if (intentResult != null)
            {
                return intentResult;
            }

            // 3. Канонічний порядок блокувань: student -> discipline_group(s)
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(intent!.StudentId, conn, tx, cancellationToken);
            string gFirst = string.CompareOrdinal(intent.PrimaryGroupId, intent.SecondGroupId) <= 0
                ? intent.PrimaryGroupId : intent.SecondGroupId;
            string gSecond = gFirst == intent.PrimaryGroupId ? intent.SecondGroupId : intent.PrimaryGroupId;
            var grpA = await _groupRepo.GetGroupWithDisciplineForUpdateAsync(gFirst, conn, tx, cancellationToken);
            var grpB = gFirst == gSecond ? grpA : await _groupRepo.GetGroupWithDisciplineForUpdateAsync(gSecond, conn, tx, cancellationToken);
            var primaryGroupWithDisc = gFirst == intent.PrimaryGroupId ? grpA : grpB;
            var secondGroupWithDisc = gFirst == intent.SecondGroupId ? grpA : grpB;

            if (student == null || !primaryGroupWithDisc.HasValue || !secondGroupWithDisc.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                await _coordRepo.RecordHistoryStandaloneAsync(
                    "assign_rejected", role, owner, req.Generation, state!.Generation, true,
                    intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                    "entity_not_found", false, CancellationToken.None);
                return ServiceResult<object>.Failure(
                    StatusCodes.Status404NotFound,
                    "entity_not_found",
                    "Сутність не знайдено",
                    "Студента або групу не знайдено.");
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            var policyError = await ValidateDomainRulesAndReserveInTxAsync(
                role, owner, state!, req, intent, student,
                primaryGroupWithDisc.Value.Group, secondGroupWithDisc.Value.DisciplineEcts,
                nowUtc, conn, tx, cancellationToken);
            if (policyError.Error != null)
            {
                return policyError.Error;
            }

            // 4. Атомарно створюємо запис, відомість, оновлюємо намір, сповіщення, потік та історію
            Guid assignedEnrollmentId = await PersistAssignedSecondChoiceInTxAsync(
                role, owner, state!, req.Generation, intent, secondGroupWithDisc.Value.DisciplineEcts,
                nowUtc, conn, tx, cancellationToken);

            await tx.CommitAsync(cancellationToken);

            StructuredJsonLogger.LogEvent(_options.InstanceId, "coordinator_assign_accepted", new Dictionary<string, object?>
            {
                ["owner"] = owner,
                ["generation"] = req.Generation,
                ["intent_id"] = intent.IntentId.ToString("D"),
                ["student_id"] = intent.StudentId,
                ["target_group_id"] = intent.SecondGroupId,
                ["assigned_enrollment_id"] = assignedEnrollmentId.ToString("D"),
                ["remaining_seats"] = policyError.RemainingSeats
            });

            return ServiceResult<object>.Ok(new
            {
                assigned = true,
                already_assigned = false,
                intent_id = intent.IntentId.ToString("D"),
                request_id = intent.RequestId.ToString("D"),
                student_id = intent.StudentId,
                target_group_id = intent.SecondGroupId,
                enrollment_id = assignedEnrollmentId.ToString("D"),
                owner,
                generation = req.Generation,
                remaining_seats = policyError.RemainingSeats
            });
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<(CoordinatorStateRecord? State, ServiceResult<object>? Error)> ValidateGenerationInTxAsync(
        string role,
        string owner,
        CoordinatorAssignRequestDto req,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        var state = await _coordRepo.GetStateForUpdateAsync(role, conn, tx, cancellationToken);
        long? registeredGen = state?.Generation;

        if (string.IsNullOrWhiteSpace(owner) || req.Generation <= 0)
        {
            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, string.IsNullOrWhiteSpace(owner) ? "unknown" : owner,
                req.Generation, registeredGen, _options.FencingEnabled,
                req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                "invalid_owner_or_generation", false, CancellationToken.None);

            return (null, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "invalid_coordinator_credentials",
                "Некоректні реквізити координатора",
                "Потрібні коректні owner та generation > 0."));
        }

        if (state == null)
        {
            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, owner, req.Generation, null, _options.FencingEnabled,
                req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                "unregistered_generation", false, CancellationToken.None);

            return (null, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "unregistered_generation",
                "Покоління координатора не зареєстроване на ресурсі",
                $"Поточне покоління ролі '{role}' не зареєстроване на ресурсі."));
        }

        if (req.Generation != state.Generation || !string.Equals(owner, state.Owner, StringComparison.Ordinal))
        {
            string failCode = req.Generation < state.Generation
                ? "stale_generation"
                : (!string.Equals(owner, state.Owner, StringComparison.Ordinal) ? "wrong_owner" : "unregistered_generation");

            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, _options.FencingEnabled,
                req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                failCode, false, CancellationToken.None);

            return (null, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                failCode,
                "Операцію відхилено захистом покоління (Fencing)",
                $"Поточний власник '{state.Owner}' (generation={state.Generation}) витіснив '{owner}' (generation={req.Generation})."));
        }

        return (state, null);
    }

    private async Task<(LockedIntent? Intent, ServiceResult<object>? EarlyResult)> ReadAndValidateIntentForUpdateInTxAsync(
        string role,
        string owner,
        CoordinatorStateRecord state,
        CoordinatorAssignRequestDto req,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        LockedIntent? intent = null;
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, user_id, student_id, primary_group_id, primary_discipline_id,
                   second_group_id, second_discipline_id, status, assigned_enrollment_id
            FROM second_choice_intents
            WHERE id = @id
            FOR UPDATE;", conn, tx))
        {
            cmd.Parameters.AddWithValue("id", req.IntentId);
            await using var rd = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await rd.ReadAsync(cancellationToken))
            {
                intent = new LockedIntent(
                    rd.GetGuid(0),
                    rd.GetGuid(1),
                    rd.GetString(2),
                    rd.GetString(3),
                    rd.GetString(4),
                    rd.GetString(5),
                    rd.GetString(6),
                    rd.GetString(7),
                    rd.GetString(8),
                    rd.IsDBNull(9) ? null : rd.GetGuid(9));
            }
        }

        if (intent == null)
        {
            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                "intent_not_found", false, CancellationToken.None);
            return (null, ServiceResult<object>.Failure(
                StatusCodes.Status404NotFound,
                "second_choice_not_found",
                "Намір другого вибору не знайдено",
                $"Намір '{req.IntentId}' відсутній."));
        }

        if (string.Equals(intent.Status, "assigned", StringComparison.Ordinal))
        {
            await tx.CommitAsync(cancellationToken);
            return (null, ServiceResult<object>.Ok(new
            {
                assigned = true,
                already_assigned = true,
                intent_id = intent.IntentId.ToString("D"),
                request_id = intent.RequestId.ToString("D"),
                student_id = intent.StudentId,
                target_group_id = intent.SecondGroupId,
                enrollment_id = intent.AssignedEnrollmentId?.ToString("D"),
                owner,
                generation = req.Generation
            }));
        }

        if (!string.Equals(intent.Status, "pending", StringComparison.Ordinal))
        {
            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                $"intent_status_{intent.Status}", false, CancellationToken.None);
            return (null, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "intent_not_pending",
                "Намір другого вибору не очікує розподілу",
                $"Намір '{intent.IntentId}' має статус '{intent.Status}'."));
        }

        return (intent, null);
    }

    private async Task<(int RemainingSeats, ServiceResult<object>? Error)> ValidateDomainRulesAndReserveInTxAsync(
        string role,
        string owner,
        CoordinatorStateRecord state,
        CoordinatorAssignRequestDto req,
        LockedIntent intent,
        StudentEntity student,
        DisciplineGroupEntity pGroup,
        decimal sEcts,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (!pGroup.Closed && pGroup.ClosesAt > nowUtc)
        {
            await tx.RollbackAsync(cancellationToken);
            await _coordRepo.RecordHistoryStandaloneAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "enrollment_not_closed", false, CancellationToken.None);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "enrollment_not_closed",
                "Запис на перший вибір ще не закрито",
                $"Призначення другого вибору виконується лише після закриття групи '{intent.PrimaryGroupId}'."));
        }

        if (await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(
                intent.StudentId, intent.PrimaryDisciplineId, conn, tx, cancellationToken))
        {
            await MarkIntentTerminalStatusAsync(intent.IntentId, "skipped_primary_obtained", "Перший вибір уже отримано", nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "primary_already_obtained", false, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "primary_already_obtained",
                "Перший вибір уже отримано",
                $"Студент '{intent.StudentId}' уже має активний запис на дисципліну першого вибору."));
        }

        if (await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(
                intent.StudentId, intent.SecondDisciplineId, conn, tx, cancellationToken))
        {
            await MarkIntentTerminalStatusAsync(intent.IntentId, "rejected", "Дублювання дисципліни другого вибору", nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "duplicate_discipline_enrollment", false, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "duplicate_discipline_enrollment",
                "Дублювання дисципліни",
                $"Студент уже зарахований на '{intent.SecondDisciplineId}'."));
        }

        if (!EnrollmentDomainRules.CanEnrollWithDisciplineLimit(student.ActiveCount, student.MaxDisciplines))
        {
            await MarkIntentTerminalStatusAsync(intent.IntentId, "rejected", "Перевищено ліміт K дисциплін", nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "discipline_limit_exceeded", false, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "discipline_limit_exceeded",
                "Перевищено ліміт кількості дисциплін",
                $"Студент уже досяг максимуму {student.MaxDisciplines} дисциплін."));
        }

        if (!EnrollmentDomainRules.CanEnrollWithEcts(student.ActiveEcts, sEcts))
        {
            await MarkIntentTerminalStatusAsync(intent.IntentId, "rejected", "Перевищено ліміт 30.0 ECTS", nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "ects_limit_exceeded", false, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "ects_limit_exceeded",
                "Перевищено ліміт 30.0 ЄКТС",
                $"Додавання {sEcts} ЄКТС перевищує ліміт 30.0 ЄКТС."));
        }

        int? remainingAfter = await _groupRepo.DecrementAvailableReturningRemainingAsync(
            intent.SecondGroupId, conn, tx, cancellationToken);
        if (!remainingAfter.HasValue)
        {
            await MarkIntentTerminalStatusAsync(intent.IntentId, "rejected", "У групі другого вибору закінчилися місця", nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "assign_rejected", role, owner, req.Generation, state.Generation, true,
                intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, null, false,
                "group_full", false, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (0, ServiceResult<object>.Failure(
                StatusCodes.Status409Conflict,
                "group_full",
                "Немає вільних місць у групі другого вибору",
                $"У групі '{intent.SecondGroupId}' закінчилися місця."));
        }

        await _enrollmentRepo.UpdateStudentStatsAsync(intent.StudentId, +1, sEcts, conn, tx, cancellationToken);
        return (remainingAfter.Value, null);
    }

    private async Task<Guid> PersistAssignedSecondChoiceInTxAsync(
        string role,
        string owner,
        CoordinatorStateRecord state,
        long generation,
        LockedIntent intent,
        decimal sEcts,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        Guid assignedEnrollmentId = Guid.NewGuid();
        DateTimeOffset expiresAtUtc = nowUtc.AddMinutes(15);
        await _enrollmentRepo.CreateEnrollmentAsync(
            assignedEnrollmentId,
            intent.StudentId,
            intent.SecondGroupId,
            intent.SecondDisciplineId,
            "confirmed",
            1,
            nowUtc,
            expiresAtUtc,
            idempotencyKey: null,
            requestPayloadHash: null,
            conn,
            tx,
            cancellationToken,
            idempotencyOperation: "COORDINATOR_SECOND_CHOICE",
            idempotencyState: "completed");

        await using (var reqUpsertCmd = new NpgsqlCommand(@"
            INSERT INTO enrollment_requests (
                id, student_id, group_id, assigned_group_id, status, rejection_reason,
                created_at, started_at, finished_at, execution_channel, enrollment_id, requested_enrollment_id
            ) VALUES (
                @reqId, @studId, @grpId, @grpId, 'done', NULL,
                @nowUtc, @nowUtc, @nowUtc, 'dpc_queue', @eid, @eid
            )
            ON CONFLICT (id) DO UPDATE SET
                status = 'done',
                assigned_group_id = @grpId,
                finished_at = @nowUtc;", conn, tx))
        {
            reqUpsertCmd.Parameters.AddWithValue("reqId", intent.RequestId);
            reqUpsertCmd.Parameters.AddWithValue("studId", intent.StudentId);
            reqUpsertCmd.Parameters.AddWithValue("grpId", intent.SecondGroupId);
            reqUpsertCmd.Parameters.AddWithValue("eid", assignedEnrollmentId);
            reqUpsertCmd.Parameters.AddWithValue("nowUtc", nowUtc);
            await reqUpsertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await _decanateRepo.InsertRosterEntryAsync(
            intent.RequestId,
            intent.StudentId,
            intent.SecondGroupId,
            intent.SecondDisciplineId,
            sEcts,
            assignedEnrollmentId,
            "second_choice_coordinator",
            nowUtc,
            conn,
            tx,
            cancellationToken);

        await using (var updIntentCmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = 'assigned',
                assigned_enrollment_id = @eid,
                assigned_by_owner = @owner,
                assigned_generation = @gen,
                updated_at = @nowUtc
            WHERE id = @id;", conn, tx))
        {
            updIntentCmd.Parameters.AddWithValue("id", intent.IntentId);
            updIntentCmd.Parameters.AddWithValue("eid", assignedEnrollmentId);
            updIntentCmd.Parameters.AddWithValue("owner", owner);
            updIntentCmd.Parameters.AddWithValue("gen", generation);
            updIntentCmd.Parameters.AddWithValue("nowUtc", nowUtc);
            await updIntentCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await _notificationRepo.InsertNotificationWithOutboxAsync(
            intent.UserId,
            intent.StudentId,
            assignedEnrollmentId,
            null,
            "registration.succeeded",
            "Зареєстровано у відомості за другим вибором",
            $"Розподільник РПО ({owner}, gen={generation}) зарахував студента {intent.StudentId} до групи другого вибору {intent.SecondGroupId}.",
            new
            {
                intent_id = intent.IntentId.ToString("D"),
                request_id = intent.RequestId.ToString("D"),
                enrollment_id = assignedEnrollmentId.ToString("D"),
                group_id = intent.SecondGroupId,
                discipline_id = intent.SecondDisciplineId,
                owner,
                generation
            },
            nowUtc,
            conn,
            tx,
            cancellationToken,
            dedupKey: $"sc-assign:{intent.IntentId:D}");

        Guid streamEventId = Guid.NewGuid();
        string streamJson = JsonSerializer.Serialize(new
        {
            event_id = streamEventId.ToString("D"),
            request_id = intent.RequestId.ToString("D"),
            student_id = intent.StudentId,
            discipline_id = intent.SecondDisciplineId,
            group_id = intent.SecondGroupId,
            event_time = nowUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        });
        await _outboxRepo.InsertRawEventAsync(
            streamEventId,
            "enrollment.stream_recorded",
            "enrollment",
            assignedEnrollmentId.ToString("D"),
            1,
            nowUtc,
            streamJson,
            "enrollments",
            intent.SecondDisciplineId,
            conn,
            tx,
            cancellationToken);

        await _coordRepo.InsertHistoryAsync(
            "assign_accepted", role, owner, generation, state.Generation, true,
            intent.IntentId, intent.RequestId, intent.StudentId, intent.SecondGroupId, assignedEnrollmentId, true,
            null, false, nowUtc, conn, tx, cancellationToken);

        return assignedEnrollmentId;
    }

    private static async Task MarkIntentTerminalStatusAsync(
        Guid intentId,
        string status,
        string reason,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE second_choice_intents
            SET status = @status,
                rejection_reason = @reason,
                updated_at = @nowUtc
            WHERE id = @id;", conn, tx);
        cmd.Parameters.AddWithValue("id", intentId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("nowUtc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record LockedIntent(
        Guid IntentId,
        Guid RequestId,
        string UserId,
        string StudentId,
        string PrimaryGroupId,
        string PrimaryDisciplineId,
        string SecondGroupId,
        string SecondDisciplineId,
        string Status,
        Guid? AssignedEnrollmentId);
}
