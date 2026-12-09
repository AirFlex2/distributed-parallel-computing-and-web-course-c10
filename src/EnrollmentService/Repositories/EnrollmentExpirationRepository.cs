using Npgsql;

namespace EnrollmentService.Repositories;

/// <summary>
/// Репозиторій обслуговування прострочених резервувань held та відкладеної звірки з відомістю деканату.
/// Дотримується канонічного порядку блокувань: student -> discipline_group -> enrollment.
/// </summary>
public sealed class EnrollmentExpirationRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public EnrollmentExpirationRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<List<(Guid EnrollmentId, Guid RequestId)>> GetPendingRosterConfirmationsAsync(
        CancellationToken cancellationToken = default)
    {
        var list = new List<(Guid EnrollmentId, Guid RequestId)>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT e.id, dr.request_id
            FROM enrollment e
            JOIN decanate_roster dr ON dr.enrollment_id = e.id
            WHERE e.status = 'held'
              AND dr.created_at < NOW() - INTERVAL '2 seconds'
            LIMIT 50;", conn);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add((reader.GetGuid(0), reader.GetGuid(1)));
        }
        return list;
    }

    public async Task<int> ExpireStaleHeldEnrollmentsAsync(CancellationToken cancellationToken = default)
    {
        var candidates = new List<(Guid Id, string StudentId, string GroupId)>();
        await using (var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken))
        {
            await using var cmd = new NpgsqlCommand(@"
                SELECT id, student_id, group_id
                FROM enrollment
                WHERE status = 'held'
                  AND expires_at < NOW()
                  AND NOT EXISTS (SELECT 1 FROM decanate_roster dr WHERE dr.enrollment_id = enrollment.id)
                  AND NOT EXISTS (SELECT 1 FROM operations op WHERE op.enrollment_id = enrollment.id AND op.status IN ('pending', 'running'))
                LIMIT 50;", conn);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        int expiredCount = 0;
        foreach (var (candId, studentId, groupId) in candidates)
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            try
            {
                await using (var lockStudentCmd = new NpgsqlCommand(
                    "SELECT id FROM student WHERE id = @studentId FOR UPDATE;", conn, tx))
                {
                    lockStudentCmd.Parameters.AddWithValue("studentId", studentId);
                    await lockStudentCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var lockGroupCmd = new NpgsqlCommand(
                    "SELECT id FROM discipline_group WHERE id = @groupId FOR UPDATE;", conn, tx))
                {
                    lockGroupCmd.Parameters.AddWithValue("groupId", groupId);
                    await lockGroupCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                decimal ects = 0;
                bool isEligible = false;
                await using (var lockEnrollCmd = new NpgsqlCommand(@"
                    SELECT e.status, e.expires_at, d.ects,
                           EXISTS(SELECT 1 FROM decanate_roster dr WHERE dr.enrollment_id = e.id),
                           EXISTS(SELECT 1 FROM operations op WHERE op.enrollment_id = e.id AND op.status IN ('pending', 'running'))
                    FROM enrollment e
                    JOIN discipline d ON d.id = e.discipline_id
                    WHERE e.id = @id
                    FOR UPDATE OF e;", conn, tx))
                {
                    lockEnrollCmd.Parameters.AddWithValue("id", candId);
                    await using var reader = await lockEnrollCmd.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        string status = reader.GetString(0);
                        var exp = reader.GetFieldValue<DateTimeOffset>(1);
                        ects = reader.GetDecimal(2);
                        bool inRoster = reader.GetBoolean(3);
                        bool hasActiveOp = reader.GetBoolean(4);
                        if (status == "held" && exp < DateTimeOffset.UtcNow && !inRoster && !hasActiveOp)
                        {
                            isEligible = true;
                        }
                    }
                }

                if (isEligible)
                {
                    await using var updEnrollCmd = new NpgsqlCommand(
                        "UPDATE enrollment SET status = 'expired', version = version + 1 WHERE id = @id;", conn, tx);
                    updEnrollCmd.Parameters.AddWithValue("id", candId);
                    await updEnrollCmd.ExecuteNonQueryAsync(cancellationToken);

                    await using var updGroupCmd = new NpgsqlCommand(
                        "UPDATE discipline_group SET available = LEAST(seats, available + 1) WHERE id = @groupId;", conn, tx);
                    updGroupCmd.Parameters.AddWithValue("groupId", groupId);
                    await updGroupCmd.ExecuteNonQueryAsync(cancellationToken);

                    await using var updStudentCmd = new NpgsqlCommand(@"
                        UPDATE student
                        SET active_count = GREATEST(0, active_count - 1),
                            active_ects = GREATEST(0.0, active_ects - @ects)
                        WHERE id = @studentId;", conn, tx);
                    updStudentCmd.Parameters.AddWithValue("ects", ects);
                    updStudentCmd.Parameters.AddWithValue("studentId", studentId);
                    await updStudentCmd.ExecuteNonQueryAsync(cancellationToken);

                    await tx.CommitAsync(cancellationToken);
                    expiredCount++;
                }
                else
                {
                    await tx.RollbackAsync(cancellationToken);
                }
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
            }
        }

        return expiredCount;
    }
}
