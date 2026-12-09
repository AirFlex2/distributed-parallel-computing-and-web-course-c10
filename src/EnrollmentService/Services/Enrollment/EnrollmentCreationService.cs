using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс створення резервування місця у Web-контурі С10 (О1.1–О1.4, О2.1–О2.3, ЛР5, ЛР6):
/// перевіряє ідемпотентність, блокує студента і групу, застосовує бізнес-обмеження (K/ЄКТС/вікно),
/// атомарно резервує місце, формує події Outbox/сповіщення та намір другого вибору в одній транзакції.
/// </summary>
public sealed class EnrollmentCreationService
{
    private readonly GroupRepository _groupRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ServiceOptions _options;
    private readonly OutboxRepository _outboxRepo;
    private readonly NotificationRepository _notificationRepo;
    private readonly SecondChoiceRepository _secondChoiceRepo;

    public EnrollmentCreationService(
        GroupRepository groupRepo,
        EnrollmentRepository enrollmentRepo,
        IDbConnectionFactory connectionFactory,
        ServiceOptions options,
        OutboxRepository outboxRepo,
        NotificationRepository notificationRepo,
        SecondChoiceRepository secondChoiceRepo)
    {
        _groupRepo = groupRepo;
        _enrollmentRepo = enrollmentRepo;
        _connectionFactory = connectionFactory;
        _options = options;
        _outboxRepo = outboxRepo;
        _notificationRepo = notificationRepo;
        _secondChoiceRepo = secondChoiceRepo;
    }

    public async Task<ServiceResult<WebEnrollmentResponseDto>> CreateEnrollmentAsync(
        string studentId,
        CreateWebEnrollmentDto dto,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var inputValidation = ValidateCreateInput(dto, out string groupId, out string? secondChoiceGroupId);
        if (inputValidation != null)
        {
            return inputValidation;
        }

        string payloadFingerprint = EnrollmentDomainRules.ComputeWebEnrollmentFingerprint(
            studentId,
            groupId,
            EnrollmentDomainRules.CreateEnrollmentOperation,
            secondChoiceGroupId);

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);

