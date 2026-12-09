using System.Text;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс читання Web-контуру С10: курсорна пагінація записів студента,
/// перегляд окремого запису та каталог дисциплін і груп.
/// </summary>
public sealed class EnrollmentQueryService
{
    private readonly GroupRepository _groupRepo;
    private readonly EnrollmentRepository _enrollmentRepo;

    public EnrollmentQueryService(GroupRepository groupRepo, EnrollmentRepository enrollmentRepo)
    {
        _groupRepo = groupRepo;
        _enrollmentRepo = enrollmentRepo;
    }

    public async Task<ServiceResult<WebEnrollmentListResponseDto>> GetStudentEnrollmentsAsync(
        string studentId,
        int limit,
        string? cursorRaw,
        CancellationToken cancellationToken = default)
    {
        var student = await _enrollmentRepo.GetStudentByIdAsync(studentId, cancellationToken);
        if (student == null)
        {
            return ServiceResult<WebEnrollmentListResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "student_not_found",
                "Студента не знайдено",
                $"Студент '{studentId}' відсутній у базі даних.");
        }

        DateTimeOffset cursorCreatedAt = default;
        Guid cursorId = default;
        bool hasCursor = !string.IsNullOrWhiteSpace(cursorRaw);

        if (hasCursor && !EnrollmentDomainRules.TryDecodeCursor(cursorRaw, out cursorCreatedAt, out cursorId))
        {
            return ServiceResult<WebEnrollmentListResponseDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_cursor",
                "Некоректний курсор",
                "Переданий курсор пагінації не відповідає очікуваному непрозорому формату Base64.");
        }

        var items = await _enrollmentRepo.GetStudentEnrollmentsCursorAsync(
            studentId, limit, hasCursor ? cursorCreatedAt : null, hasCursor ? cursorId : null, cancellationToken);

        string? nextCursor = null;
        var visibleItems = items.Take(limit).ToList();
        if (items.Count > limit)
        {
            var lastVisible = visibleItems.Last();
            nextCursor = EnrollmentDomainRules.EncodeCursor(lastVisible.CreatedAt, Guid.Parse(lastVisible.Id));
        }

        return ServiceResult<WebEnrollmentListResponseDto>.Ok(new WebEnrollmentListResponseDto(
            visibleItems,
            nextCursor,
            limit,
            student.Id,
            student.ActiveCount,
            student.MaxDisciplines,
            student.ActiveEcts,
            EnrollmentDomainRules.MaxSemesterEcts));
    }

    public async Task<ServiceResult<WebEnrollmentResponseDto>> GetEnrollmentByIdAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
    {
        var item = await _enrollmentRepo.GetEnrollmentByIdAsync(enrollmentId, studentId, cancellationToken);
        if (item == null)
        {
            return ServiceResult<WebEnrollmentResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "enrollment_not_found",
                "Запис не знайдено",
                $"Запис із ідентифікатором '{enrollmentId}' не знайдено.");
        }

        return ServiceResult<WebEnrollmentResponseDto>.Ok(item);
    }

    public async Task<ServiceResult<WebDisciplineListResponseDto>> GetDisciplinesAsync(
        int limit,
        string? cursorRaw,
        bool includeTest,
        CancellationToken cancellationToken = default)
    {
        string? decodedAfterId = null;
        if (!string.IsNullOrWhiteSpace(cursorRaw))
        {
            var (parsedId, cursorErr) = await DecodeAndVerifyDisciplineCursorAsync(cursorRaw, cancellationToken);
            if (cursorErr != null)
            {
                return cursorErr;
            }
            decodedAfterId = parsedId;
        }

        var rawDisciplines = (await _groupRepo.GetDisciplinesAsync(limit, decodedAfterId, includeTest, cancellationToken)).ToList();

        string? nextCursor = null;
        if (rawDisciplines.Count > limit)
        {
            var lastItem = rawDisciplines[limit - 1];
            string rawCursor = $"c10disc|{lastItem.Id}";
            nextCursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCursor))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
            rawDisciplines.RemoveAt(rawDisciplines.Count - 1);
        }

        var discIds = rawDisciplines.Select(d => d.Id).ToList();
        var relevantGroups = await _groupRepo.GetGroupsByDisciplineIdsAsync(discIds, cancellationToken);

        var nowUtc = DateTimeOffset.UtcNow;
        var groupsByDiscipline = relevantGroups
            .GroupBy(g => g.DisciplineId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var disciplineDtos = new List<WebDisciplineDto>();
        foreach (var d in rawDisciplines)
        {
            var grpDtos = new List<WebDisciplineGroupDto>();
            if (groupsByDiscipline.TryGetValue(d.Id, out var grpEntities))
            {
                foreach (var g in grpEntities)
                {
                    bool windowActive = !g.Closed && EnrollmentDomainRules.IsWithinEnrollmentWindow(nowUtc, g.OpensAt, g.ClosesAt);
                    grpDtos.Add(new WebDisciplineGroupDto(
                        g.Id,
                        g.DisciplineId,
                        g.GroupCode,
                        g.Seats,
                        g.Available,
                        g.OpensAt,
                        g.ClosesAt,
                        EnrollmentDomainRules.FormatInUniversityTimeZone(g.OpensAt, g.UniversityTz),
                        EnrollmentDomainRules.FormatInUniversityTimeZone(g.ClosesAt, g.UniversityTz),
                        g.UniversityTz,
                        g.Closed,
                        windowActive));
                }
            }

            disciplineDtos.Add(new WebDisciplineDto(d.Id, d.Code, d.Title, d.Ects, grpDtos));
        }

        return ServiceResult<WebDisciplineListResponseDto>.Ok(new WebDisciplineListResponseDto(disciplineDtos, nextCursor));
    }

    private async Task<(string? DecodedAfterId, ServiceResult<WebDisciplineListResponseDto>? Error)> DecodeAndVerifyDisciplineCursorAsync(
        string cursorRaw,
        CancellationToken cancellationToken)
    {
        string decodedString;
        try
        {
            string normalized = cursorRaw.Trim().Replace('-', '+').Replace('_', '/');
            switch (normalized.Length % 4)
            {
                case 2: normalized += "=="; break;
                case 3: normalized += "="; break;
            }
            decodedString = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch (FormatException)
        {
            return (null, ServiceResult<WebDisciplineListResponseDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_cursor",
                "Некоректний курсор",
                "Переданий курсор не є валідним рядком Base64."));
        }

        const string prefix = "c10disc|";
        if (!decodedString.StartsWith(prefix, StringComparison.Ordinal))
        {
            return (null, ServiceResult<WebDisciplineListResponseDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_cursor",
                "Некоректний курсор",
                "Переданий курсор має некоректний префікс версії або недійсний формат."));
        }

        string decodedAfterId = decodedString.Substring(prefix.Length).Trim();
        if (string.IsNullOrWhiteSpace(decodedAfterId) || !await _groupRepo.DisciplineExistsAsync(decodedAfterId, cancellationToken))
        {
            return (null, ServiceResult<WebDisciplineListResponseDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_cursor",
                "Некоректний курсор",
                $"Курсор посилається на невідомий або недійсний ідентифікатор дисципліни '{decodedAfterId}'."));
        }

        return (decodedAfterId, null);
    }
}
