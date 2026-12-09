using EnrollmentService.Domain;
using EnrollmentService.Services;
using Npgsql;

namespace EnrollmentService.Repositories;

internal static class EnrollmentRowMapper
{
    public static WebEnrollmentResponseDto MapEnrollment(NpgsqlDataReader reader, string instanceId)
    {
        Guid rowId = reader.GetGuid(0);
        string sId = reader.GetString(1);
        string gId = reader.GetString(2);
        string dId = reader.GetString(3);
        string dTitle = reader.GetString(4);
        decimal ects = reader.GetDecimal(5);
        string status = reader.GetString(6);
        int version = reader.GetInt32(7);
        var createdAt = reader.GetFieldValue<DateTimeOffset>(8);
        var expiresAt = reader.GetFieldValue<DateTimeOffset>(9);
        string tz = reader.GetString(10);

        return new WebEnrollmentResponseDto(
            rowId.ToString("D"),
            sId,
            gId,
            dId,
            dTitle,
            ects,
            status,
            version,
            createdAt,
            expiresAt,
            EnrollmentDomainRules.FormatInUniversityTimeZone(createdAt, tz),
            EnrollmentDomainRules.FormatInUniversityTimeZone(expiresAt, tz),
            tz,
            instanceId);
    }
}
