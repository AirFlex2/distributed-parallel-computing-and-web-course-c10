using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Services;
using Npgsql;

namespace EnrollmentService.Repositories;

public sealed record WebIdempotencyRecord(
    Guid EnrollmentId,
    string StudentId,
    string Operation,
    string State,
    string? RequestPayloadHash,
    int ResponseStatus,
    string? ResponseBodyJson,
    string? ResponseLocation,
    DateTimeOffset? IdempotencyExpiresAt,
    WebEnrollmentResponseDto FallbackEnrollment)
{
    public WebEnrollmentResponseDto GetSavedOrFallbackResponse()
    {
        if (!string.IsNullOrWhiteSpace(ResponseBodyJson))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<WebEnrollmentResponseDto>(ResponseBodyJson);
                if (saved != null)
                {
                    return saved;
                }
            }
            catch
            {
            }
        }

        return FallbackEnrollment;
    }
}

/// <summary>
/// Репозиторій ідемпотентності Web-запитів С10 (advisory lock ключа, читання стану/відповіді, пакетне очищення TTL).
/// </summary>
public sealed class WebIdempotencyRepository
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ServiceOptions _options;

    public WebIdempotencyRepository(IDbConnectionFactory connectionFactory, ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _options = options;
    }

    public async Task<bool> TryAcquireIdempotencyKeyLockAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int maxWaitMs = 150,
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(202610, hashtext(@idempotencyKey));",
                conn,
                tx);
            cmd.Parameters.AddWithValue("idempotencyKey", idempotencyKey);
            var res = await cmd.ExecuteScalarAsync(cancellationToken);
            if (res is true)
            {
                return true;
            }

            if (sw.ElapsedMilliseconds >= maxWaitMs)
            {
                return false;
            }

            await Task.Delay(15, cancellationToken);
        }
    }

    public async Task<WebIdempotencyRecord?> GetIdempotencyRecordByKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT e.id, e.student_id, e.group_id, e.discipline_id, d.title, d.ects,
                   e.status, e.version, e.created_at, e.expires_at, g.university_tz,
                   e.request_payload_hash, e.idempotency_operation, e.idempotency_state,
                   e.idempotency_response_status, e.idempotency_response_body,
                   e.idempotency_response_location, e.idempotency_expires_at
            FROM enrollment e
            JOIN discipline d ON d.id = e.discipline_id
            JOIN discipline_group g ON g.id = e.group_id
            WHERE e.idempotency_key = @idempotencyKey;", conn, tx);
        cmd.Parameters.AddWithValue("idempotencyKey", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var fallbackDto = EnrollmentRowMapper.MapEnrollment(reader, _options.InstanceId);
        Guid rowId = reader.GetGuid(0);
        string sId = reader.GetString(1);
        string? hash = reader.IsDBNull(11) ? null : reader.GetString(11);
        string op = reader.IsDBNull(12) ? EnrollmentDomainRules.CreateEnrollmentOperation : reader.GetString(12);
        string state = reader.IsDBNull(13) ? "completed" : reader.GetString(13);
        int respStatus = reader.IsDBNull(14) ? 201 : reader.GetInt32(14);
        string? respBody = reader.IsDBNull(15) ? null : reader.GetString(15);
        string? respLoc = reader.IsDBNull(16) ? $"/v1/enrollments/{rowId:D}" : reader.GetString(16);
        DateTimeOffset? idemExpiresAt = reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17);

        return new WebIdempotencyRecord(
            rowId, sId, op, state, hash, respStatus, respBody, respLoc, idemExpiresAt, fallbackDto);
    }

    public async Task<(WebEnrollmentResponseDto Enrollment, string? RequestPayloadHash, string StudentId)?> GetEnrollmentByIdempotencyKeyAsync(
        string idempotencyKey,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        var record = await GetIdempotencyRecordByKeyAsync(idempotencyKey, conn, tx, cancellationToken);
        if (record == null)
        {
            return null;
        }

        return (record.GetSavedOrFallbackResponse(), record.RequestPayloadHash, record.StudentId);
    }

    public async Task ClearExpiredIdempotencyKeyOnEnrollmentAsync(
        Guid enrollmentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE enrollment
            SET idempotency_key = NULL,
                request_payload_hash = NULL,
                idempotency_response_body = NULL,
                idempotency_response_location = NULL,
                idempotency_expires_at = NULL
            WHERE id = @id;", conn, tx);
        cmd.Parameters.AddWithValue("id", enrollmentId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CleanupExpiredIdempotencyKeysBatchAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            WITH expired_batch AS (
                SELECT id
                FROM enrollment
                WHERE idempotency_key IS NOT NULL
                  AND idempotency_expires_at IS NOT NULL
                  AND idempotency_expires_at < NOW()
                ORDER BY idempotency_expires_at ASC
                LIMIT @batchSize
                FOR UPDATE SKIP LOCKED
            )
            UPDATE enrollment e
            SET idempotency_key = NULL,
                request_payload_hash = NULL,
                idempotency_response_body = NULL,
                idempotency_response_location = NULL,
                idempotency_expires_at = NULL
            FROM expired_batch b
            WHERE e.id = b.id;", conn);
        cmd.Parameters.AddWithValue("batchSize", Math.Max(1, batchSize));
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
