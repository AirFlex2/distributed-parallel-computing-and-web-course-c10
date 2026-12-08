using System.Net;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Окремий процес споживача Kafka для подій registration.requested (Web О4.3, О4.4 + інтеграція С10).
/// Здійснює ручний commit offset виключно після COMMIT PostgreSQL, викликає external-sim поза транзакцією
/// з ключем ідемпотентності operation_id та гарантує ідемпотентність через (handler_id, event_id) і notifications.
/// </summary>
public sealed class KafkaRegistrationWorkerService
{
    public const string HandlerId = "registration-worker";

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OperationRepository _operationRepo;
    private readonly OutboxRepository _outboxRepo;
    private readonly EnrollmentRepository _enrollmentRepo;
    private readonly EnrollmentRequestRepository _requestRepo;
    private readonly GroupRepository _groupRepo;
    private readonly DecanateRepository _decanateRepo;
    private readonly ServiceOptions _options;

    public KafkaRegistrationWorkerService(
        IDbConnectionFactory connectionFactory,
        IHttpClientFactory httpClientFactory,
        OperationRepository operationRepo,
        OutboxRepository outboxRepo,
        EnrollmentRepository enrollmentRepo,
        EnrollmentRequestRepository requestRepo,
        GroupRepository groupRepo,
        DecanateRepository decanateRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _httpClientFactory = httpClientFactory;
        _operationRepo = operationRepo;
        _outboxRepo = outboxRepo;
        _enrollmentRepo = enrollmentRepo;
        _requestRepo = requestRepo;
        _groupRepo = groupRepo;
        _decanateRepo = decanateRepo;
        _options = options;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = _options.KafkaBootstrapServers,
            GroupId = _options.KafkaWorkerGroupId,
            ClientId = _options.InstanceId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            SessionTimeoutMs = 6000,
            HeartbeatIntervalMs = 2000,
            MaxPollIntervalMs = 300000
        };

        using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(_options.KafkaDomainEventsTopic);

        StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_worker_started", new Dictionary<string, object?>
        {
            ["bootstrap_servers"] = _options.KafkaBootstrapServers,
            ["topic"] = _options.KafkaDomainEventsTopic,
            ["group_id"] = _options.KafkaWorkerGroupId,
            ["external_sim_url"] = _options.ExternalSimUrl
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result = null;
                try
                {
                    result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                }
                catch (ConsumeException ex)
                {
                    StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_consume_error", new Dictionary<string, object?>
                    {
                        ["error"] = ex.Error.Reason
                    });
                    await Task.Delay(1500, cancellationToken);
                    continue;
                }

                if (result == null || result.IsPartitionEOF || result.Message == null)
                {
                    continue;
                }

                bool processed = await ProcessMessageAsync(result.Message.Value, cancellationToken);
                if (processed)
                {
                    consumer.Commit(result);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                consumer.Close();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Повна обробка одного JSON-повідомлення із Kafka. Повертає true лише коли локальну транзакцію
    /// успішно зафіксовано і дозволено комітити Kafka offset.
    /// </summary>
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

        // Для подій життєвого циклу, які не потребують виклику external-sim, фіксуємо перегляд без зовнішнього ефекту
        if (!string.Equals(eventType, "registration.requested", StringComparison.Ordinal))
        {
            await using var connSkip = await _connectionFactory.OpenConnectionAsync(cancellationToken);
            await using var txSkip = await connSkip.BeginTransactionAsync(cancellationToken);
            await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, DateTimeOffset.UtcNow, connSkip, txSkip, cancellationToken);
            await txSkip.CommitAsync(cancellationToken);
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

        // Крок 2–3: Дедуплікація + перевірка актуальності та переведення операції у 'running' (коротка окрема TX)
        await using (var connPre = await _connectionFactory.OpenConnectionAsync(cancellationToken))
        await using (var txPre = await connPre.BeginTransactionAsync(cancellationToken))
        {
            if (await _operationRepo.IsMessageProcessedAsync(HandlerId, eventId, connPre, txPre, cancellationToken))
            {
                await txPre.CommitAsync(cancellationToken);
                StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_duplicate_message_ignored", new Dictionary<string, object?>
                {
                    ["event_id"] = eventId.ToString("D"),
                    ["operation_id"] = operationId.ToString("D")
                });
                return true;
            }

            var op = await _operationRepo.GetForUpdateAsync(operationId, connPre, txPre, cancellationToken);
            if (op == null || op.Status is "succeeded" or "failed")
            {
                await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, DateTimeOffset.UtcNow, connPre, txPre, cancellationToken);
                await txPre.CommitAsync(cancellationToken);
                return true;
            }

