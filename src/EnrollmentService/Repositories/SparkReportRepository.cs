using Npgsql;
using NpgsqlTypes;

namespace EnrollmentService.Repositories;

public sealed record SparkReportRunRecord(
    string RunId,
    string? SparkJobId,
    string Dataset,
    string Mode,
    int Partitions,
    int SaltBuckets,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    double? DurationMs,
    string? ErrorMessage,
    string? PlanText,
    string? StageMetricsJson,
    string? ResultJson
);

public sealed class SparkReportRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public SparkReportRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<SparkReportRunRecord?> GetLatestRunAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT run_id, spark_job_id, dataset, mode, partitions, salt_buckets,
                   state, started_at, finished_at, duration_ms, error_message,
                   plan_text, stage_metrics_json::text, result_json::text
            FROM spark_report_runs
            ORDER BY started_at DESC
            LIMIT 1;", conn);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task<SparkReportRunRecord?> GetRunningRunAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT run_id, spark_job_id, dataset, mode, partitions, salt_buckets,
                   state, started_at, finished_at, duration_ms, error_message,
                   plan_text, stage_metrics_json::text, result_json::text
            FROM spark_report_runs
            WHERE state = 'running'
            ORDER BY started_at DESC
            LIMIT 1;", conn);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRecord(reader) : null;
    }

    public async Task InsertRunningRunAsync(
        string runId,
        string? sparkJobId,
        string dataset,
        string mode,
        int partitions,
        int saltBuckets,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO spark_report_runs (
                run_id, spark_job_id, dataset, mode, partitions, salt_buckets, state, started_at
            ) VALUES (
                @runId, @sparkJobId, @dataset, @mode, @partitions, @saltBuckets, 'running', @startedAt
            );", conn);
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.Add(new NpgsqlParameter("sparkJobId", NpgsqlDbType.Text) { Value = (object?)sparkJobId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("dataset", dataset);
        cmd.Parameters.AddWithValue("mode", mode);
        cmd.Parameters.AddWithValue("partitions", partitions);
        cmd.Parameters.AddWithValue("saltBuckets", saltBuckets);
        cmd.Parameters.AddWithValue("startedAt", startedAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateRunCompletionAsync(
        string runId,
        string state,
        DateTimeOffset finishedAt,
        double? durationMs,
        string? errorMessage,
        string? planText,
        string? stageMetricsJson,
        string? resultJson,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE spark_report_runs
            SET state = @state,
                finished_at = COALESCE(finished_at, @finishedAt),
                duration_ms = COALESCE(@durationMs, duration_ms),
                error_message = @errorMessage,
                plan_text = COALESCE(@planText, plan_text),
                stage_metrics_json = COALESCE(@stageMetricsJson::jsonb, stage_metrics_json),
                result_json = COALESCE(@resultJson::jsonb, result_json)
            WHERE run_id = @runId;", conn);
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.AddWithValue("state", state);
        cmd.Parameters.AddWithValue("finishedAt", finishedAt);
        cmd.Parameters.Add(new NpgsqlParameter("durationMs", NpgsqlDbType.Double) { Value = (object?)durationMs ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("errorMessage", NpgsqlDbType.Text) { Value = (object?)errorMessage ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("planText", NpgsqlDbType.Text) { Value = (object?)planText ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("stageMetricsJson", NpgsqlDbType.Text) { Value = (object?)stageMetricsJson ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("resultJson", NpgsqlDbType.Text) { Value = (object?)resultJson ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SparkReportRunRecord MapRecord(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt32(4),
        reader.GetInt32(5),
        reader.GetString(6),
        reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetDouble(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetString(13));
}
