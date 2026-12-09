using EnrollmentService.Http;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class SecondChoiceEndpoints
{
    public static IEndpointRouteBuilder MapSecondChoiceEndpoints(this IEndpointRouteBuilder app)
    {
        // Web ЛР6 (О6.1): Стан прапорця функціональності другого вибору для клієнта та діагностики
        app.MapGet("/v1/features", (ServiceOptions opts) =>
            Results.Ok(new FeatureFlagsDto(opts.SecondChoiceEnabled, opts.InstanceId)));

        // Web ЛР6 (О6.1): Явне збереження наміру другого вибору
        app.MapPost("/v1/second-choices", async (
            HttpContext ctx,
            SecondChoiceService secondChoiceService,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out _, out var authProblem))
            {
                return authProblem!;
            }

            if (!ctx.Request.Headers.TryGetValue("Idempotency-Key", out var ikHeader) || string.IsNullOrWhiteSpace(ikHeader))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status400BadRequest,
                    "Відсутній Idempotency-Key",
                    "Заголовок 'Idempotency-Key' є обов'язковим для POST /v1/second-choices.",
                    "missing_idempotency_key");
            }

            var (dto, payloadError) = await HttpPayloadHelper.ReadAndValidateAsync<CreateSecondChoiceRequestDto>(ctx, opts);
            if (payloadError != null)
            {
                return payloadError;
            }

            RequestIdentity.TryGetAuthenticatedUser(ctx, out var webUser);
            var result = await secondChoiceService.CreateIntentAsync(
                webUser!,
                dto!,
                ikHeader.ToString().Trim(),
                ctx.RequestAborted);
            if (!result.IsSuccess)
            {
                return result.ToProblemResult(ctx, opts);
            }

            string location = $"/v1/second-choices/{result.Value!.Id}";
            ctx.Response.Headers.Location = location;
            return Results.Created(location, result.Value);
        });

        app.MapGet("/v1/second-choices", async (
            HttpContext ctx,
            SecondChoiceRepository repo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string studentId, out var authProblem))
            {
                return authProblem!;
            }

            var items = await repo.ListForStudentAsync(studentId, ctx.RequestAborted);
            return Results.Ok(new SecondChoiceListResponseDto(items.Select(i => i.ToDto(opts.InstanceId)).ToList()));
        });

        app.MapGet("/v1/second-choices/{id}", async (
            string id,
            HttpContext ctx,
            SecondChoiceRepository repo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out string studentId, out var authProblem))
            {
                return authProblem!;
            }

            if (!Guid.TryParse(id, out Guid intentGuid))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Намір другого вибору не знайдено",
                    $"Намір '{id}' не знайдено.",
                    "second_choice_not_found");
            }

            var item = await repo.GetByIdForStudentAsync(intentGuid, studentId, ctx.RequestAborted);
            if (item == null)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Намір другого вибору не знайдено",
                    $"Намір '{id}' не знайдено.",
                    "second_choice_not_found");
            }

            return Results.Ok(item.ToDto(opts.InstanceId));
        });

        app.MapPost("/v1/second-choices/{id}/cancel", async (
            string id,
            HttpContext ctx,
            SecondChoiceService secondChoiceService,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireCallerStudentId(ctx, opts, out _, out var authProblem))
            {
                return authProblem!;
            }

            if (!Guid.TryParse(id, out Guid intentGuid))
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status404NotFound,
                    "Намір другого вибору не знайдено",
                    $"Намір '{id}' не знайдено.",
                    "second_choice_not_found");
            }

            RequestIdentity.TryGetAuthenticatedUser(ctx, out var webUser);
            var result = await secondChoiceService.CancelIntentAsync(webUser!, intentGuid, ctx.RequestAborted);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
        });

        return app;
    }
}