            DateTimeOffset nowPre = DateTimeOffset.UtcNow;
            await _operationRepo.MarkRunningAsync(operationId, nowPre, connPre, txPre, cancellationToken);
            await _requestRepo.TryMarkStartedAsync(requestId, nowPre, cancellationToken);
            await txPre.CommitAsync(cancellationToken);
        }

        // Крок 4: Виклик зовнішнього симулятора деканату ПОЗА транзакцією PostgreSQL із Idempotency-Key = operation_id
        var externalDecision = await CallExternalSimulatorWithRetryAsync(
            operationId,
            enrollmentId,
            studentId,
            groupId,
            disciplineId,
            cancellationToken);

        // Крок 5 (О4.4 Web): Керована відмова після зовнішнього ефекту, ДО фіксації локальної транзакції
        FaultInjector.MaybeTriggerAfterExternalBeforeCommit(
            _options,
            operationId,
            eventId,
            externalDecision.Status);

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

                // Повторне перехоплення конфліктів предметної області (наприклад, інша група тієї ж дисципліни у відомості)
                // через PostgreSQL SAVEPOINT, щоб унікальний конфлікт не переводив транзакцію txFinal у стан 25P02.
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

                    // PostgreSQL при дублі існуючого рядка може першим спрацювати на uq_decanate_roster_student_discipline
                    // замість uq_decanate_roster_enrollment_id, тому перевіряємо наявність у відомості саме цього enrollment_id.
                    await using var sameEnrCmd = new NpgsqlCommand(
                        "SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", connFinal, txFinal);
                    sameEnrCmd.Parameters.AddWithValue("eid", enrollmentId);
                    long sameEnrCount = (long)(await sameEnrCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);

                    if (sameEnrCount > 0 || string.Equals(dce.ConflictType, "duplicate_enrollment", StringComparison.Ordinal))
                    {
                        // Запис для цього enrollment_id уже є у відомості, а зовнішній симулятор успішно підтвердив дію —
                        // завершуємо операцію ідемпотентно як succeeded без помилкового failed.
                        StructuredJsonLogger.LogEvent(_options.InstanceId, "worker_roster_already_present_for_enrollment", new Dictionary<string, object?>
                        {
                            ["operation_id"] = operationId.ToString("D"),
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
                            ["operation_id"] = operationId.ToString("D"),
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

                if (shouldCompleteSuccess)
                {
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
                        operationId,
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
                            operation_id = operationId.ToString("D"),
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
                        operationId,
                        "registration.succeeded",
                        "Реєстрацію у відомості деканату підтверджено",
                        $"Студента {studentId} внесено до відомості деканату групи {enrollment.GroupId} (ефект {externalDecision.EffectId}).",
                        new
                        {
                            operation_id = operationId.ToString("D"),
                            enrollment_id = enrollmentId.ToString("D"),
                            group_id = enrollment.GroupId,
                            effect_id = externalDecision.EffectId
                        },
                        nowUtc,
                        connFinal,
                        txFinal,
                        cancellationToken);

                    await _operationRepo.InsertProcessedMessageAsync(HandlerId, eventId, nowUtc, connFinal, txFinal, cancellationToken);
                }
            }
            else
            {
                string reason = string.IsNullOrWhiteSpace(externalDecision.Reason)
                    ? "Академічна заборгованість"
                    : externalDecision.Reason!;

                string finalEnrollmentStatus = enrollment?.Status ?? "unknown";

                // Якщо резервування held вже прострочене на момент фіксації предметної відмови, звільняємо місце атомарно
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

    private async Task<ExternalSimulatorResult> CallExternalSimulatorWithRetryAsync(
        Guid operationId,
        Guid enrollmentId,
        string studentId,
        string groupId,
        string disciplineId,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("external-sim");
        client.Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, _options.ExternalSimTimeoutMs));
        string url = $"{_options.ExternalSimUrl}/registrations";

        int attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            attempt++;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("Idempotency-Key", operationId.ToString("D"));
                req.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        operation_id = operationId.ToString("D"),
                        enrollment_id = enrollmentId.ToString("D"),
                        student_id = studentId,
                        group_id = groupId,
                        discipline_id = disciplineId
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var resp = await client.SendAsync(req, cancellationToken);
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable || (int)resp.StatusCode >= 500)
                {
                    int waitSeconds = 1;
                    if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalSeconds >= 1)
                    {
                        waitSeconds = (int)Math.Ceiling(Math.Min(10.0, delta.TotalSeconds));
                    }

                    StructuredJsonLogger.LogEvent(_options.InstanceId, "external_sim_temporary_unavailable", new Dictionary<string, object?>
                    {
                        ["operation_id"] = operationId.ToString("D"),
                        ["attempt"] = attempt,
                        ["status_code"] = (int)resp.StatusCode,
                        ["retry_after_s"] = waitSeconds
                    });

                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                string json = await resp.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                string simStatus = doc.RootElement.GetProperty("status").GetString() ?? "rejected";
                string? effectId = doc.RootElement.TryGetProperty("effect_id", out var effEl) ? effEl.GetString() : null;
                string? reason = doc.RootElement.TryGetProperty("reason", out var reasonEl) ? reasonEl.GetString() : null;

                return new ExternalSimulatorResult(simStatus, effectId, reason);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                int backoffMs = Math.Min(3000, 500 * attempt);
                StructuredJsonLogger.LogEvent(_options.InstanceId, "external_sim_transport_retry", new Dictionary<string, object?>
                {
                    ["operation_id"] = operationId.ToString("D"),
                    ["attempt"] = attempt,
                    ["backoff_ms"] = backoffMs,
                    ["error"] = ex.Message
                });

                await Task.Delay(backoffMs, cancellationToken);
            }
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private sealed record ExternalSimulatorResult(string Status, string? EffectId, string? Reason);
}
