using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс запуску й перевірки стану асинхронної операції реєстрації у відомості деканату (Web О4.1–О4.3).
/// Атомарно створює operation, пов'язаний запис enrollment_requests (kafka_outbox) та подію outbox_events
/// без прямого відправлення в Kafka з HTTP-обробника.
/// </summary>
public sealed class RegistrationOperationService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly EnrollmentRequestRepository _requestRepo;
    private readonly GroupRepository _groupRepo;
    private readonly OperationRepository _operationRepo;
    private readonly OutboxRepository _outboxRepo;
    private readonly ServiceOptions _options;

    public RegistrationOperationService(
        IDbConnectionFactory connectionFactory,
        EnrollmentRepository enrollmentRepo,
        EnrollmentRequestRepository requestRepo,
        GroupRepository groupRepo,
        OperationRepository operationRepo,
        OutboxRepository outboxRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _enrollmentRepo = enrollmentRepo;
        _requestRepo = requestRepo;
        _groupRepo = groupRepo;
        _operationRepo = operationRepo;
        _outboxRepo = outboxRepo;
        _options = options;
    }

    public async Task<ServiceResult<OperationResponseDto>> StartRegistrationAsync(
        AuthenticatedWebUser webUser,
        Guid enrollmentId,
        string? idempotencyKey,
        string? canonicalBodyJson,
        CancellationToken cancellationToken = default,
        Guid? testOverrideOperationId = null)
    {
        string studentId = webUser.StudentId ?? string.Empty;
        string payloadHash = ComputePayloadHash(webUser.UserId, enrollmentId, canonicalBodyJson);

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);

        // Швидка перевірка ідемпотентності до транзакції
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await _operationRepo.GetByIdempotencyKeyAsync(idempotencyKey, conn, null, cancellationToken);
            if (existing != null)
            {
                return ValidateExistingIdempotencyRecord(existing, webUser.UserId, enrollmentId, payloadHash, idempotencyKey);
            }
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                bool locked = await AcquireOperationKeyLockAsync(idempotencyKey, conn, tx, cancellationToken);
                if (!locked)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<OperationResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "idempotency_key_in_progress",
                        "Операція за цим ключем ідемпотентності вже створюється",
                        "Паралельний запит із вказаним Idempotency-Key наразі виконується. Повторіть спробу.");
                }

                var existingInTx = await _operationRepo.GetByIdempotencyKeyAsync(idempotencyKey, conn, tx, cancellationToken);
                if (existingInTx != null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ValidateExistingIdempotencyRecord(existingInTx, webUser.UserId, enrollmentId, payloadHash, idempotencyKey);
                }
            }

            // Канонічний порядок блокувань: student -> discipline_group -> enrollment
            var student = await _enrollmentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);
            if (student == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            var basicInfo = await _enrollmentRepo.GetEnrollmentBasicInfoAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (basicInfo == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            var group = await _groupRepo.GetGroupForUpdateAsync(basicInfo.Value.GroupId, conn, tx, cancellationToken);
            if (group == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "group_not_found",
                    "Групу не знайдено",
                    $"Групу '{basicInfo.Value.GroupId}' не знайдено.");
            }

            var enrollment = await _enrollmentRepo.GetEnrollmentForUpdateAsync(enrollmentId, studentId, conn, tx, cancellationToken);
            if (enrollment == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status404NotFound,
                    "enrollment_not_found",
                    "Запис не знайдено",
                    $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
            }

            if (await _operationRepo.HasActiveOperationForEnrollmentAsync(enrollmentId, conn, tx, cancellationToken) ||
                await _requestRepo.HasActiveDpcQueueRequestForEnrollmentAsync(enrollmentId, conn, tx, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "active_registration_in_progress",
                    "Активна реєстрація вже виконується",
                    "Для цього резервування вже існує незавершена операція реєстрації (у черзі РПО або Kafka).");
            }

            // Перевіряємо наявність запису у decanate_roster (запобігаємо дублюванню підтвердження)
            await using (var rosterCheck = new NpgsqlCommand(
                "SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", conn, tx))
            {
                rosterCheck.Parameters.AddWithValue("eid", enrollmentId);
                long inRoster = (long)(await rosterCheck.ExecuteScalarAsync(cancellationToken) ?? 0L);
                if (inRoster > 0)
                {
                    if (enrollment.Status == "held")
                    {
                        await using var confirmCmd = new NpgsqlCommand(
                            "UPDATE enrollment SET status = 'confirmed', version = version + 1 WHERE id = @id;", conn, tx);
                        confirmCmd.Parameters.AddWithValue("id", enrollmentId);
                        await confirmCmd.ExecuteNonQueryAsync(cancellationToken);
                        await tx.CommitAsync(cancellationToken);
                    }
                    else
                    {
                        await tx.RollbackAsync(cancellationToken);
                    }

                    return ServiceResult<OperationResponseDto>.Failure(
                        StatusCodes.Status409Conflict,
                        "enrollment_already_confirmed",
                        "Запис уже підтверджено у відомості",
                        "Запис уже внесено до відомості деканату (decanate_roster).");
                }
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            if (enrollment.Status == "expired" || (enrollment.Status == "held" && enrollment.ExpiresAt < nowUtc))
            {
                if (enrollment.Status == "held")
                {
                    await using var expCmd = new NpgsqlCommand(
                        "UPDATE enrollment SET status = 'expired', version = version + 1 WHERE id = @id;", conn, tx);
                    expCmd.Parameters.AddWithValue("id", enrollmentId);
                    await expCmd.ExecuteNonQueryAsync(cancellationToken);
                    await _groupRepo.IncrementAvailableAsync(enrollment.GroupId, conn, tx, cancellationToken);
                    await _enrollmentRepo.UpdateStudentStatsAsync(studentId, -1, -enrollment.Ects, conn, tx, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                }
                else
                {
                    await tx.RollbackAsync(cancellationToken);
                }

                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_expired",
                    "Термін резервування сплив",
                    "Час утримання місця (held) завершився; запис перейшов у стан 'expired'.");
            }

            if (enrollment.Status != "held")
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "enrollment_not_held",
                    "Запис не перебуває у стані held",
                    $"Неможливо зареєструвати у відомості запис зі статусом '{enrollment.Status}'. Очікується 'held'.");
            }

            if (group.Closed)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<OperationResponseDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "group_closed",
                    "Запис до групи закрито",
                    $"Групу '{group.Id}' закрито працівником деканату.");
            }

            Guid operationId = (_options.AllowTestOverrides && testOverrideOperationId.HasValue)
                ? testOverrideOperationId.Value
                : Guid.NewGuid();
            Guid eventId = Guid.NewGuid();

            await _requestRepo.InsertLinkedOutboxRequestAsync(
                operationId,
                studentId,
                enrollment.GroupId,
                enrollmentId,
                nowUtc,
                conn,
                tx,
                cancellationToken);

            await _operationRepo.InsertPendingOperationAsync(
                operationId,
                webUser.UserId,
                studentId,
                enrollmentId,
                operationId,
                idempotencyKey,
                payloadHash,
                nowUtc,
                conn,
                tx,
                cancellationToken);

            await _outboxRepo.InsertEventAsync(
                eventId,
                "registration.requested",
                "enrollment",
                enrollmentId.ToString("D"),
                enrollment.Version,
                nowUtc,
                new
                {
                    operation_id = operationId.ToString("D"),
                    request_id = operationId.ToString("D"),
                    enrollment_id = enrollmentId.ToString("D"),
                    user_id = webUser.UserId,
                    student_id = studentId,
                    group_id = enrollment.GroupId,
                    discipline_id = enrollment.DisciplineId,
                    ects = enrollment.Ects
                },
                conn,
                tx,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);

            var dto = new OperationResponseDto(
                operationId.ToString("D"),
                "enrollment.registration",
                "pending",
                1,
                enrollmentId.ToString("D"),
                operationId.ToString("D"),
                studentId,
                enrollment.GroupId,
                null,
                null,
                null,
                nowUtc,
                nowUtc,
                null,
                null);

            return ServiceResult<OperationResponseDto>.Ok(dto);
        }
        catch (PostgresException pex) when (pex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var existingAfterRace = await _operationRepo.GetByIdempotencyKeyAsync(idempotencyKey, conn, null, cancellationToken);
                if (existingAfterRace != null)
                {
                    return ValidateExistingIdempotencyRecord(existingAfterRace, webUser.UserId, enrollmentId, payloadHash, idempotencyKey);
                }
            }

            return ServiceResult<OperationResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "active_registration_in_progress",
                "Активна реєстрація вже виконується",
                "Для цього резервування вже запущено іншу операцію реєстрації.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<ServiceResult<OperationResponseDto>> GetOperationForOwnerAsync(
        AuthenticatedWebUser webUser,
        string operationIdRaw,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(operationIdRaw, out Guid operationId))
        {
            return ServiceResult<OperationResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "operation_not_found",
                "Операцію не знайдено",
                $"Операцію '{operationIdRaw}' не знайдено або вона належить іншому користувачу.");
        }

        var record = await _operationRepo.GetByIdForOwnerAsync(operationId, webUser.UserId, cancellationToken);
        if (record == null)
        {
            return ServiceResult<OperationResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "operation_not_found",
                "Операцію не знайдено",
                $"Операцію '{operationId:D}' не знайдено або вона належить іншому користувачу.");
        }

        return ServiceResult<OperationResponseDto>.Ok(record.ToDto());
    }

    private static ServiceResult<OperationResponseDto> ValidateExistingIdempotencyRecord(
        OperationRecord existing,
        string userId,
        Guid enrollmentId,
        string payloadHash,
        string idempotencyKey)
    {
        if (!string.Equals(existing.UserId, userId, StringComparison.Ordinal))
        {
            return ServiceResult<OperationResponseDto>.Failure(
                StatusCodes.Status409Conflict,
                "idempotency_conflict",
                "Конфлікт даних ідемпотентного запиту",
                $"Ідемпотентний ключ '{idempotencyKey}' вже використано іншим користувачем.");
        }

        if (existing.EnrollmentId != enrollmentId ||
            (!string.IsNullOrWhiteSpace(existing.RequestPayloadHash) &&
             !string.Equals(existing.RequestPayloadHash, payloadHash, StringComparison.Ordinal)))
        {
            return ServiceResult<OperationResponseDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "idempotency_key_payload_mismatch",
                "Невідповідність параметрів ключа ідемпотентності",
                $"Ключ '{idempotencyKey}' вже використано для іншої операції або з іншими параметрами.");
        }

        return ServiceResult<OperationResponseDto>.Ok(existing.ToDto());
    }

    private static string ComputePayloadHash(string userId, Guid enrollmentId, string? canonicalBodyJson)
    {
        string raw = $"{userId}:{enrollmentId:D}:{canonicalBodyJson ?? string.Empty}";
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static async Task<bool> AcquireOperationKeyLockAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(202641, hashtext(@key));", conn, tx);
            cmd.Parameters.AddWithValue("key", idempotencyKey);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is true)
            {
                return true;
            }

            if (sw.ElapsedMilliseconds >= 1500)
            {
                return false;
            }

            await Task.Delay(20, cancellationToken);
        }
    }
}
