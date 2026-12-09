using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Http;
using EnrollmentService.Metrics;
using EnrollmentService.Queues;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class EnrollmentEndpoints
{
    private static readonly HashSet<string> CancelAllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "reason"
    };

    public static IEndpointRouteBuilder MapEnrollmentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/students", HandleGetStudentsAsync);
        app.MapGet("/v1/students/{id}", HandleGetStudentByIdAsync);
        app.MapGet("/v1/disciplines", HandleGetDisciplinesAsync);
        app.MapPost("/v1/enrollments", HandleCreateEnrollmentAsync);
        app.MapGet("/v1/enrollments", HandleGetEnrollmentsAsync);
        app.MapGet("/v1/enrollments/{id}", HandleGetEnrollmentByIdAsync);
        app.MapPatch("/v1/enrollments/{id}", HandlePatchEnrollmentAsync);
        app.MapPost("/v1/enrollments/{id}/confirm", HandleConfirmEnrollmentAsync);
        app.MapPost("/v1/enrollments/{id}/cancel", HandleCancelEnrollmentAsync);
        app.MapPost("/v1/enrollments/{id}/registrations", HandleStartRegistrationAsync);

        return app;
    }

    private static async Task<IResult> HandleGetStudentsAsync(
        EnrollmentRepository enrollmentRepo,
        HttpContext ctx,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
        {
            return authProblem!;
        }

        bool isStaff = string.Equals(webUser!.Role, "staff", StringComparison.Ordinal);

        if (!isStaff)
        {
            string callerStudentId = webUser.StudentId ?? webUser.UserId;
            if (ctx.Request.Query.TryGetValue("student_id", out var qStudent) && !string.IsNullOrWhiteSpace(qStudent) &&
                !string.Equals(qStudent.ToString().Trim(), callerStudentId, StringComparison.Ordinal))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Доступ заборонено",
                    "Студент не має права переглядати персональні дані інших студентів.",
                    "forbidden");
            }

            var self = await enrollmentRepo.GetStudentByIdAsync(callerStudentId, ctx.RequestAborted);
            var selfItems = self != null
                ? new[] { ToStudentDto(self) }
                : Array.Empty<WebStudentDto>();
            return Results.Ok(new { items = selfItems });
        }

        if (ctx.Request.Query.TryGetValue("student_id", out var filterStudent) && !string.IsNullOrWhiteSpace(filterStudent))
        {
            string trimmedStudentId = filterStudent.ToString().Trim();
            if (trimmedStudentId.Contains('\0'))
            {
                return Results.Ok(new { items = Array.Empty<WebStudentDto>() });
            }

            var s = await enrollmentRepo.GetStudentByIdAsync(trimmedStudentId, ctx.RequestAborted);
            var items = s != null
                ? new[] { ToStudentDto(s) }
                : Array.Empty<WebStudentDto>();
            return Results.Ok(new { items });
        }

        var students = await enrollmentRepo.GetStudentsAsync(ctx.RequestAborted);
        return Results.Ok(new { items = students.Select(ToStudentDto).ToList() });
    }

    private static async Task<IResult> HandleGetStudentByIdAsync(
        string id,
        EnrollmentRepository enrollmentRepo,
        HttpContext ctx,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
        {
            return authProblem!;
        }

        bool isStaff = string.Equals(webUser!.Role, "staff", StringComparison.Ordinal);
        string callerStudentId = webUser.StudentId ?? webUser.UserId;

        if (string.IsNullOrWhiteSpace(id) || id.Contains('\0') || (!isStaff && !string.Equals(id, callerStudentId, StringComparison.Ordinal)))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status404NotFound,
                "Студента не знайдено",
                $"Студента з ідентифікатором '{id}' не знайдено.",
                "student_not_found");
        }

        var student = await enrollmentRepo.GetStudentByIdAsync(id, ctx.RequestAborted);
        if (student == null)
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status404NotFound,
                "Студента не знайдено",
                $"Студента з ідентифікатором '{id}' не знайдено.",
                "student_not_found");
        }

        return Results.Ok(ToStudentDto(student));
    }

    private static async Task<IResult> HandleGetDisciplinesAsync(
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!TryParseLimitQuery(ctx, opts, defaultLimit: 20, maxLimit: 50, out int limit, out var limitProblem))
        {
            return limitProblem!;
        }

        string? cursorRaw = ctx.Request.Query["after"].FirstOrDefault()
            ?? ctx.Request.Query["cursor"].FirstOrDefault();
        if (cursorRaw != null && cursorRaw.Contains('\0'))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Некоректний курсор",
                "Курсор містить заборонений NUL-символ.",
                "invalid_cursor");
        }

        bool includeTest = opts.AllowTestOverrides
            && bool.TryParse(ctx.Request.Query["include_test"].FirstOrDefault(), out var incTest)
            && incTest;

        var result = await enrollmentService.GetDisciplinesAsync(limit, cursorRaw, includeTest, ctx.RequestAborted);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
    }

    private static async Task<IResult> HandleCreateEnrollmentAsync(
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string studentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        if (!ctx.Request.Headers.TryGetValue("Idempotency-Key", out var ikHeader) || string.IsNullOrWhiteSpace(ikHeader))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Відсутній або порожній заголовок Idempotency-Key",
                "Заголовок 'Idempotency-Key' є обов'язковим для створення запису (POST /v1/enrollments) і не може бути порожнім.",
                "missing_idempotency_key");
        }

        string idempotencyKey = ikHeader.ToString().Trim();
        if (idempotencyKey.Length > 128 || idempotencyKey.Contains('\0'))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Некоректний заголовок Idempotency-Key",
                "Довжина ключа Idempotency-Key не може перевищувати 128 символів або містити керуючі NUL-символи.",
                "invalid_idempotency_key");
        }

        var (dto, problemResult) = await HttpPayloadHelper.ReadAndValidateAsync<CreateWebEnrollmentDto>(ctx, opts);
        if (problemResult != null)
        {
            return problemResult;
        }

        var result = await enrollmentService.CreateEnrollmentAsync(
            studentId,
            dto!,
            idempotencyKey: idempotencyKey,
            cancellationToken: ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return result.ToProblemResult(ctx, opts);
        }

        string locationUrl = $"/v1/enrollments/{result.Value!.Id}";
        ctx.Response.Headers.Location = locationUrl;
        return Results.Created(locationUrl, result.Value);
    }

    private static async Task<IResult> HandleGetEnrollmentsAsync(
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string studentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        if (ctx.Request.Query.ContainsKey("student_id"))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Параметр student_id у рядку запиту заборонено",
                "Список записів повертається виключно для автентифікованого користувача з Bearer-токена.",
                "query_student_override_forbidden");
        }

        if (!TryParseLimitQuery(ctx, opts, defaultLimit: 10, maxLimit: 50, out int limit, out var limitProblem))
        {
            return limitProblem!;
        }

        string? cursorRaw = ctx.Request.Query["cursor"].FirstOrDefault()
            ?? ctx.Request.Query["after"].FirstOrDefault();
        if (cursorRaw != null && cursorRaw.Contains('\0'))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Некоректний курсор",
                "Курсор містить заборонений NUL-символ.",
                "invalid_cursor");
        }

        var result = await enrollmentService.GetStudentEnrollmentsAsync(studentId, limit, cursorRaw, ctx.RequestAborted);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
    }

    private static async Task<IResult> HandleGetEnrollmentByIdAsync(
        string id,
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string callerStudentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        // Web О3.2: чужий і неіснуючий об'єкт (зокрема не-UUID рядок) повертають ідентичний 404 Not Found
        if (!Guid.TryParse(id, out var enrollmentGuid))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status404NotFound,
                "Запис не знайдено",
                $"Запис із ідентифікатором '{id}' не знайдено.",
                "enrollment_not_found");
        }

        var result = await enrollmentService.GetEnrollmentByIdAsync(callerStudentId, enrollmentGuid, ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return result.ToProblemResult(ctx, opts);
        }

        ctx.Response.Headers.ETag = $"\"v{result.Value!.Version}\"";
        return Results.Ok(result.Value);
    }

    private static async Task<IResult> HandlePatchEnrollmentAsync(
        string id,
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string callerStudentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        var (dto, problemResult) = await HttpPayloadHelper.ReadAndValidateAsync<PatchWebEnrollmentDto>(ctx, opts);
        if (problemResult != null)
        {
            return problemResult;
        }

        if (!TryParseEnrollmentGuid(id, ctx, opts, out var enrollmentGuid, out var guidProblem))
        {
            return guidProblem!;
        }

        string? ifMatchHeader = ctx.Request.Headers.IfMatch.FirstOrDefault();
        var result = await enrollmentService.PatchEnrollmentGroupAsync(
            callerStudentId,
            enrollmentGuid,
            dto!,
            ifMatchHeader,
            ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return result.ToProblemResult(ctx, opts);
        }

        ctx.Response.Headers.ETag = $"\"v{result.Value!.Version}\"";
        return Results.Ok(result.Value);
    }

    private static async Task<IResult> HandleConfirmEnrollmentAsync(
        string id,
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string callerStudentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        if (!TryParseEnrollmentGuid(id, ctx, opts, out var enrollmentGuid, out var guidProblem))
        {
            return guidProblem!;
        }

        var result = await enrollmentService.ConfirmEnrollmentAsync(callerStudentId, enrollmentGuid, ctx.RequestAborted);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
    }

    private static async Task<IResult> HandleCancelEnrollmentAsync(
        string id,
        HttpContext ctx,
        EnrollmentService.Services.EnrollmentService enrollmentService,
        ServiceOptions opts)
    {
        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string callerStudentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        var (_, bodyProblem, _) = await HttpPayloadHelper.ReadAndValidateOptionalObjectAsync<CancelWebEnrollmentDto>(
            ctx, opts, CancelAllowedFields, CancelAllowedFields);
        if (bodyProblem != null)
        {
            return bodyProblem;
        }

        if (!TryParseEnrollmentGuid(id, ctx, opts, out var enrollmentGuid, out var guidProblem))
        {
            return guidProblem!;
        }

        var result = await enrollmentService.CancelEnrollmentAsync(callerStudentId, enrollmentGuid, ctx.RequestAborted);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
    }

    private static async Task<IResult> HandleStartRegistrationAsync(
        string id,
        HttpContext ctx,
        IBoundedRequestQueue queue,
        EnrollmentWorkerPool workerPool,
        MetricsCollector metrics,
        EnrollmentRequestRepository requestRepo,
        EnrollmentRepository enrollmentRepo,
        RegistrationOperationService registrationOpService,
        IDbConnectionFactory connectionFactory,
        ServiceOptions opts)
    {
        if (workerPool.IsShuttingDown)
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status503ServiceUnavailable,
                "Сервіс завершує роботу",
                "Отримано сигнал SIGTERM (Д1.4). Нові запити не приймаються.",
                "service_shutting_down");
        }

        if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string callerStudentId, out var userHeaderProblem))
        {
            return userHeaderProblem!;
        }

        string? idempotencyKey = null;
        if (ctx.Request.Headers.TryGetValue("Idempotency-Key", out var ikHeader) && !string.IsNullOrWhiteSpace(ikHeader))
        {
            idempotencyKey = ikHeader.ToString().Trim();
            if (idempotencyKey.Length > 128 || idempotencyKey.Contains('\0'))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status400BadRequest,
                    "Некоректний заголовок Idempotency-Key",
                    "Заголовок Idempotency-Key перевищує ліміт 128 символів або містить керуючі NUL-символи.",
                    "invalid_idempotency_key");
            }
        }

        var (_, bodyProblem, canonicalBody) = await HttpPayloadHelper.ReadAndValidateOptionalObjectAsync<JsonElement>(ctx, opts);
        if (bodyProblem != null)
        {
            return bodyProblem;
        }

        if (!TryParseEnrollmentGuid(id, ctx, opts, out var enrollmentGuid, out var guidProblem))
        {
            return guidProblem!;
        }

        if (string.Equals(opts.RegistrationExecutionMode, "kafka_outbox", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleKafkaOutboxRegistrationAsync(
                ctx, enrollmentGuid, idempotencyKey, canonicalBody, registrationOpService, opts);
        }

        return await HandleDpcQueueRegistrationFallbackAsync(
            ctx, callerStudentId, enrollmentGuid, idempotencyKey,
            queue, workerPool, metrics, requestRepo, enrollmentRepo, connectionFactory, opts);
    }

    private static async Task<IResult> HandleKafkaOutboxRegistrationAsync(
        HttpContext ctx,
        Guid enrollmentGuid,
        string? idempotencyKey,
        string? canonicalBody,
        RegistrationOperationService registrationOpService,
        ServiceOptions opts)
    {
        RequestIdentity.TryGetAuthenticatedUser(ctx, out var webUser);

        Guid? testOverrideOpId = null;
        if (opts.AllowTestOverrides &&
            ctx.Request.Headers.TryGetValue("X-Test-Operation-Id", out var testOpHeader) &&
            Guid.TryParse(testOpHeader.ToString().Trim(), out var parsedTestOpId))
        {
            testOverrideOpId = parsedTestOpId;
        }

        var opResult = await registrationOpService.StartRegistrationAsync(
            webUser!,
            enrollmentGuid,
            idempotencyKey,
            canonicalBody,
            ctx.RequestAborted,
            testOverrideOpId);
        if (!opResult.IsSuccess)
        {
            return opResult.ToProblemResult(ctx, opts);
        }

        var opDto = opResult.Value!;
        string opLoc = $"/v1/operations/{opDto.Id}";
        ctx.Response.Headers.Location = opLoc;
        ctx.Response.Headers["Retry-After"] = opts.OperationRetryAfterSeconds.ToString();
        return Results.Accepted(opLoc, opDto);
    }

    private static async Task<IResult> HandleDpcQueueRegistrationFallbackAsync(
        HttpContext ctx,
        string callerStudentId,
        Guid enrollmentGuid,
        string? idempotencyKey,
        IBoundedRequestQueue queue,
        EnrollmentWorkerPool workerPool,
        MetricsCollector metrics,
        EnrollmentRequestRepository requestRepo,
        EnrollmentRepository enrollmentRepo,
        IDbConnectionFactory connectionFactory,
        ServiceOptions opts)
    {
        if (idempotencyKey != null)
        {
            await using var connCheck = await connectionFactory.OpenConnectionAsync(ctx.RequestAborted);
            var existing = await requestRepo.GetByIdempotencyKeyAsync(idempotencyKey, connCheck, ctx.RequestAborted);
            if (existing != null)
            {
                return BuildExistingDpcRequestResponse(ctx, opts, callerStudentId, enrollmentGuid, idempotencyKey, existing);
            }
        }

        var enrollment = await enrollmentRepo.GetEnrollmentByIdAsync(enrollmentGuid, callerStudentId, ctx.RequestAborted);
        if (enrollment == null)
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status404NotFound,
                "Запис не знайдено",
                $"Запис із ідентифікатором '{enrollmentGuid}' не знайдено.",
                "enrollment_not_found");
        }

        if (enrollment.Status != "held")
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status409Conflict,
                "Запис не перебуває у стані held",
                $"Неможливо зареєструвати у відомості запис зі статусом '{enrollment.Status}'. Очікується 'held'.",
                "enrollment_not_held");
        }

        if (!queue.TryReserveSlot())
        {
            metrics.RecordRejected429();
            ctx.Response.Headers["Retry-After"] = "1";
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status429TooManyRequests,
                "Черга запитів переповнена (Backpressure)",
                $"Перевищено місткість обмеженої черги QUEUE_CAPACITY ({opts.QueueCapacity}). Спробуйте повторити запит через 1 секунду.",
                "queue_overflow");
        }

        bool slotConsumedByQueue = false;
        var requestId = Guid.NewGuid();
        string effectiveIdempotencyKey = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? idempotencyKey
            : requestId.ToString("D");
        string payloadFingerprint = $"{callerStudentId}:{enrollment.GroupId}:{enrollmentGuid}";

        var item = new QueuedRequestItem
        {
            Id = requestId,
            StudentId = callerStudentId,
            GroupId = enrollment.GroupId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            IdempotencyKey = effectiveIdempotencyKey,
            RequestPayloadHash = payloadFingerprint,
            EnrollmentId = enrollmentGuid,
            RequestedEnrollmentId = enrollmentGuid,
            EnqueueTimestamp = Stopwatch.GetTimestamp()
        };

        try
        {
            await using (var conn = await connectionFactory.OpenConnectionAsync(ctx.RequestAborted))
            {
                if (!await requestRepo.TryInsertQueuedRequestAsync(item, conn, ctx.RequestAborted))
                {
                    var existingAfterRace = await requestRepo.GetByIdempotencyKeyAsync(effectiveIdempotencyKey, conn, ctx.RequestAborted);
                    if (existingAfterRace != null)
                    {
                        return BuildExistingDpcRequestResponse(ctx, opts, callerStudentId, enrollmentGuid, effectiveIdempotencyKey, existingAfterRace);
                    }

                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status409Conflict,
                        "Конфлікт реєстрації",
                        "Заявку на реєстрацію вже було надіслано раніше.",
                        "registration_conflict");
                }
            }

            workerPool.TrackEnqueued(item.Id);
            if (!metrics.TryEnqueueReservedAndRecordAccepted(queue, item))
            {
                workerPool.UntrackEnqueued(item.Id);
                await using (var conn = await connectionFactory.OpenConnectionAsync(CancellationToken.None))
                {
                    await requestRepo.DeleteRequestAsync(item.Id, conn, CancellationToken.None);
                }
                metrics.RecordRejected429();
                ctx.Response.Headers["Retry-After"] = "1";
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status429TooManyRequests,
                    "Черга запитів переповнена",
                    "Не вдалося розмістити заявку в черзі.",
                    "queue_overflow");
            }

            slotConsumedByQueue = true;

            string locUrl = $"/v1/enrollment-requests/{requestId}";
            ctx.Response.Headers.Location = locUrl;
            return Results.Accepted(locUrl, new EnrollmentAcceptedResponseDto(
                requestId,
                callerStudentId,
                enrollment.GroupId,
                "queued",
                item.CreatedAtUtc));
        }
        finally
        {
            if (!slotConsumedByQueue)
            {
                queue.ReleaseSlot();
            }
        }
    }

    private static IResult BuildExistingDpcRequestResponse(
        HttpContext ctx,
        ServiceOptions opts,
        string callerStudentId,
        Guid enrollmentGuid,
        string idempotencyKey,
        ExistingRequestRecord existing)
    {
        Guid? existingEnrollmentId = existing.EnrollmentId ?? existing.RequestedEnrollmentId;
        string expectedHash = $"{callerStudentId}:{existing.GroupId}:{enrollmentGuid}";

        if (!string.Equals(existing.StudentId, callerStudentId, StringComparison.Ordinal) ||
            existingEnrollmentId != enrollmentGuid ||
            (existing.RequestPayloadHash != null &&
             !string.Equals(existing.RequestPayloadHash, expectedHash, StringComparison.Ordinal)))
        {
            return ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status409Conflict,
                "Конфлікт даних ідемпотентного запиту",
                $"Ідемпотентний ключ '{idempotencyKey}' вже було використано з іншими параметрами.",
                "idempotency_conflict");
        }

        string loc = $"/v1/enrollment-requests/{existing.Id}";
        ctx.Response.Headers.Location = loc;
        return Results.Accepted(loc, new EnrollmentAcceptedResponseDto(
            existing.Id,
            existing.StudentId,
            existing.GroupId,
            existing.Status,
            existing.CreatedAt));
    }

    private static WebStudentDto ToStudentDto(StudentEntity s) => new(
        s.Id,
        s.Email,
        s.FullName,
        s.MaxDisciplines,
        s.ActiveCount,
        s.ActiveEcts,
        EnrollmentDomainRules.MaxSemesterEcts);

    private static bool TryParseLimitQuery(
        HttpContext ctx,
        ServiceOptions opts,
        int defaultLimit,
        int maxLimit,
        out int limit,
        out IResult? problem)
    {
        limit = defaultLimit;
        problem = null;
        if (ctx.Request.Query.TryGetValue("limit", out var limitVals))
        {
            if (string.IsNullOrWhiteSpace(limitVals) ||
                !int.TryParse(limitVals.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) ||
                limit < 1 || limit > maxLimit)
            {
                problem = ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status400BadRequest,
                    "Некоректний параметр limit",
                    $"Параметр limit має бути цілим числом від 1 до {maxLimit} включно.",
                    "invalid_limit");
                return false;
            }
        }
        return true;
    }

    private static bool TryParseEnrollmentGuid(
        string id,
        HttpContext ctx,
        ServiceOptions opts,
        out Guid enrollmentGuid,
        out IResult? problem)
    {
        if (!Guid.TryParse(id, out enrollmentGuid))
        {
            problem = ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status400BadRequest,
                "Некоректний ідентифікатор запису",
                "Параметр id має бути валідним UUID.",
                "invalid_enrollment_id");
            return false;
        }

        problem = null;
        return true;
    }
}
