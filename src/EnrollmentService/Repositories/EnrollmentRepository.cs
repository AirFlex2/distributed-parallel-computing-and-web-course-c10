using EnrollmentService.Domain;
using EnrollmentService.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EnrollmentService.Repositories;

/// <summary>
/// Репозиторій CRUD-операцій, курсорної пагінації та перевірок активних записів таблиці `enrollment`,
/// із сумісним делегуванням до сфокусованих репозиторіїв студентів, ідемпотентності та прострочення.
/// </summary>
public sealed class EnrollmentRepository
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ServiceOptions _options;
    private readonly StudentRepository _studentRepo;
    private readonly WebIdempotencyRepository _idempotencyRepo;
    private readonly EnrollmentExpirationRepository _expirationRepo;

    [ActivatorUtilitiesConstructor]
    public EnrollmentRepository(
        IDbConnectionFactory connectionFactory,
        ServiceOptions options,
        StudentRepository studentRepo,
        WebIdempotencyRepository idempotencyRepo,
        EnrollmentExpirationRepository expirationRepo)
    {
        _connectionFactory = connectionFactory;
        _options = options;
        _studentRepo = studentRepo;
        _idempotencyRepo = idempotencyRepo;
        _expirationRepo = expirationRepo;
    }

    public EnrollmentRepository(IDbConnectionFactory connectionFactory, ServiceOptions options)
        : this(
            connectionFactory,
            options,
            new StudentRepository(connectionFactory),
            new WebIdempotencyRepository(connectionFactory, options),
            new EnrollmentExpirationRepository(connectionFactory))
    {
    }

    public Task<IReadOnlyList<StudentEntity>> GetStudentsAsync(CancellationToken cancellationToken = default)
        => _studentRepo.GetStudentsAsync(cancellationToken);

    public Task<StudentEntity?> GetStudentByIdAsync(string studentId, CancellationToken cancellationToken = default)
        => _studentRepo.GetStudentByIdAsync(studentId, cancellationToken);

    public Task<StudentEntity?> GetStudentForUpdateAsync(
        string studentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
        => _studentRepo.GetStudentForUpdateAsync(studentId, conn, tx, cancellationToken);

    public Task UpdateStudentStatsAsync(
        string studentId,
        int countDelta,
        decimal ectsDelta,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
        => _studentRepo.UpdateStudentStatsAsync(studentId, countDelta, ectsDelta, conn, tx, cancellationToken);

    public Task<List<(Guid EnrollmentId, Guid RequestId)>> GetPendingRosterConfirmationsAsync(
        CancellationToken cancellationToken = default)
        => _expirationRepo.GetPendingRosterConfirmationsAsync(cancellationToken);

    public Task<int> ExpireStaleHeldEnrollmentsAsync(CancellationToken cancellationToken = default)
        => _expirationRepo.ExpireStaleHeldEnrollmentsAsync(cancellationToken);

    public Task<bool> TryAcquireIdempotencyKeyLockAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int maxWaitMs = 150,
        CancellationToken cancellationToken = default)
        => _idempotencyRepo.TryAcquireIdempotencyKeyLockAsync(idempotencyKey, conn, tx, maxWaitMs, cancellationToken);

    public Task<WebIdempotencyRecord?> GetIdempotencyRecordByKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
        => _idempotencyRepo.GetIdempotencyRecordByKeyAsync(idempotencyKey, conn, tx, cancellationToken);

    public Task<(WebEnrollmentResponseDto Enrollment, string? RequestPayloadHash, string StudentId)?> GetEnrollmentByIdempotencyKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
        => _idempotencyRepo.GetEnrollmentByIdempotencyKeyAsync(idempotencyKey, conn, tx, cancellationToken);

    public Task ClearExpiredIdempotencyKeyOnEnrollmentAsync(
        Guid enrollmentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
        => _idempotencyRepo.ClearExpiredIdempotencyKeyOnEnrollmentAsync(enrollmentId, conn, tx, cancellationToken);

    public Task<int> CleanupExpiredIdempotencyKeysBatchAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default)
        => _idempotencyRepo.CleanupExpiredIdempotencyKeysBatchAsync(batchSize, cancellationToken);

    public async Task<bool> HasActiveEnrollmentForDisciplineAsync(
        string studentId,
        string disciplineId,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT EXISTS(
                SELECT 1
                FROM enrollment
                WHERE student_id = @studentId
                  AND discipline_id = @disciplineId
                  AND status IN ('held', 'confirmed')
                UNION ALL
                SELECT 1
                FROM decanate_roster
                WHERE student_id = @studentId
                  AND discipline_id = @disciplineId
            );", conn, tx);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("disciplineId", disciplineId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    public async Task<(string GroupId, decimal Ects, string Status, DateTimeOffset ExpiresAt)?> GetEnrollmentBasicInfoAsync(
        Guid id,
        string studentId,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT e.group_id, d.ects, e.status, e.expires_at
            FROM enrollment e
            JOIN discipline d ON d.id = e.discipline_id
            WHERE e.id = @id AND e.student_id = @studentId;", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (
            reader.GetString(0),
            reader.GetDecimal(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3));
    }

    public async Task<IReadOnlyList<WebEnrollmentResponseDto>> GetStudentEnrollmentsCursorAsync(
        string studentId,
        int limit,
        DateTimeOffset? cursorCreatedAt,
        Guid? cursorId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        bool hasCursor = cursorCreatedAt.HasValue && cursorId.HasValue;

        string sql = hasCursor
            ? @"
                SELECT e.id, e.student_id, e.group_id, e.discipline_id, d.title, d.ects,
                       e.status, e.version, e.created_at, e.expires_at, g.university_tz
                FROM enrollment e
                JOIN discipline d ON d.id = e.discipline_id
                JOIN discipline_group g ON g.id = e.group_id
                WHERE e.student_id = @studentId
                  AND (e.created_at < @cursorCreatedAt OR (e.created_at = @cursorCreatedAt AND e.id < @cursorId))
                ORDER BY e.created_at DESC, e.id DESC
                LIMIT @fetchLimit;"
            : @"
                SELECT e.id, e.student_id, e.group_id, e.discipline_id, d.title, d.ects,
                       e.status, e.version, e.created_at, e.expires_at, g.university_tz
                FROM enrollment e
                JOIN discipline d ON d.id = e.discipline_id
                JOIN discipline_group g ON g.id = e.group_id
                WHERE e.student_id = @studentId
                ORDER BY e.created_at DESC, e.id DESC
                LIMIT @fetchLimit;";

        var items = new List<WebEnrollmentResponseDto>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("fetchLimit", limit + 1);
        if (hasCursor)
        {
            cmd.Parameters.AddWithValue("cursorCreatedAt", cursorCreatedAt!.Value);
            cmd.Parameters.AddWithValue("cursorId", cursorId!.Value);
        }

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(EnrollmentRowMapper.MapEnrollment(reader, _options.InstanceId));
        }

        return items;
    }

    public async Task<WebEnrollmentResponseDto?> GetEnrollmentByIdAsync(
        Guid id,
        string studentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT e.id, e.student_id, e.group_id, e.discipline_id, d.title, d.ects,
                   e.status, e.version, e.created_at, e.expires_at, g.university_tz
            FROM enrollment e
            JOIN discipline d ON d.id = e.discipline_id
            JOIN discipline_group g ON g.id = e.group_id
            WHERE e.id = @id AND e.student_id = @studentId;", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? EnrollmentRowMapper.MapEnrollment(reader, _options.InstanceId)
            : null;
    }

    public async Task<WebEnrollmentResponseDto?> GetEnrollmentForUpdateAsync(
        Guid id,
        string studentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT e.id, e.student_id, e.group_id, e.discipline_id, d.title, d.ects,
                   e.status, e.version, e.created_at, e.expires_at, g.university_tz
            FROM enrollment e
            JOIN discipline d ON d.id = e.discipline_id
            JOIN discipline_group g ON g.id = e.group_id
            WHERE e.id = @id AND e.student_id = @studentId
            FOR UPDATE OF e;", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? EnrollmentRowMapper.MapEnrollment(reader, _options.InstanceId)
            : null;
    }

    public async Task CreateEnrollmentAsync(
        Guid id,
        string studentId,
        string groupId,
        string disciplineId,
        string status,
        int version,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        string? idempotencyKey,
        string? requestPayloadHash,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default,
        string idempotencyOperation = EnrollmentDomainRules.CreateEnrollmentOperation,
        string idempotencyState = "completed",
        int idempotencyResponseStatus = 201,
        string? idempotencyResponseBody = null,
        string? idempotencyResponseLocation = null,
        DateTimeOffset? idempotencyExpiresAt = null)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO enrollment (
                id, student_id, group_id, discipline_id, status, version, created_at, expires_at,
                idempotency_key, request_payload_hash,
                idempotency_operation, idempotency_state, idempotency_response_status,
                idempotency_response_body, idempotency_response_location, idempotency_expires_at
            ) VALUES (
                @id, @studentId, @groupId, @disciplineId, @status, @version, @createdAt, @expiresAt,
                @idempotencyKey, @payloadHash,
                @idempotencyOperation, @idempotencyState, @idempotencyResponseStatus,
                @idempotencyResponseBody, @idempotencyResponseLocation, @idempotencyExpiresAt
            );", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("groupId", groupId);
        cmd.Parameters.AddWithValue("disciplineId", disciplineId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("version", version);
        cmd.Parameters.AddWithValue("createdAt", createdAt);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)idempotencyKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("payloadHash", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)requestPayloadHash ?? DBNull.Value });
        cmd.Parameters.AddWithValue("idempotencyOperation", idempotencyOperation);
        cmd.Parameters.AddWithValue("idempotencyState", idempotencyState);
        cmd.Parameters.AddWithValue("idempotencyResponseStatus", idempotencyResponseStatus);
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyResponseBody", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)idempotencyResponseBody ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyResponseLocation", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)idempotencyResponseLocation ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyExpiresAt", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = idempotencyExpiresAt.HasValue ? idempotencyExpiresAt.Value : DBNull.Value });

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CancelEnrollmentAsync(
        Guid id,
        int newVersion,
        DateTimeOffset now,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET status = 'cancelled', version = @version, cancelled_at = @now
            WHERE id = @id;", conn, tx);
        cmd.Parameters.AddWithValue("version", newVersion);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("id", id);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> ConfirmEnrollmentHeldAsync(
        Guid id,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET status = 'confirmed', version = version + 1
            WHERE id = @enrollmentId AND status = 'held';", conn, tx);
        cmd.Parameters.AddWithValue("enrollmentId", id);

        int rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return rows > 0;
    }

    public async Task UpdateEnrollmentGroupAsync(
        Guid id,
        string newGroupId,
        string newDisciplineId,
        int newVersion,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET group_id = @groupId,
                discipline_id = @disciplineId,
                version = @version
            WHERE id = @id;", conn, tx);
        cmd.Parameters.AddWithValue("groupId", newGroupId);
        cmd.Parameters.AddWithValue("disciplineId", newDisciplineId);
        cmd.Parameters.AddWithValue("version", newVersion);
        cmd.Parameters.AddWithValue("id", id);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(string StudentId, string GroupId, string DisciplineId, string Status, DateTimeOffset ExpiresAt)?> GetEnrollmentForJointVerificationAsync(
        Guid id,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT student_id, group_id, discipline_id, status, expires_at
            FROM enrollment
            WHERE id = @id
            FOR UPDATE OF enrollment;", conn, tx);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4));
    }

    public async Task ResetEnrollmentsAndStudentsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            DELETE FROM second_choice_intents;
            DELETE FROM group_notification_subscriptions;
            DELETE FROM enrollment;
            UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id NOT IN ('student-ects-20', 'student-limit-max');
            UPDATE student SET active_count = 2, active_ects = 20.0 WHERE id = 'student-ects-20';
            UPDATE student SET active_count = 5, active_ects = 25.0 WHERE id = 'student-limit-max';", conn, tx);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
