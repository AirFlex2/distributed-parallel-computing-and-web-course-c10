using System.Text.Json;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Узгодження Web-запису з відомістю деканату (decanate_roster -> held -> confirmed),
/// формування сповіщень і потокових подій та фонова звірка пропущених підтверджень.
/// </summary>
public sealed class RosterConfirmationService
{
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ServiceOptions _options;
    private readonly OutboxRepository _outboxRepo;
    private readonly NotificationRepository _notificationRepo;
    private readonly SecondChoiceRepository _secondChoiceRepo;

    public RosterConfirmationService(
        EnrollmentRepository enrollmentRepo,
        IDbConnectionFactory connectionFactory,
        ServiceOptions options,
        OutboxRepository outboxRepo,
        NotificationRepository notificationRepo,
        SecondChoiceRepository secondChoiceRepo)
    {
        _enrollmentRepo = enrollmentRepo;
        _connectionFactory = connectionFactory;
        _options = options;
        _outboxRepo = outboxRepo;
        _notificationRepo = notificationRepo;
        _secondChoiceRepo = secondChoiceRepo;
    }

    public async Task<RosterConfirmationResult> ConfirmEnrollmentDetailedAsync(
        Guid enrollmentId,
        Guid requestId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var verifyCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM decanate_roster WHERE request_id = @reqId AND enrollment_id = @eid;", conn, tx);
        verifyCmd.Parameters.AddWithValue("reqId", requestId);
        verifyCmd.Parameters.AddWithValue("eid", enrollmentId);
        long rosterCount = (long)(await verifyCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);

        if (rosterCount == 0)
        {
            return RosterConfirmationResult.PermanentFailure;
        }

        await using var chkCmd = new NpgsqlCommand(
            "SELECT status, expires_at, student_id, group_id, discipline_id, version FROM enrollment WHERE id = @eid FOR UPDATE OF enrollment;", conn, tx);
        chkCmd.Parameters.AddWithValue("eid", enrollmentId);
        await using var reader = await chkCmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return RosterConfirmationResult.PermanentFailure;
        }

        string currentStatus = reader.GetString(0);
        _ = reader.GetFieldValue<DateTimeOffset>(1);
        string enrolledStudentId = reader.GetString(2);
        string enrolledGroupId = reader.GetString(3);
        string enrolledDisciplineId = reader.GetString(4);
        int currentVersion = reader.GetInt32(5);
        await reader.CloseAsync();

        if (currentStatus == "confirmed")
        {
            return RosterConfirmationResult.AlreadyConfirmed;
        }

        if (currentStatus != "held")
        {
            return RosterConfirmationResult.PermanentFailure;
        }

        await using var updateCmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET status = 'confirmed',
                version = version + 1
            WHERE id = @eid AND status = 'held';", conn, tx);
        updateCmd.Parameters.AddWithValue("eid", enrollmentId);
        int rows = await updateCmd.ExecuteNonQueryAsync(cancellationToken);

        if (rows > 0)
        {
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            await _secondChoiceRepo.MarkLinkedIntentSkippedIfPrimaryObtainedAsync(enrollmentId, nowUtc, conn, tx, cancellationToken);

            await _notificationRepo.InsertNotificationWithOutboxAsync(
                enrolledStudentId,
                enrolledStudentId,
                enrollmentId,
                null,
                "registration.succeeded",
                "Зареєстровано у відомості деканату",
                $"Студента {enrolledStudentId} зареєстровано у відомості групи {enrolledGroupId} за заявкою РПО {requestId:D}.",
                new
                {
                    request_id = requestId.ToString("D"),
                    enrollment_id = enrollmentId.ToString("D"),
                    group_id = enrolledGroupId,
                    discipline_id = enrolledDisciplineId
                },
                nowUtc,
                conn,
                tx,
                cancellationToken,
                dedupKey: $"roster:{requestId:D}");

            Guid streamEventId = Guid.NewGuid();
            string streamJson = JsonSerializer.Serialize(new
            {
                event_id = streamEventId.ToString("D"),
                request_id = requestId.ToString("D"),
                student_id = enrolledStudentId,
                discipline_id = enrolledDisciplineId,
                group_id = enrolledGroupId,
                event_time = nowUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
            });
            await _outboxRepo.InsertRawEventAsync(
                streamEventId,
                "enrollment.stream_recorded",
                "enrollment",
                enrollmentId.ToString("D"),
                currentVersion + 1,
                nowUtc,
                streamJson,
                "enrollments",
                enrolledDisciplineId,
                conn,
                tx,
                cancellationToken);
        }

        return rows > 0 ? RosterConfirmationResult.Success : RosterConfirmationResult.TransientFailure;
    }

    public async Task<RosterConfirmationResult> ConfirmEnrollmentDetailedAsync(
        Guid enrollmentId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            var result = await ConfirmEnrollmentDetailedAsync(enrollmentId, requestId, conn, tx, cancellationToken);
            if (result is RosterConfirmationResult.Success or RosterConfirmationResult.AlreadyConfirmed)
            {
                await tx.CommitAsync(cancellationToken);
            }
            else
            {
                await tx.RollbackAsync(cancellationToken);
            }
            return result;
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<bool> ConfirmEnrollmentFromRosterAsync(
        Guid enrollmentId,
        Guid requestId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        var result = await ConfirmEnrollmentDetailedAsync(enrollmentId, requestId, conn, tx, cancellationToken);
        return result is RosterConfirmationResult.Success or RosterConfirmationResult.AlreadyConfirmed;
    }

    public async Task<bool> ConfirmEnrollmentFromRosterAsync(
        Guid enrollmentId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        var result = await ConfirmEnrollmentDetailedAsync(enrollmentId, requestId, cancellationToken);
        return result is RosterConfirmationResult.Success or RosterConfirmationResult.AlreadyConfirmed;
    }

    public async Task<int> ReconcilePendingRosterConfirmationsAsync(
        CancellationToken cancellationToken = default)
    {
        var pending = await _enrollmentRepo.GetPendingRosterConfirmationsAsync(cancellationToken);
        if (pending.Count == 0) return 0;

        int reconciled = 0;
        foreach (var (enrollmentId, requestId) in pending)
        {
            try
            {
                if (await ConfirmEnrollmentFromRosterAsync(enrollmentId, requestId, cancellationToken))
                {
                    reconciled++;
                }
            }
            catch (Exception ex)
            {
                StructuredJsonLogger.LogEvent(_options.InstanceId, "roster_reconciliation_error", new Dictionary<string, object?>
                {
                    ["enrollment_id"] = enrollmentId,
                    ["request_id"] = requestId,
                    ["error"] = ex.Message
                });
            }
        }
        return reconciled;
    }
}
