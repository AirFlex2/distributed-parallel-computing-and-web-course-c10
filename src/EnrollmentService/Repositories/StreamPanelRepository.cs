using Npgsql;

namespace EnrollmentService.Repositories;

public sealed record StreamWindowRow(
    string DisciplineId,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    long Count
);

public sealed class StreamPanelRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public StreamPanelRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyList<StreamWindowRow>> GetFinalizedWindowsAsync(
        string streamKey,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT discipline_id, window_start, window_end, count
            FROM stream_enrollment_windows
            WHERE stream_key = @streamKey
            ORDER BY window_start ASC, window_end ASC, discipline_id ASC;", conn);
        cmd.Parameters.AddWithValue("streamKey", string.IsNullOrWhiteSpace(streamKey) ? "default" : streamKey.Trim());

        var rows = new List<StreamWindowRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new StreamWindowRow(
                reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetInt64(3)));
        }

        return rows;
    }

    public async Task UpsertWindowBatchIdempotentAsync(
        string streamKey,
        IReadOnlyList<(string DisciplineId, DateTimeOffset WindowStart, DateTimeOffset WindowEnd, long Count)> rows,
        long batchId,
        CancellationToken cancellationToken = default)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        foreach (var row in rows)
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO stream_enrollment_windows (
                    stream_key, discipline_id, window_start, window_end, count, batch_id, written_at
                ) VALUES (
                    @streamKey, @discId, @wStart, @wEnd, @count, @batchId, NOW()
                )
                ON CONFLICT (stream_key, discipline_id, window_start, window_end) DO UPDATE SET
                    count = EXCLUDED.count,
                    batch_id = EXCLUDED.batch_id,
                    written_at = NOW();", conn, tx);
            cmd.Parameters.AddWithValue("streamKey", string.IsNullOrWhiteSpace(streamKey) ? "default" : streamKey.Trim());
            cmd.Parameters.AddWithValue("discId", row.DisciplineId);
            cmd.Parameters.AddWithValue("wStart", row.WindowStart);
            cmd.Parameters.AddWithValue("wEnd", row.WindowEnd);
            cmd.Parameters.AddWithValue("count", row.Count);
            cmd.Parameters.AddWithValue("batchId", batchId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }
}
