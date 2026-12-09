using System.Globalization;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс модифікації стану Web-записів С10: підтвердження, скасування, зміна групи (PATCH)
/// та пакетне очищення прострочених ключів ідемпотентності.
/// </summary>
public sealed class EnrollmentModificationService
{
    private readonly GroupRepository _groupRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ServiceOptions _options;
    private readonly OutboxRepository _outboxRepo;
    private readonly OperationRepository _operationRepo;

    public EnrollmentModificationService(
        GroupRepository groupRepo,
        EnrollmentRepository enrollmentRepo,
        IDbConnectionFactory connectionFactory,
        ServiceOptions options,
        OutboxRepository outboxRepo,
        OperationRepository operationRepo)
    {
        _groupRepo = groupRepo;
        _enrollmentRepo = enrollmentRepo;
        _connectionFactory = connectionFactory;
        _options = options;
        _outboxRepo = outboxRepo;
        _operationRepo = operationRepo;
    }

    public async Task<ServiceResult<WebEnrollmentResponseDto>> ConfirmEnrollmentAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            // Канонічний порядок блокувань: student -> discipline_group -> enrollment
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "student_not_found",
                    "Студента не знайдено",
                    $"Студент '{studentId}' відсутній у базі даних.");
            }

            var basicInfo = await _enrollmentRepo.GetEnrollmentBasicInfoAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (basicInfo == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            var group = await _groupRepo.GetGroupForUpdateAsync(basicInfo.Value.GroupId, conn, tx, cancellationToken);
            if (group == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу не знайдено",
                    $"Групу '{basicInfo.Value.GroupId}' не знайдено.");
            }

            var enrollment = await _enrollmentRepo.GetEnrollmentForUpdateAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (enrollment == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            if (enrollment.Status == "confirmed")
            {
                await tx.CommitAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Ok(enrollment);
            }

            if (enrollment.Status == "cancelled")
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_cancelled",
                    "Запис скасовано",
                    "Неможливо підтвердити скасований запис.");
            }

            if (await IsEnrollmentInRosterAsync(enrollmentId, conn, tx, cancellationToken))
            {
                if (enrollment.Status == "held")
                {
                    await _enrollmentRepo.ConfirmEnrollmentHeldAsync(enrollmentId, conn, tx, cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);

                var updatedFromRoster = await _enrollmentRepo.GetEnrollmentByIdAsync(enrollmentId, studentId, cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Ok(
                    updatedFromRoster ?? enrollment with { Status = "confirmed", Version = enrollment.Version + 1 });
            }

            if (await _operationRepo.HasActiveOperationForEnrollmentAsync(enrollmentId, conn, tx, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "registration_in_progress",
                    "Підтвердження заблоковане на час зовнішньої реєстрації",
                    "Для цього запису вже виконується асинхронна реєстрація у відомості деканату; до завершення операції резервування не може бути змінене або прострочене.");
            }

            if (enrollment.Status == "expired" || enrollment.ExpiresAt < DateTimeOffset.UtcNow)
            {
                await ExpireHeldInTxAsync(studentId, enrollment, conn, tx, cancellationToken);
                await tx.CommitAsync(cancellationToken);

                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_expired",
                    "Термін резервування сплив",
                    "Час утримання місця (held, 15 хв) завершився, запис перейшов у стан 'expired'.");
            }

            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "roster_registration_required",
                "Необхідна реєстрація у відомості деканату",
                "Підтвердження запису (held -> confirmed) дозволене лише після фіксації у відомості деканату (decanate_roster) через контур РПО (POST /v1/enrollments/{id}/registrations).");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<ServiceResult<WebEnrollmentResponseDto>> CancelEnrollmentAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            // Канонічний порядок блокувань: student -> discipline_group -> enrollment
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "student_not_found",
                    "Студента не знайдено",
                    $"Студент '{studentId}' відсутній у базі даних.");
            }

            var basicInfo = await _enrollmentRepo.GetEnrollmentBasicInfoAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (basicInfo == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            var group = await _groupRepo.GetGroupForUpdateAsync(basicInfo.Value.GroupId, conn, tx, cancellationToken);
            if (group == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу не знайдено",
                    $"Групу '{basicInfo.Value.GroupId}' не знайдено.");
            }

            var enrollment = await _enrollmentRepo.GetEnrollmentForUpdateAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (enrollment == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            if (enrollment.Status == "confirmed")
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_already_confirmed",
                    "Неможливо скасувати підтверджений запис",
                    "Підтверджений запис (confirmed) вже внесено до відомості деканату і він не підлягає скасуванню через студентський інтерфейс.");
            }

            if (await IsEnrollmentInRosterAsync(enrollmentId, conn, tx, cancellationToken))
            {
                await ForceConfirmHeldIfNeededAsync(enrollment, conn, tx, cancellationToken);
                await tx.CommitAsync(cancellationToken);

                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_already_confirmed",
                    "Неможливо скасувати підтверджений запис",
                    "Підтверджений запис (confirmed) вже внесено до відомості деканату і він не підлягає скасуванню через студентський інтерфейс.");
            }

            if (enrollment.Status == "cancelled")
            {
                await tx.CommitAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Ok(enrollment);
            }

            if (await _operationRepo.HasActiveOperationForEnrollmentAsync(enrollmentId, conn, tx, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "registration_in_progress",
                    "Скасування заблоковане на час зовнішньої реєстрації",
                    "Для цього запису вже виконується асинхронна реєстрація у відомості деканату; скасування заборонено до завершення операції.");
            }

            if (enrollment.Status == "expired" || enrollment.ExpiresAt < nowUtc)
            {
                await ExpireHeldInTxAsync(studentId, enrollment, conn, tx, cancellationToken);
                await tx.CommitAsync(cancellationToken);

                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_expired",
                    "Термін резервування сплив",
                    "Час утримання місця (held) завершився, запис перейшов у стан 'expired' і не підлягає скасуванню.");
            }

            int newVersion = enrollment.Version + 1;
            await _groupRepo.IncrementAvailableAsync(enrollment.GroupId, conn, tx, cancellationToken);
            await _enrollmentRepo.UpdateStudentStatsAsync(studentId, -1, -enrollment.Ects, conn, tx, cancellationToken);
            await _enrollmentRepo.CancelEnrollmentAsync(enrollmentId, newVersion, nowUtc, conn, tx, cancellationToken);

            await tx.CommitAsync(cancellationToken);

            var updated = await _enrollmentRepo.GetEnrollmentByIdAsync(enrollmentId, studentId, cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Ok(updated!);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<ServiceResult<WebEnrollmentResponseDto>> PatchEnrollmentGroupAsync(
        string studentId,
        Guid enrollmentId,
        PatchWebEnrollmentDto dto,
        string? ifMatchHeader = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dto.GroupId) || dto.GroupId.Trim().Length > 64 || dto.GroupId.Contains(' '))
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_group_id_format",
                "Некоректні дані запиту (Unprocessable Entity)",
                "Поле 'group_id' є обов'язковим, не може бути порожнім або містити пробіли.");
        }

        string newGroupId = dto.GroupId.Trim();
        var (expectedVersion, ifMatchError) = TryParseExpectedVersion(ifMatchHeader);
        if (ifMatchError != null)
        {
            return ifMatchError;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            var enrollment = await _enrollmentRepo.GetEnrollmentForUpdateAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (enrollment == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            if (expectedVersion.HasValue && enrollment.Version != expectedVersion.Value)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "version_conflict",
                    "Конфлікт версії запису (If-Match)",
                    $"Очікувалася версія v{expectedVersion.Value}, проте поточна версія запису — v{enrollment.Version}.");
            }

            if (string.Equals(enrollment.Status, "held", StringComparison.Ordinal))
            {
                if (await IsEnrollmentInRosterAsync(enrollmentId, conn, tx, cancellationToken))
                {
                    await ForceConfirmHeldIfNeededAsync(enrollment, conn, tx, cancellationToken);
                    await tx.CommitAsync(cancellationToken);

                    return ServiceResult<WebEnrollmentResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "enrollment_already_confirmed",
                        "Зміна групи неможлива",
                        "Запис уже внесено до відомості деканату (decanate_roster) і переведено у стан 'confirmed'; зміна групи заборонена.");
                }

                if (await _operationRepo.HasActiveOperationForEnrollmentAsync(enrollmentId, conn, tx, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<WebEnrollmentResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "registration_in_progress",
                        "Зміна групи заблокована на час зовнішньої реєстрації",
                        "Для цього запису вже виконується асинхронна реєстрація у відомості деканату; зміна групи заборонена до завершення операції.");
                }
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            if (string.Equals(enrollment.Status, "expired", StringComparison.Ordinal)
                || (string.Equals(enrollment.Status, "held", StringComparison.Ordinal) && enrollment.ExpiresAt < nowUtc))
            {
                if (string.Equals(enrollment.Status, "held", StringComparison.Ordinal))
                {
                    await ExpireHeldInTxAsync(studentId, enrollment, conn, tx, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                }
                else
                {
                    await tx.RollbackAsync(cancellationToken);
                }

                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_expired",
                    "Термін резервування сплив",
                    "Час утримання місця (held) завершився, запис перейшов у стан 'expired'; зміна групи неможлива.");
            }

            if (!string.Equals(enrollment.Status, "held", StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_not_held",
                    "Зміна групи неможлива",
                    $"Змінити групу дозволено лише для запису у стані 'held' (поточний стан: '{enrollment.Status}').");
            }

            if (string.Equals(enrollment.GroupId, newGroupId, StringComparison.Ordinal))
            {
                await tx.CommitAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Ok(enrollment);
            }

            // Блокуємо обидві групи в детермінованому алфавітному порядку для уникнення deadlock
            var (oldGroupWithDisc, newGroupWithDisc) = await LockOrderedGroupsForSwitchAsync(
                enrollment.GroupId, newGroupId, conn, tx, cancellationToken);

            if (!newGroupWithDisc.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{newGroupId}' не існує.");
            }

            var newGroup = newGroupWithDisc.Value.Group;
            decimal oldEcts = oldGroupWithDisc?.DisciplineEcts ?? enrollment.Ects;
            decimal ectsDelta = newGroupWithDisc.Value.DisciplineEcts - oldEcts;

            var switchPolicyError = await ValidateTargetGroupSwitchAsync(
                student, enrollment, newGroup, ectsDelta, nowUtc, conn, tx, cancellationToken);
            if (switchPolicyError != null)
            {
                return switchPolicyError;
            }

            int? remainingNewGroup = await _groupRepo.DecrementAvailableReturningRemainingAsync(
                newGroupId, conn, tx, cancellationToken);
            if (!remainingNewGroup.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "group_full",
                    "У групі немає вільних місць",
                    $"У навчальній групі '{newGroup.Id}' вичерпано доступні місця.");
            }

            await _groupRepo.IncrementAvailableAsync(enrollment.GroupId, conn, tx, cancellationToken);
            if (ectsDelta != 0m)
            {
                await _enrollmentRepo.UpdateStudentStatsAsync(studentId, 0, ectsDelta, conn, tx, cancellationToken);
            }

            await _enrollmentRepo.UpdateEnrollmentGroupAsync(
                enrollmentId, newGroupId, newGroup.DisciplineId, enrollment.Version + 1, conn, tx, cancellationToken);

            if (remainingNewGroup.Value == 0)
            {
                await _outboxRepo.InsertEventAsync(
                    Guid.NewGuid(),
                    "group.full",
                    "group",
                    newGroupId,
                    1,
                    nowUtc,
                    new
                    {
                        group_id = newGroupId,
                        discipline_id = newGroup.DisciplineId,
                        seats = newGroup.Seats,
                        available = 0,
                        triggered_by_enrollment_id = enrollmentId.ToString("D")
                    },
                    conn,
                    tx,
                    cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);

            var updated = await _enrollmentRepo.GetEnrollmentByIdAsync(enrollmentId, studentId, cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Ok(updated!);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public Task<int> CleanupExpiredIdempotencyKeysAsync(
        int? batchSize = null,
        CancellationToken cancellationToken = default)
    {
        int effectiveBatch = batchSize.HasValue && batchSize.Value > 0
            ? batchSize.Value
            : Math.Max(1, _options.IdempotencyCleanupBatchSize);
        return _enrollmentRepo.CleanupExpiredIdempotencyKeysBatchAsync(effectiveBatch, cancellationToken);
    }

    private static (int? ExpectedVersion, ServiceResult<WebEnrollmentResponseDto>? Error) TryParseExpectedVersion(string? ifMatchHeader)
    {
        if (string.IsNullOrWhiteSpace(ifMatchHeader))
        {
            return (null, null);
        }

        string normalized = ifMatchHeader.Trim().Trim('"');
        if (normalized.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[2..].Trim().Trim('"');
        }
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[1..];
        }

        if (!int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedVer) || parsedVer < 1)
        {
            return (null, ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_if_match_header",
                "Некоректний заголовок If-Match",
                "Заголовок If-Match має містити очікувану версію запису (наприклад, \"v1\")."));
        }

        return (parsedVer, null);
    }

    private static async Task<bool> IsEnrollmentInRosterAsync(
        Guid enrollmentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", conn, tx);
        cmd.Parameters.AddWithValue("eid", enrollmentId);
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken) ?? 0L) > 0;
    }

    private static async Task ForceConfirmHeldIfNeededAsync(
        WebEnrollmentResponseDto enrollment,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(enrollment.Status, "held", StringComparison.Ordinal))
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET status = 'confirmed',
                version = @version
            WHERE id = @id AND status = 'held';", conn, tx);
        cmd.Parameters.AddWithValue("id", Guid.Parse(enrollment.Id));
        cmd.Parameters.AddWithValue("version", enrollment.Version + 1);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ExpireHeldInTxAsync(
        string studentId,
        WebEnrollmentResponseDto enrollment,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (string.Equals(enrollment.Status, "expired", StringComparison.Ordinal))
        {
            return;
        }

        await using var expCmd = new NpgsqlCommand(
            "UPDATE enrollment SET status = 'expired', version = version + 1 WHERE id = @id AND status = 'held';", conn, tx);
        expCmd.Parameters.AddWithValue("id", Guid.Parse(enrollment.Id));
        int expRows = await expCmd.ExecuteNonQueryAsync(cancellationToken);
        if (expRows > 0)
        {
            await _groupRepo.IncrementAvailableAsync(enrollment.GroupId, conn, tx, cancellationToken);
            await _enrollmentRepo.UpdateStudentStatsAsync(studentId, -1, -enrollment.Ects, conn, tx, cancellationToken);
        }
    }

    private async Task<((DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? OldGroup, (DisciplineGroupEntity Group, string DisciplineTitle, decimal DisciplineEcts)? NewGroup)> LockOrderedGroupsForSwitchAsync(
        string oldGroupId,
        string newGroupId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        string firstGroupId = string.CompareOrdinal(oldGroupId, newGroupId) < 0 ? oldGroupId : newGroupId;
        string secondGroupId = string.CompareOrdinal(oldGroupId, newGroupId) < 0 ? newGroupId : oldGroupId;

        var firstGrp = await _groupRepo.GetGroupWithDisciplineForUpdateAsync(firstGroupId, conn, tx, cancellationToken);
        var secondGrp = firstGroupId == secondGroupId
            ? firstGrp
            : await _groupRepo.GetGroupWithDisciplineForUpdateAsync(secondGroupId, conn, tx, cancellationToken);

        return (firstGroupId == oldGroupId ? firstGrp : secondGrp, firstGroupId == newGroupId ? firstGrp : secondGrp);
    }

    private async Task<ServiceResult<WebEnrollmentResponseDto>?> ValidateTargetGroupSwitchAsync(
        StudentEntity student,
        WebEnrollmentResponseDto enrollment,
        DisciplineGroupEntity newGroup,
        decimal ectsDelta,
        DateTimeOffset nowUtc,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        if (newGroup.Closed)
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "group_closed",
                "Запис до групи закрито",
                $"Навчальна група '{newGroup.Id}' закрита працівником деканату.");
        }

        if (!EnrollmentDomainRules.IsWithinEnrollmentWindow(nowUtc, newGroup.OpensAt, newGroup.ClosesAt))
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "window_not_active",
                "Поза межами вікна запису",
                $"Вікно запису для групи '{newGroup.Id}' не є активним.");
        }

        if (newGroup.Available <= 0)
        {
            await tx.RollbackAsync(cancellationToken);
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "group_full",
                "У групі немає вільних місць",
                $"У навчальній групі '{newGroup.Id}' вичерпано доступні місця.");
        }

        if (!string.Equals(enrollment.DisciplineId, newGroup.DisciplineId, StringComparison.Ordinal))
        {
            bool alreadyEnrolledNewDisc = await _enrollmentRepo.HasActiveEnrollmentForDisciplineAsync(
                student.Id, newGroup.DisciplineId, conn, tx, cancellationToken);
            if (alreadyEnrolledNewDisc)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "duplicate_discipline_enrollment",
                    "Повторний запис на дисципліну",
                    $"Студент уже має активний запис на дисципліну '{newGroup.DisciplineId}'.");
            }

            if (student.ActiveEcts + ectsDelta > EnrollmentDomainRules.MaxSemesterEcts)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<WebEnrollmentResponseDto>.Failure(
                    StatusCodes.Status422UnprocessableEntity,
                    "ects_limit_exceeded",
                    "Перевищено ліміт кредитів ЄКТС",
                    $"Перехід на дисципліну '{newGroup.DisciplineId}' перевищить ліміт {EnrollmentDomainRules.MaxSemesterEcts} ЄКТС.");
            }
        }

        return null;
    }
}
