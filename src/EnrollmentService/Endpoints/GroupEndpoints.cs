using EnrollmentService.Http;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class GroupEndpoints
{
    private static readonly HashSet<string> CloseGroupAllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "reason"
    };

    public static IEndpointRouteBuilder MapGroupEndpoints(this IEndpointRouteBuilder app)
    {
        // Закриття запису на групу працівником деканату (Web С10, О3.2: виключно роль 'staff')
        app.MapPost("/v1/groups/{id}/close", async (
            string id,
            HttpContext ctx,
            GroupRepository groupRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireStaffRole(ctx, opts, out _, out var roleProblem))
            {
                return roleProblem!;
            }

            var (_, bodyProblem, _) = await HttpPayloadHelper.ReadAndValidateOptionalObjectAsync<CloseGroupRequestDto>(
                ctx, opts, CloseGroupAllowedFields, CloseGroupAllowedFields);
            if (bodyProblem != null)
            {
                return bodyProblem;
            }

            if (string.IsNullOrWhiteSpace(id) || id.Contains('\0'))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            var group = await groupRepo.CloseGroupAsync(id, ctx.RequestAborted);
            if (group == null)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            var groupDto = new WebDisciplineGroupDto(
                group.Id,
                group.DisciplineId,
                group.GroupCode,
                group.Seats,
                group.Available,
                group.OpensAt,
                group.ClosesAt,
                EnrollmentDomainRules.FormatInUniversityTimeZone(group.OpensAt, group.UniversityTz),
                EnrollmentDomainRules.FormatInUniversityTimeZone(group.ClosesAt, group.UniversityTz),
                group.UniversityTz,
                group.Closed,
                false);

            return Results.Ok(groupDto);
        });

        // Відкриття запису на групу персоналом деканату (Web ЛР5 О5.2: подія "запис відкрито" підписникам)
        app.MapPost("/v1/groups/{id}/open", async (
            string id,
            HttpContext ctx,
            GroupRepository groupRepo,
            NotificationRepository notificationRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireStaffRole(ctx, opts, out _, out var roleProblem))
            {
                return roleProblem!;
            }

            if (string.IsNullOrWhiteSpace(id) || id.Contains('\0'))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            var group = await groupRepo.OpenGroupWithNotificationsAsync(id, notificationRepo, ctx.RequestAborted);
            if (group == null)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            bool windowActive = EnrollmentDomainRules.IsWithinEnrollmentWindow(DateTimeOffset.UtcNow, group.OpensAt, group.ClosesAt);
            return Results.Ok(new WebDisciplineGroupDto(
                group.Id,
                group.DisciplineId,
                group.GroupCode,
                group.Seats,
                group.Available,
                group.OpensAt,
                group.ClosesAt,
                EnrollmentDomainRules.FormatInUniversityTimeZone(group.OpensAt, group.UniversityTz),
                EnrollmentDomainRules.FormatInUniversityTimeZone(group.ClosesAt, group.UniversityTz),
                group.UniversityTz,
                group.Closed,
                windowActive));
        });

        // Підписка/відписка авторизованого користувача на сповіщення щодо відкриття чи залишку місць у групі (Web О5.2)
        app.MapPost("/v1/groups/{id}/watch", async (
            string id,
            HttpContext ctx,
            GroupRepository groupRepo,
            NotificationRepository notificationRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            var group = await groupRepo.GetGroupByIdAsync(id, ctx.RequestAborted);
            if (group == null)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Групу дисципліни не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            await notificationRepo.SubscribeToGroupAsync(webUser!.UserId, id, ctx.RequestAborted);
            return Results.Ok(new { watching = true, group_id = id, user_id = webUser.UserId });
        });

        app.MapDelete("/v1/groups/{id}/watch", async (
            string id,
            HttpContext ctx,
            NotificationRepository notificationRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            await notificationRepo.UnsubscribeFromGroupAsync(webUser!.UserId, id, ctx.RequestAborted);
            return Results.Ok(new { watching = false, group_id = id, user_id = webUser.UserId });
        });

        // Читає стан групи через SQL-представлення VIEW group_seats поверх discipline_group та decanate_roster (§1.10)
        app.MapGet("/v1/group-seats/{id}", async (
            string id,
            HttpContext ctx,
            GroupRepository groupRepo,
            ServiceOptions opts) =>
        {
            if (string.IsNullOrWhiteSpace(id) || id.Contains('\0'))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Навчальну групу не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            var seats = await groupRepo.GetGroupSeatsByIdAsync(id, ctx.RequestAborted);
            if (seats == null)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Навчальну групу не знайдено",
                    $"Група з ідентифікатором '{id}' не існує.",
                    "group_not_found");
            }

            return Results.Ok(seats);
        });

        app.MapGet("/v1/group-seats", async (
            HttpContext ctx,
            GroupRepository groupRepo) =>
        {
            var list = await groupRepo.GetAllGroupSeatsAsync(ctx.RequestAborted);
            return Results.Ok(list);
        });

        // Перегляд відомості деканату за request_id, group_id або student_id (С10 РПО п. 2, 6)
        app.MapGet("/v1/decanate-roster", async (
            HttpContext ctx,
            DecanateRepository decanateRepo,
            ServiceOptions opts) =>
        {
            foreach (var kvp in ctx.Request.Query)
            {
                if (!string.Equals(kvp.Key, "group_id", StringComparison.Ordinal) &&
                    !string.Equals(kvp.Key, "student_id", StringComparison.Ordinal) &&
                    !string.Equals(kvp.Key, "request_id", StringComparison.Ordinal))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Непідтримуваний параметр запиту",
                        $"Параметр запиту '{kvp.Key}' не підтримується маршрутом GET /v1/decanate-roster.",
                        "invalid_query_parameter");
                }

                if (kvp.Value.Any(v => v != null && v.Contains('\0')))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний символ у параметрі запиту",
                        $"Параметр '{kvp.Key}' містить заборонений NUL-символ.",
                        "invalid_query_parameter");
                }
            }

            string? groupId = ctx.Request.Query["group_id"].FirstOrDefault();
            string? studentId = ctx.Request.Query["student_id"].FirstOrDefault();

            Guid? requestIdFilter = null;
            if (ctx.Request.Query.ContainsKey("request_id"))
            {
                string? requestIdRaw = ctx.Request.Query["request_id"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(requestIdRaw) || !Guid.TryParse(requestIdRaw, out Guid parsedReqId))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр request_id",
                        "Параметр request_id має бути непорожнім коректним UUID.",
                        "invalid_request_id");
                }
                requestIdFilter = parsedReqId;
            }

            var items = await decanateRepo.GetRosterEntriesAsync(groupId, studentId, requestIdFilter, ctx.RequestAborted);
            return Results.Ok(new { items, count = items.Count });
        });

        return app;
    }
}
