using System.Security.Cryptography;
using System.Text;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс явного керування наміром другого вибору (Web ЛР6 О6.1).
/// Приймає й зберігає побажання другого вибору без резервування місця у другій групі та без подвоєння K/ECTS;
/// фактичне призначення виконується виключно координатором РПО після закриття запису.
/// </summary>
public sealed class SecondChoiceService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly SecondChoiceRepository _secondChoiceRepo;
    private readonly GroupRepository _groupRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly ServiceOptions _options;

    public SecondChoiceService(
        IDbConnectionFactory connectionFactory,
        SecondChoiceRepository secondChoiceRepo,
        GroupRepository groupRepo,
        EnrollmentRepository enrollmentRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _secondChoiceRepo = secondChoiceRepo;
        _groupRepo = groupRepo;
        _enrollmentRepo = enrollmentRepo;
        _options = options;
    }

    public async Task<ServiceResult<SecondChoiceIntentResponseDto>> CreateIntentAsync(
        AuthenticatedWebUser webUser,
        CreateSecondChoiceRequestDto dto,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (!_options.SecondChoiceEnabled)
        {
            return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "second_choice_disabled",
                "Функціональність другого вибору вимкнена",
                "Другий вибір вимкнено прапорцем SECOND_CHOICE_ENABLED=false.");
        }

        string studentId = webUser.StudentId ?? string.Empty;
        string primaryGroupId = dto.PrimaryGroupId?.Trim() ?? string.Empty;
        string secondGroupId = dto.SecondChoiceGroupId?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(primaryGroupId) || string.IsNullOrWhiteSpace(secondGroupId)
            || primaryGroupId.Contains(' ') || secondGroupId.Contains(' ')
            || primaryGroupId.Length > 64 || secondGroupId.Length > 64)
        {
            return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_second_choice_request",
                "Некоректні дані другого вибору",
                "Поля primary_group_id та second_choice_group_id є обов'язковими й не можуть містити пробіли.");
        }

        Guid? primaryEnrollmentId = null;
        if (!string.IsNullOrWhiteSpace(dto.PrimaryEnrollmentId))
        {
            if (!Guid.TryParse(dto.PrimaryEnrollmentId.Trim(), out Guid parsedEid))
            {
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status422UnprocessableEntity,
                    "invalid_primary_enrollment_id",
                    "Некоректний ідентифікатор primary_enrollment_id",
                    "Поле primary_enrollment_id має бути валідним UUID.");
            }
            primaryEnrollmentId = parsedEid;
        }

        string payloadHash = ComputeHash(studentId, primaryGroupId, secondGroupId, primaryEnrollmentId);

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await _secondChoiceRepo.GetByIdempotencyKeyAsync(studentId, idempotencyKey, conn, null, cancellationToken);
            if (existing != null)
            {
                if (!string.Equals(existing.RequestPayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                        StatusCodes.Status422UnprocessableEntity,
                        "idempotency_key_payload_mismatch",
                        "Невідповідність корисного навантаження ключа ідемпотентності",
                        "Ключ Idempotency-Key вже використано з іншими параметрами другого вибору.");
                }
                return ServiceResult<SecondChoiceIntentResponseDto>.Ok(existing.ToDto(_options.InstanceId));
            }
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var existingInTx = await _secondChoiceRepo.GetByIdempotencyKeyAsync(studentId, idempotencyKey, conn, tx, cancellationToken);
                if (existingInTx != null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    if (!string.Equals(existingInTx.RequestPayloadHash, payloadHash, StringComparison.Ordinal))
                    {
                        return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                            StatusCodes.Status422UnprocessableEntity,
                            "idempotency_key_payload_mismatch",
                            "Невідповідність корисного навантаження ключа ідемпотентності",
                            "Ключ Idempotency-Key вже використано з іншими параметрами другого вибору.");
                    }
                    return ServiceResult<SecondChoiceIntentResponseDto>.Ok(existingInTx.ToDto(_options.InstanceId));
                }
            }

            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "student_not_found",
                    "Студента не знайдено",
                    $"Студент '{studentId}' відсутній.");
            }

            var primaryGroup = await _groupRepo.GetGroupWithDisciplineAsync(primaryGroupId, conn, tx, forUpdate: false, cancellationToken);
            if (!primaryGroup.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу першого вибору не знайдено",
                    $"Групу '{primaryGroupId}' не знайдено.");
            }

            var secondGroup = await _groupRepo.GetGroupWithDisciplineAsync(secondGroupId, conn, tx, forUpdate: false, cancellationToken);
            if (!secondGroup.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "second_choice_group_not_found",
                    "Групу другого вибору не знайдено",
                    $"Групу другого вибору '{secondGroupId}' не знайдено.");
            }

            if (string.Equals(primaryGroup.Value.Group.DisciplineId, secondGroup.Value.Group.DisciplineId, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status422UnprocessableEntity,
                    "second_choice_same_discipline",
                    "Другий вибір має бути іншою дисципліною",
                    "Групи першого та другого вибору повинні належати різним дисциплінам.");
            }

            if (await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(studentId, secondGroup.Value.Group.DisciplineId, conn, tx, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "duplicate_discipline_enrollment",
                    "Дисципліна другого вибору вже активна",
                    $"Студент уже має запис на дисципліну '{secondGroup.Value.Group.DisciplineId}'.");
            }

            string initialStatus = "pending";
            if (primaryEnrollmentId.HasValue)
            {
                var primEnr = await _enrollmentRepo.GetEnrollmentByIdAsync(primaryEnrollmentId.Value, studentId, cancellationToken);
                if (primEnr == null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                        StatusCodes.Status404NotFound,
                        "enrollment_not_found",
                        "Запис першого вибору не знайдено",
                        $"Запис '{primaryEnrollmentId.Value}' не знайдено.");
                }

                if (string.Equals(primEnr.Status, "confirmed", StringComparison.Ordinal))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "primary_choice_already_confirmed",
                        "Перший вибір уже підтверджено",
                        "Призначення другого вибору не потрібне, оскільки перший вибір вже підтверджено.");
                }

                if (string.Equals(primEnr.Status, "held", StringComparison.Ordinal))
                {
                    initialStatus = "standby_primary_held";
                }
            }
            else if (await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(studentId, primaryGroup.Value.Group.DisciplineId, conn, tx, cancellationToken))
            {
                initialStatus = "standby_primary_held";
            }

            Guid id = Guid.NewGuid();
            Guid requestId = Guid.NewGuid();
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

            await _secondChoiceRepo.InsertIntentAsync(
                id,
                requestId,
                webUser.UserId,
                studentId,
                primaryGroupId,
                primaryGroup.Value.Group.DisciplineId,
                primaryEnrollmentId,
                null,
                secondGroupId,
                secondGroup.Value.Group.DisciplineId,
                initialStatus,
                idempotencyKey,
                payloadHash,
                nowUtc,
                conn,
                tx,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);

            var created = new SecondChoiceIntentRecord(
                id,
                requestId,
                webUser.UserId,
                studentId,
                primaryGroupId,
                primaryGroup.Value.Group.DisciplineId,
                primaryEnrollmentId,
                null,
                secondGroupId,
                secondGroup.Value.Group.DisciplineId,
                initialStatus,
                idempotencyKey,
                payloadHash,
                null,
                null,
                null,
                null,
                nowUtc,
                nowUtc);

            return ServiceResult<SecondChoiceIntentResponseDto>.Ok(created.ToDto(_options.InstanceId));
        }
        catch (PostgresException pex) when (pex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var existing = await _secondChoiceRepo.GetByIdempotencyKeyAsync(studentId, idempotencyKey, conn, null, cancellationToken);
                if (existing != null)
                {
                    return ServiceResult<SecondChoiceIntentResponseDto>.Ok(existing.ToDto(_options.InstanceId));
                }
            }

            return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "duplicate_second_choice",
                "Намір другого вибору вже існує",
                "Активний намір другого вибору для цієї дисципліни вже збережено.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<ServiceResult<SecondChoiceIntentResponseDto>> CancelIntentAsync(
        AuthenticatedWebUser webUser,
        Guid intentId,
        CancellationToken cancellationToken = default)
    {
        string studentId = webUser.StudentId ?? string.Empty;
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var intent = await _secondChoiceRepo.CancelIntentAsync(intentId, studentId, DateTimeOffset.UtcNow, conn, tx, cancellationToken);
        if (intent == null)
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "second_choice_not_found",
                "Намір другого вибору не знайдено",
                $"Намір '{intentId}' не знайдено.");
        }

        if (intent.Status != "cancelled")
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<SecondChoiceIntentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "second_choice_cannot_cancel",
                "Неможливо скасувати намір другого вибору",
                $"Намір перебуває у фінальному стані '{intent.Status}'.");
        }

        await tx.CommitAsync(cancellationToken);
        return ServiceResult<SecondChoiceIntentResponseDto>.Ok(intent.ToDto(_options.InstanceId));
    }

    private static string ComputeHash(string studentId, string primaryGroupId, string secondGroupId, Guid? primaryEnrollmentId)
    {
        string raw = $"sc-v1|{studentId}|{primaryGroupId}|{secondGroupId}|{primaryEnrollmentId?.ToString("D") ?? ""}";
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }
}