        var fastReplay = await CheckPreTxIdempotencyAsync(
            studentId, groupId, secondChoiceGroupId, idempotencyKey, payloadFingerprint, conn, cancellationToken);
        if (fastReplay != null)
        {
            return fastReplay;
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            var txReplay = await AcquireAndCheckInTxIdempotencyAsync(
                studentId, groupId, secondChoiceGroupId, idempotencyKey, conn, tx, cancellationToken);
            if (txReplay != null)
            {
                return txReplay;
            }

            // Канонічний порядок блокувань: student -> primary discipline_group
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "student_not_found",
                    "Студента не знайдено",
                    $"Студент з ідентифікатором '{studentId}' відсутній у базі даних.");
            }

            var groupWithDisc = await _groupRepo.GetGroupWithDisciplineForUpdateAsync(groupId, conn, tx, cancellationToken);
            if (!groupWithDisc.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{groupId}' не існує.");
            }

            var group = groupWithDisc.Value.Group;
            string disciplineId = group.DisciplineId;
            string disciplineTitle = groupWithDisc.Value.DisciplineTitle;
            decimal disciplineEcts = groupWithDisc.Value.DisciplineEcts;

            var (secondGroupWithDisc, secondChoiceValidationError) = await ValidateSecondChoiceGroupInTxAsync(
                secondChoiceGroupId, disciplineId, conn, tx, cancellationToken);
            if (secondChoiceValidationError != null)
            {
                return secondChoiceValidationError;
            }

            bool alreadyEnrolled = await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(
                studentId, disciplineId, conn, tx, cancellationToken);

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            var policy = EnrollmentPolicy.Check(student, group, disciplineEcts, nowUtc, alreadyEnrolled);
            if (!policy.Allowed)
            {
                return await HandlePolicyRejectionInTxAsync(
                    policy, studentId, groupId, disciplineId, secondChoiceGroupId, secondGroupWithDisc,
                    idempotencyKey, payloadFingerprint, nowUtc, conn, tx, cancellationToken);
            }

            var enrollmentId = Guid.NewGuid();
            var expiresAtUtc = nowUtc.AddMinutes(15);

            int? remainingAvailable = await _groupRepo.DecrementAvailableReturningRemainingAsync(
                groupId, conn, tx, cancellationToken);
            if (!remainingAvailable.HasValue)
            {
                return await HandleGroupFullAfterCheckInTxAsync(
                    studentId, groupId, disciplineId, secondChoiceGroupId, secondGroupWithDisc,
                    idempotencyKey, payloadFingerprint, nowUtc, conn, tx, cancellationToken);
            }

            var responseDto = await PersistHeldEnrollmentAndEventsInTxAsync(
                enrollmentId, studentId, groupId, disciplineId, disciplineTitle, disciplineEcts,
                group, remainingAvailable.Value, secondChoiceGroupId, secondGroupWithDisc,
                idempotencyKey, payloadFingerprint, nowUtc, expiresAtUtc, conn, tx, cancellationToken);

            await tx.CommitAsync(cancellationToken);

            // О2.3: Контрольована відмова після COMMIT, але до відправлення HTTP-відповіді клієнту
            FaultInjector.MaybeTriggerAfterCommitBeforeResponse(_options, enrollmentId, studentId, idempotencyKey);

            return ServiceResult<WebEnrollmentResponseDto>.Ok(responseDto);
        }
        catch (PostgresException pex) when (pex.SqlState == "23505" && !string.IsNullOrWhiteSpace(idempotencyKey))
        {
            await tx.RollbackAsync(cancellationToken);
            var dupResult = await HandleUniqueViolationReplayAsync(
                studentId, groupId, idempotencyKey, conn, cancellationToken);
            if (dupResult != null)
            {
                return dupResult;
            }
            throw;
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private ServiceResult<WebEnrollmentResponseDto>? ValidateCreateInput(
        CreateWebEnrollmentDto dto,
        out string groupId,
        out string? secondChoiceGroupId)
    {
        groupId = string.Empty;
        secondChoiceGroupId = null;

        if (string.IsNullOrWhiteSpace(dto.GroupId) || dto.GroupId.Trim().Length > 64 || dto.GroupId.Contains(' '))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_group_id_format",
                "Некоректні дані запиту (Unprocessable Entity)",
                "Поле 'group_id' є обов'язковим, не може бути порожнім або містити пробіли.");
        }

        groupId = dto.GroupId.Trim();
        secondChoiceGroupId = string.IsNullOrWhiteSpace(dto.SecondChoiceGroupId)
            ? null
            : dto.SecondChoiceGroupId.Trim();

        if (secondChoiceGroupId != null)
        {
            if (!_options.SecondChoiceEnabled)
            {
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "second_choice_disabled",
                    "Функціональність другого вибору вимкнена",
                    "Параметр 'second_choice_group_id' вимкнено прапорцем SECOND_CHOICE_ENABLED=false.");
            }

            if (secondChoiceGroupId.Length > 64 || secondChoiceGroupId.Contains(' '))
            {
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status422UnprocessableEntity,
                    "invalid_second_choice_group_id",
                    "Некоректні дані другого вибору",
                    "Поле 'second_choice_group_id' не може бути порожнім, містити пробіли або перевищувати 64 символи.");
            }
        }

        return null;
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>?> CheckPreTxIdempotencyAsync(
        string studentId,
        string groupId,
        string? secondChoiceGroupId,
        string? idempotencyKey,
        string payloadFingerprint,
        NpgsqlConnection conn,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        var existing = await _enrollmentRepo.GetIdempotencyRecordByKeyAsync(idempotencyKey, conn, null, cancellationToken);
        if (existing != null)
        {
            bool isExpired = existing.IdempotencyExpiresAt.HasValue
                && existing.IdempotencyExpiresAt.Value <= DateTimeOffset.UtcNow;

            if (!isExpired)
            {
                if (string.Equals(existing.State, "processing", StringComparison.OrdinalIgnoreCase))
                {
                    return ServiceResult<WebEnrollmentResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "idempotency_key_in_progress",
                        "Операція за цим ключем ідемпотентності вже виконується",
                        "Запит із вказаним Idempotency-Key наразі перебуває в стані обробки (processing). Повторіть спробу пізніше.");
                }

                if (!EnrollmentDomainRules.IsMatchingWebEnrollmentFingerprint(
                        existing.RequestPayloadHash,
                        existing.StudentId,
                        existing.Operation,
                        studentId,
                        groupId,
                        EnrollmentDomainRules.CreateEnrollmentOperation,
                        secondChoiceGroupId))
                {
                    return ServiceResult<WebEnrollmentResponseDto>.Failure(
                        StatusCodes.Status422UnprocessableEntity,
                        "idempotency_key_payload_mismatch",
                        "Невідповідність корисного навантаження ключа ідемпотентності",
                        "Ключ Idempotency-Key вже використано для іншого запиту або іншого студента.");
                }

                return ServiceResult<WebEnrollmentResponseDto>.Ok(existing.GetSavedOrFallbackResponse());
            }
        }

        if (secondChoiceGroupId != null)
        {
            var existingIntent = await _secondChoiceRepo.GetByIdempotencyKeyAsync(studentId, idempotencyKey, conn, null, cancellationToken);
            if (existingIntent != null && existingIntent.PrimaryEnrollmentId == null)
            {
                if (!string.Equals(existingIntent.RequestPayloadHash, payloadFingerprint, StringComparison.Ordinal))
                {
                    return ServiceResult<WebEnrollmentResponseDto>.Failure(
                        StatusCodes.Status422UnprocessableEntity,
                        "idempotency_key_payload_mismatch",
                        "Невідповідність корисного навантаження ключа ідемпотентності",
                        "Ключ Idempotency-Key вже використано для іншого запиту другого вибору.");
                }

                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    existingIntent.PrimaryFailureCode ?? "primary_unavailable_second_choice_saved",
                    "Перший вибір недоступний; намір другого вибору збережено",
                    $"Група першого вибору '{groupId}' недоступна; намір другого вибору для групи '{existingIntent.SecondGroupId}' збережено ({existingIntent.Status}).",
                    BuildSecondChoiceExtensions(existingIntent));
            }
        }

        return null;
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>?> AcquireAndCheckInTxIdempotencyAsync(
        string studentId,
        string groupId,
        string? secondChoiceGroupId,
        string? idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        bool keyLockAcquired = await _enrollmentRepo.TryAcquireIdempotencyKeyLockAsync(
            idempotencyKey, conn, tx, maxWaitMs: 150, cancellationToken: cancellationToken);

        if (!keyLockAcquired)
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "idempotency_key_in_progress",
                "Операція за цим ключем ідемпотентності вже виконується",
                "Запит із вказаним Idempotency-Key наразі обробляється паралельною транзакцією. Повторіть спробу пізніше.");
        }

        var existingInTx = await _enrollmentRepo.GetIdempotencyRecordByKeyAsync(idempotencyKey, conn, tx, cancellationToken);
        if (existingInTx == null)
        {
            return null;
        }

        bool isExpiredInTx = existingInTx.IdempotencyExpiresAt.HasValue
            && existingInTx.IdempotencyExpiresAt.Value <= DateTimeOffset.UtcNow;

        if (isExpiredInTx)
        {
            await _enrollmentRepo.ClearExpiredIdempotencyKeyOnEnrollmentAsync(
                existingInTx.EnrollmentId, conn, tx, cancellationToken);
            return null;
        }

        await tx.RollbackAsync(cancellationToken);

        if (string.Equals(existingInTx.State, "processing", StringComparison.OrdinalIgnoreCase))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "idempotency_key_in_progress",
                "Операція за цим ключем ідемпотентності вже виконується",
                "Запит із вказаним Idempotency-Key наразі перебуває в стані обробки (processing). Повторіть спробу пізніше.");
        }

        if (!EnrollmentDomainRules.IsMatchingWebEnrollmentFingerprint(
                existingInTx.RequestPayloadHash,
                existingInTx.StudentId,
                existingInTx.Operation,
                studentId,
                groupId,
                EnrollmentDomainRules.CreateEnrollmentOperation,
                secondChoiceGroupId))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "idempotency_key_payload_mismatch",
                "Невідповідність корисного навантаження ключа ідемпотентності",
                "Ключ Idempotency-Key вже використано для іншого запиту або іншого студента.");
        }

        return ServiceResult<WebEnrollmentResponseDto>.Ok(existingInTx.GetSavedOrFallbackResponse());
    }

    private async Task<((DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? Group, ServiceResult<WebEnrollmentResponseDto>? Error)> ValidateSecondChoiceGroupInTxAsync(
        string? secondChoiceGroupId,
        string primaryDisciplineId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (secondChoiceGroupId == null)
        {
            return (null, null);
        }

        var secondGroupWithDisc = await _groupRepo.GetGroupWithDisciplineAsync(
            secondChoiceGroupId, conn, tx, forUpdate: false, cancellationToken);
        if (!secondGroupWithDisc.HasValue)
        {
            await tx.RollbackAsync(cancellationToken);
            return (null, ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "second_choice_group_not_found",
                "Групу другого вибору не знайдено",
                $"Група другого вибору '{secondChoiceGroupId}' не існує."));
        }

        if (string.Equals(secondGroupWithDisc.Value.Group.DisciplineId, primaryDisciplineId, StringComparison.Ordinal))
        {
            await tx.RollbackAsync(cancellationToken);
            return (null, ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "second_choice_same_discipline",
                "Другий вибір має бути іншою дисципліною",
                "Група другого вибору повинна належати іншій дисципліні, ніж перший вибір."));
        }

        return (secondGroupWithDisc, null);
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>> HandlePolicyRejectionInTxAsync(
        EnrollmentPolicy.CheckResult policy,
        string studentId,
        string groupId,
        string disciplineId,
        string? secondChoiceGroupId,
        (DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? secondGroupWithDisc,
        string? idempotencyKey,
        string payloadFingerprint,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (secondChoiceGroupId != null &&
            secondGroupWithDisc.HasValue &&
            policy.GetHttpStatusCode() == StatusCodes.Status409Conflict &&
            policy.ErrorCode is "group_full" or "group_closed" or "window_not_active" or "outside_enrollment_window")
        {
            var savedIntent = await SavePendingSecondChoiceFallbackInTxAsync(
                studentId,
                groupId,
                disciplineId,
                policy.ErrorCode ?? "group_unavailable",
                secondChoiceGroupId,
                secondGroupWithDisc.Value.Group.DisciplineId,
                idempotencyKey,
                payloadFingerprint,
                nowUtc,
                conn,
                tx,
                cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                policy.ErrorCode ?? "policy_violation",
                policy.GetErrorTitle(),
                $"{policy.RejectionReason} Намір другого вибору для '{secondChoiceGroupId}' збережено ({savedIntent.Status}).",
                BuildSecondChoiceExtensions(savedIntent));
        }

        await tx.RollbackAsync(cancellationToken);
        return ServiceResult<WebEnrollmentResponseDto>.Failure(
            policy.GetHttpStatusCode(),
            policy.ErrorCode ?? "policy_violation",
            policy.GetErrorTitle(),
            policy.RejectionReason ?? "Запит відхилено правилами предметної області.");
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>> HandleGroupFullAfterCheckInTxAsync(
        string studentId,
        string groupId,
        string disciplineId,
        string? secondChoiceGroupId,
        (DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? secondGroupWithDisc,
        string? idempotencyKey,
        string payloadFingerprint,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (secondChoiceGroupId != null && secondGroupWithDisc.HasValue)
        {
            var savedIntent = await SavePendingSecondChoiceFallbackInTxAsync(
                studentId,
                groupId,
                disciplineId,
                "group_full",
                secondChoiceGroupId,
                secondGroupWithDisc.Value.Group.DisciplineId,
                idempotencyKey,
                payloadFingerprint,
                nowUtc,
                conn,
                tx,
                cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "group_full",
                "У групі немає вільних місць",
                $"У навчальній групі '{groupId}' вичерпано доступні місця. Намір другого вибору для '{secondChoiceGroupId}' збережено ({savedIntent.Status}).",
                BuildSecondChoiceExtensions(savedIntent));
        }

        await tx.RollbackAsync(cancellationToken);
        return ServiceResult<WebEnrollmentResponseDto>.Failure(
            StatusCodes.Status409Conflict,
            "group_full",
            "У групі немає вільних місць",
            $"У навчальній групі '{groupId}' вичерпано доступні місця.");
    }

    private async Task<WebEnrollmentResponseDto> PersistHeldEnrollmentAndEventsInTxAsync(
        Guid enrollmentId,
        string studentId,
        string groupId,
        string disciplineId,
        string disciplineTitle,
        decimal disciplineEcts,
        DisciplineGroupEntity group,
        int remainingAvailable,
        string? secondChoiceGroupId,
        (DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? secondGroupWithDisc,
        string? idempotencyKey,
        string payloadFingerprint,
        DateTimeOffset nowUtc,
        DateTimeOffset expiresAtUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await _enrollmentRepo.UpdateStudentStatsAsync(studentId, +1, disciplineEcts, conn, tx, cancellationToken);

        var responseDto = new WebEnrollmentResponseDto(
            enrollmentId.ToString("D"),
            studentId,
            groupId,
            disciplineId,
            disciplineTitle,
            disciplineEcts,
            "held",
            1,
            nowUtc,
            expiresAtUtc,
            EnrollmentDomainRules.FormatInUniversityTimeZone(nowUtc, group.UniversityTz),
            EnrollmentDomainRules.FormatInUniversityTimeZone(expiresAtUtc, group.UniversityTz),
            group.UniversityTz,
            _options.InstanceId);

        string? savedResponseJson = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? JsonSerializer.Serialize(responseDto)
            : null;
        string? savedLocation = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? $"/v1/enrollments/{enrollmentId:D}"
            : null;
        DateTimeOffset? idempotencyExpiresAt = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? nowUtc.AddMinutes(Math.Max(1, _options.IdempotencyKeyTtlMinutes))
            : null;

        await _enrollmentRepo.CreateEnrollmentAsync(
            enrollmentId,
            studentId,
            groupId,
            disciplineId,
            "held",
            1,
            nowUtc,
            expiresAtUtc,
            idempotencyKey,
            !string.IsNullOrWhiteSpace(idempotencyKey) ? payloadFingerprint : null,
            conn,
            tx,
            cancellationToken,
            EnrollmentDomainRules.CreateEnrollmentOperation,
            "completed",
            StatusCodes.Status201Created,
            savedResponseJson,
            savedLocation,
            idempotencyExpiresAt);

        // Web О4.2: Атомарний запис доменних подій Outbox у тій самій транзакції PostgreSQL
        await _outboxRepo.InsertEventAsync(
            Guid.NewGuid(),
            "enrollment.created",
            "enrollment",
            enrollmentId.ToString("D"),
            1,
            nowUtc,
            new
            {
                enrollment_id = enrollmentId.ToString("D"),
                student_id = studentId,
                group_id = groupId,
                discipline_id = disciplineId,
                ects = disciplineEcts,
                status = "held",
                expires_at = expiresAtUtc.UtcDateTime.ToString("O")
            },
            conn,
            tx,
            cancellationToken);

        if (remainingAvailable == 0)
        {
            await _outboxRepo.InsertEventAsync(
                Guid.NewGuid(),
                "group.full",
                "group",
                groupId,
                1,
                nowUtc,
                new
                {
                    group_id = groupId,
                    discipline_id = disciplineId,
                    seats = group.Seats,
                    available = 0,
                    triggered_by_enrollment_id = enrollmentId.ToString("D")
                },
                conn,
                tx,
                cancellationToken);
        }

        if (remainingAvailable <= _options.LowSeatsThreshold)
        {
            await EmitLowSeatsNotificationsInTxAsync(
                groupId, disciplineId, remainingAvailable, group.Seats,
                enrollmentId, nowUtc, conn, tx, cancellationToken);
        }

        if (secondChoiceGroupId != null && secondGroupWithDisc.HasValue)
        {
            await _secondChoiceRepo.InsertIntentAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                studentId,
                studentId,
                groupId,
                disciplineId,
                enrollmentId,
                null,
                secondChoiceGroupId,
                secondGroupWithDisc.Value.Group.DisciplineId,
                "standby_primary_held",
                idempotencyKey != null ? $"sc:{idempotencyKey}" : null,
                payloadFingerprint,
                nowUtc,
                conn,
                tx,
                cancellationToken);
        }

        return responseDto;
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>?> HandleUniqueViolationReplayAsync(
        string studentId,
        string groupId,
        string idempotencyKey,
        NpgsqlConnection conn,
        CancellationToken cancellationToken)
    {
        var existing = await _enrollmentRepo.GetIdempotencyRecordByKeyAsync(idempotencyKey, conn, null, cancellationToken);
        if (existing == null)
        {
            return null;
        }

        if (string.Equals(existing.State, "processing", StringComparison.OrdinalIgnoreCase))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "idempotency_key_in_progress",
                "Операція за цим ключем ідемпотентності вже виконується",
                "Запит із вказаним Idempotency-Key наразі перебуває в стані обробки (processing). Повторіть спробу пізніше.");
        }

        if (!EnrollmentDomainRules.IsMatchingWebEnrollmentFingerprint(
                existing.RequestPayloadHash,
                existing.StudentId,
                existing.Operation,
                studentId,
                groupId))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "idempotency_key_payload_mismatch",
                "Невідповідність корисного навантаження ключа ідемпотентності",
                "Ключ Idempotency-Key вже використано для іншого запиту або іншого студента.");
        }

        return ServiceResult<WebEnrollmentResponseDto>.Ok(existing.GetSavedOrFallbackResponse());
    }

    private async Task<SecondChoiceIntentRecord> SavePendingSecondChoiceFallbackInTxAsync(
        string studentId,
        string primaryGroupId,
        string primaryDisciplineId,
        string primaryFailureCode,
        string secondGroupId,
        string secondDisciplineId,
        string? idempotencyKey,
        string payloadFingerprint,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await _secondChoiceRepo.GetByIdempotencyKeyAsync(studentId, idempotencyKey, conn, tx, cancellationToken);
            if (existing != null)
            {
                return existing;
            }
        }

        Guid intentId = Guid.NewGuid();
        Guid intentReqId = Guid.NewGuid();
        await _secondChoiceRepo.InsertIntentAsync(
            intentId,
            intentReqId,
            studentId,
            studentId,
            primaryGroupId,
            primaryDisciplineId,
            null,
            primaryFailureCode,
            secondGroupId,
            secondDisciplineId,
            "pending",
            idempotencyKey,
            payloadFingerprint,
            nowUtc,
            conn,
            tx,
            cancellationToken);

        return new SecondChoiceIntentRecord(
            intentId,
            intentReqId,
            studentId,
            studentId,
            primaryGroupId,
            primaryDisciplineId,
            null,
            primaryFailureCode,
            secondGroupId,
            secondDisciplineId,
            "pending",
            idempotencyKey,
            payloadFingerprint,
            null,
            null,
            null,
            null,
            nowUtc,
            nowUtc);
    }

    private async Task EmitLowSeatsNotificationsInTxAsync(
        string groupId,
        string disciplineId,
        int remainingSeats,
        int totalSeats,
        Guid triggeredByEnrollmentId,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        var watchers = await _notificationRepo.GetGroupWatcherUserIdsAsync(
            groupId, excludeUserId: null, conn, tx, cancellationToken);

        foreach (string watcherUserId in watchers)
        {
            await _notificationRepo.InsertNotificationWithOutboxAsync(
                watcherUserId,
                null,
                null,
                null,
                "group.seats_remaining",
                $"У групі {groupId} залишилося {remainingSeats} місць",
                $"У групі {groupId} залишилося {remainingSeats} із {totalSeats} вільних місць.",
                new
                {
                    group_id = groupId,
                    discipline_id = disciplineId,
                    remaining_seats = remainingSeats,
                    seats = totalSeats
                },
                nowUtc,
                conn,
                tx,
                cancellationToken,
                dedupKey: $"lowseats:{groupId}:{triggeredByEnrollmentId:D}:{watcherUserId}");
        }
    }

    private static Dictionary<string, object?> BuildSecondChoiceExtensions(SecondChoiceIntentRecord intent) => new()
    {
        ["second_choice_saved"] = true,
        ["second_choice_intent_id"] = intent.Id.ToString("D"),
        ["second_choice_request_id"] = intent.RequestId.ToString("D"),
        ["second_choice_group_id"] = intent.SecondGroupId,
        ["second_choice_status"] = intent.Status
    };
}
