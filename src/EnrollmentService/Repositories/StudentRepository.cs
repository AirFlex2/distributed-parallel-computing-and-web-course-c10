using EnrollmentService.Domain;
using Npgsql;

namespace EnrollmentService.Repositories;

/// <summary>
/// Репозиторій операцій зі студентами: читання, блокування FOR UPDATE та оновлення лічильників K/ЄКТС.
/// </summary>
public sealed class StudentRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public StudentRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyList<StudentEntity>> GetStudentsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        var students = new List<StudentEntity>();

        await using var cmd = new NpgsqlCommand(@"
            SELECT id, email, full_name, max_disciplines, active_count, active_ects
            FROM student
            ORDER BY id;", conn);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            students.Add(MapStudent(reader));
        }

        return students;
    }

    public async Task<StudentEntity?> GetStudentByIdAsync(string studentId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, email, full_name, max_disciplines, active_count, active_ects
            FROM student
            WHERE id = @studentId;", conn);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapStudent(reader) : null;
    }

    public async Task<StudentEntity?> GetStudentForUpdateAsync(
        string studentId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, email, full_name, max_disciplines, active_count, active_ects
            FROM student
            WHERE id = @studentId
            FOR UPDATE;", conn, tx);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapStudent(reader) : null;
    }

    public async Task UpdateStudentStatsAsync(
        string studentId,
        int countDelta,
        decimal ectsDelta,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE student
            SET active_count = GREATEST(0, active_count + @countDelta),
                active_ects = GREATEST(0.0, active_ects + @ectsDelta)
            WHERE id = @studentId;", conn, tx);
        cmd.Parameters.AddWithValue("countDelta", countDelta);
        cmd.Parameters.AddWithValue("ectsDelta", ectsDelta);
        cmd.Parameters.AddWithValue("studentId", studentId);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static StudentEntity MapStudent(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.GetInt32(4),
        reader.GetDecimal(5));
}
