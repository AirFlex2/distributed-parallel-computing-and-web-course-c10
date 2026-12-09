using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Ізольована пісочниця О6.3 для реального двокоординаторного експерименту з etcd
/// у режимах FENCING=on і FENCING=off (дозволена лише при ALLOW_TEST_OVERRIDES=true).
/// </summary>
public sealed class FencingExperimentService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly CoordinatorRepository _coordRepo;
    private readonly ServiceOptions _options;

    public FencingExperimentService(
        IDbConnectionFactory connectionFactory,
        CoordinatorRepository coordRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _coordRepo = coordRepo;
        _options = options;
    }

    public async Task<object> ResetSandboxAsync(CancellationToken cancellationToken = default)
    {
        Guid intentId = Guid.NewGuid();
        Guid requestId = Guid.NewGuid();

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var cmd = new NpgsqlCommand(@"
            DELETE FROM coordinator_history WHERE is_isolated_test = TRUE;
            DELETE FROM coordinator_state WHERE role = @role;
            DELETE FROM unsafe_fencing_sandbox_assignments;
            DELETE FROM unsafe_fencing_sandbox_intents;
            INSERT INTO unsafe_fencing_sandbox_groups (group_id, seats, available)
            VALUES ('UNSAFE-SANDBOX-G1', 1, 1)
            ON CONFLICT (group_id) DO UPDATE SET seats = 1, available = 1, updated_at = NOW();
            INSERT INTO unsafe_fencing_sandbox_intents (id, request_id, student_id, target_group_id, status)
            VALUES (@iid, @rid, 'student-sandbox-1', 'UNSAFE-SANDBOX-G1', 'pending');", conn, tx))
        {
            cmd.Parameters.AddWithValue("role", CoordinatorService.SandboxRoleName);
            cmd.Parameters.AddWithValue("iid", intentId);
            cmd.Parameters.AddWithValue("rid", requestId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        return new
        {
            reset = true,
            role = CoordinatorService.SandboxRoleName,
            role_key = CoordinatorService.SandboxRoleKey,
            intent_id = intentId.ToString("D"),
            request_id = requestId.ToString("D"),
            student_id = "student-sandbox-1",
            target_group_id = "UNSAFE-SANDBOX-G1",
            fencing_enabled = _options.FencingEnabled
        };
    }

    public async Task<object> GetSandboxPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, request_id, student_id, target_group_id
            FROM unsafe_fencing_sandbox_intents
            WHERE status = 'pending'
            ORDER BY created_at ASC, id ASC
            LIMIT 20;", conn);

        var items = new List<object>();
        await using var rd = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await rd.ReadAsync(cancellationToken))
        {
            items.Add(new
            {
                intent_id = rd.GetGuid(0).ToString("D"),
                request_id = rd.GetGuid(1).ToString("D"),
                student_id = rd.GetString(2),
                primary_group_id = "SANDBOX-PRIMARY",
                target_group_id = rd.GetString(3),
                second_discipline_id = "UNSAFE-SANDBOX",
                ects = 4.0m
            });
        }

        return new { items };
    }

    public async Task<ServiceResult<object>> AssignSandboxAsync(
        CoordinatorAssignRequestDto req,
        CancellationToken cancellationToken = default)
    {
        if (!_options.AllowTestOverrides)
        {
            return ServiceResult<object>.Failure(
                StatusCodes.Status403Forbidden,
                "test_override_disabled",
                "Ізольована пісочниця дозволена лише при ALLOW_TEST_OVERRIDES=true",
                "Увімкніть ALLOW_TEST_OVERRIDES=true.");
        }

        string owner = req.Owner?.Trim() ?? string.Empty;
        bool fencingEnabled = _options.FencingEnabled;

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            var state = await _coordRepo.GetStateForUpdateAsync(CoordinatorService.SandboxRoleName, conn, tx, cancellationToken);
            long? registeredGen = state?.Generation;

            if (string.IsNullOrWhiteSpace(owner) || req.Generation <= 0)
            {
                await tx.RollbackAsync(cancellationToken);
                await _coordRepo.RecordHistoryStandaloneAsync(
                    "assign_rejected", CoordinatorService.SandboxRoleName, string.IsNullOrWhiteSpace(owner) ? "unknown" : owner,
                    req.Generation, registeredGen, fencingEnabled,
                    req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                    "invalid_owner_or_generation", true, CancellationToken.None);

                return ServiceResult<object>.Failure(
                    StatusCodes.Status409Conflict,
                    "invalid_coordinator_credentials",
                    "Некоректні реквізити координатора пісочниці",
                    "Потрібні коректні owner та generation > 0.");
            }

            if (fencingEnabled)
            {
                if (state == null || req.Generation != state.Generation || !string.Equals(owner, state.Owner, StringComparison.Ordinal))
                {
                    string failCode = state == null
                        ? "unregistered_generation"
                        : (req.Generation < state.Generation
                            ? "stale_generation"
                            : (!string.Equals(owner, state.Owner, StringComparison.Ordinal) ? "wrong_owner" : "unregistered_generation"));

                    await tx.RollbackAsync(cancellationToken);
                    await _coordRepo.RecordHistoryStandaloneAsync(
                        "assign_rejected", CoordinatorService.SandboxRoleName, owner, req.Generation, registeredGen, true,
                        req.IntentId, req.RequestId, req.StudentId, req.TargetGroupId, null, false,
                        failCode, true, CancellationToken.None);

                    return ServiceResult<object>.Failure(
                        StatusCodes.Status409Conflict,
                        failCode,
                        "Операцію застарілого координатора пісочниці відхилено (fencing)",
                        $"Зареєстрований власник '{state?.Owner ?? "none"}' із поколінням {state?.Generation ?? 0}, отримано '{owner}' із поколінням {req.Generation}.");
                }
            }

            string? intentStudent = null;
            string? intentGroup = null;
            string? intentStatus = null;
            string? intentAssignedOwner = null;
            long? intentAssignedGen = null;
            Guid? intentReqId = null;

            await using (var intentCmd = new NpgsqlCommand(@"
                SELECT request_id, student_id, target_group_id, status, assigned_by_owner, assigned_generation
                FROM unsafe_fencing_sandbox_intents
                WHERE id = @id
                FOR UPDATE;", conn, tx))
            {
                intentCmd.Parameters.AddWithValue("id", req.IntentId);
                await using var rd = await intentCmd.ExecuteReaderAsync(cancellationToken);
                if (await rd.ReadAsync(cancellationToken))
                {
                    intentReqId = rd.GetGuid(0);
                    intentStudent = rd.GetString(1);
                    intentGroup = rd.GetString(2);
                    intentStatus = rd.GetString(3);
                    intentAssignedOwner = rd.IsDBNull(4) ? null : rd.GetString(4);
                    intentAssignedGen = rd.IsDBNull(5) ? null : rd.GetInt64(5);
                }
            }

            if (intentStatus == null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<object>.Failure(
                    StatusCodes.Status404NotFound,
                    "sandbox_intent_not_found",
                    "Намір пісочниці не знайдено",
                    $"Намір '{req.IntentId:D}' відсутній у пісочниці.");
            }

            if (string.Equals(intentStatus, "assigned", StringComparison.Ordinal) &&
                string.Equals(intentAssignedOwner, owner, StringComparison.Ordinal) &&
                intentAssignedGen == req.Generation)
            {
                await tx.CommitAsync(cancellationToken);
                return ServiceResult<object>.Ok(new
                {
                    assigned = true,
                    already_assigned = true,
                    intent_id = req.IntentId.ToString("D"),
                    owner,
                    generation = req.Generation,
                    fencing_enabled = fencingEnabled
                });
            }

            int remainingAfter;
            await using (var decCmd = new NpgsqlCommand(@"
                UPDATE unsafe_fencing_sandbox_groups
                SET available = available - 1,
                    updated_at = NOW()
                WHERE group_id = @gid
                RETURNING available;", conn, tx))
            {
                decCmd.Parameters.AddWithValue("gid", intentGroup!);
                object? resObj = await decCmd.ExecuteScalarAsync(cancellationToken);
                remainingAfter = resObj == null ? 0 : Convert.ToInt32(resObj);
            }

            Guid assignReqId = req.RequestId ?? intentReqId ?? Guid.NewGuid();
            await using (var insCmd = new NpgsqlCommand(@"
                INSERT INTO unsafe_fencing_sandbox_assignments (request_id, student_id, group_id, owner, generation)
                VALUES (@reqId, @stud, @gid, @owner, @gen);", conn, tx))
            {
                insCmd.Parameters.AddWithValue("reqId", assignReqId);
                insCmd.Parameters.AddWithValue("stud", intentStudent!);
                insCmd.Parameters.AddWithValue("gid", intentGroup!);
                insCmd.Parameters.AddWithValue("owner", owner);
                insCmd.Parameters.AddWithValue("gen", req.Generation);
                await insCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var updIntent = new NpgsqlCommand(@"
                UPDATE unsafe_fencing_sandbox_intents
                SET status = 'assigned',
                    assigned_by_owner = @owner,
                    assigned_generation = @gen,
                    updated_at = NOW()
                WHERE id = @id;", conn, tx))
            {
                updIntent.Parameters.AddWithValue("id", req.IntentId);
                updIntent.Parameters.AddWithValue("owner", owner);
                updIntent.Parameters.AddWithValue("gen", req.Generation);
                await updIntent.ExecuteNonQueryAsync(cancellationToken);
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            string? acceptNote = (registeredGen.HasValue && req.Generation < registeredGen.Value)
                ? "fencing_disabled_stale_generation_accepted"
                : null;

            await _coordRepo.InsertHistoryAsync(
                "assign_accepted", CoordinatorService.SandboxRoleName, owner, req.Generation, registeredGen, fencingEnabled,
                req.IntentId, assignReqId, intentStudent, intentGroup, null, true,
                acceptNote, true, nowUtc, conn, tx, cancellationToken);

            await tx.CommitAsync(cancellationToken);

            return ServiceResult<object>.Ok(new
            {
                assigned = true,
                already_assigned = false,
                intent_id = req.IntentId.ToString("D"),
                request_id = assignReqId.ToString("D"),
                student_id = intentStudent,
                target_group_id = intentGroup,
                owner,
                generation = req.Generation,
                current_registered_generation = registeredGen,
                fencing_enabled = fencingEnabled,
                remaining_seats = remainingAfter
            });
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
