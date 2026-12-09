using System.Security.Cryptography;
using System.Text;
using EnrollmentService.Http;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class CoordinatorEndpoints
{
    public static IEndpointRouteBuilder MapCoordinatorEndpoints(this IEndpointRouteBuilder app)
    {
        // РПО ЛР6 (О6.1): Поточний власник ролі координатора та покоління з etcd
        app.MapGet("/v1/coordinator", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            var result = await coordService.GetCurrentCoordinatorAsync(ctx.RequestAborted);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
        });

        // РПО ЛР6 (О6.2–О6.3): Транзакційно впорядкована історія реєстрацій поколінь та розподілів
        app.MapGet("/v1/history", async (
            HttpContext ctx,
            CoordinatorRepository repo) =>
        {
            bool includeTest = bool.TryParse(ctx.Request.Query["include_isolated_test"].FirstOrDefault(), out var inc) && inc;
            int limit = 100;
            if (int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), out int l) && l >= 1 && l <= 500)
            {
                limit = l;
            }

            var items = await repo.GetHistoryAsync(includeTest, limit, ctx.RequestAborted);
            return Results.Ok(new
            {
                items = items.Select(h => new
                {
                    seq = h.Seq,
                    event_kind = h.EventKind,
                    role = h.Role,
                    owner = h.Owner,
                    generation = h.Generation,
                    current_registered_generation = h.CurrentRegisteredGeneration,
                    fencing_enabled = h.FencingEnabled,
                    intent_id = h.IntentId?.ToString("D"),
                    request_id = h.RequestId?.ToString("D"),
                    student_id = h.StudentId,
                    target_group_id = h.TargetGroupId,
                    assigned_enrollment_id = h.AssignedEnrollmentId?.ToString("D"),
                    accepted = h.Accepted,
                    reason = h.Reason,
                    is_isolated_test = h.IsIsolatedTest,
                    created_at = h.CreatedAt
                }).ToList()
            });
        });

        // РПО ЛР6 (О6.3): Автоматизована перевірка інваріантів історії та місць
        app.MapGet("/v1/history/check", async (
            HttpContext ctx,
            CoordinatorService coordService) =>
        {
            string scope = ctx.Request.Query["scope"].FirstOrDefault() ?? "production";
            var report = await coordService.CheckHistoryInvariantsAsync(scope, ctx.RequestAborted);
            return Results.Ok(report);
        });

        // Внутрішні маршрути координаторів (API_TOKEN + X-Coordinator-Internal-Secret)
        app.MapPost("/v1/internal/coordinator/register", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            var (req, err) = await HttpPayloadHelper.ReadAndValidateAsync<CoordinatorRegisterRequestDto>(ctx, opts);
            if (err != null)
            {
                return err;
            }

            var res = await coordService.RegisterGenerationAsync(req!, verifyEtcd: true, ctx.RequestAborted);
            return res.IsSuccess ? Results.Ok(res.Value) : res.ToProblemResult(ctx, opts);
        });

        app.MapGet("/v1/internal/coordinator/pending", async (
            HttpContext ctx,
            CoordinatorRepository repo,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            if (!opts.SecondChoiceEnabled)
            {
                return Results.Ok(new { items = Array.Empty<object>() });
            }

            var items = await repo.GetEligiblePendingSecondChoicesAsync(ctx.RequestAborted);
            return Results.Ok(new
            {
                items = items.Select(i => new
                {
                    intent_id = i.IntentId.ToString("D"),
                    request_id = i.RequestId.ToString("D"),
                    student_id = i.StudentId,
                    primary_group_id = i.PrimaryGroupId,
                    target_group_id = i.SecondGroupId,
                    second_discipline_id = i.SecondDisciplineId,
                    ects = i.SecondDisciplineEcts
                }).ToList()
            });
        });

        app.MapPost("/v1/internal/coordinator/assign", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            var (req, err) = await HttpPayloadHelper.ReadAndValidateAsync<CoordinatorAssignRequestDto>(ctx, opts);
            if (err != null)
            {
                return err;
            }

            var res = await coordService.AssignSecondChoiceAsync(req!, ctx.RequestAborted);
            return res.IsSuccess ? Results.Ok(res.Value) : res.ToProblemResult(ctx, opts);
        });

        app.MapPost("/v1/internal/coordinator/sandbox/reset", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            if (!opts.AllowTestOverrides)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Forbidden",
                    "Ізольована пісочниця дозволена лише при ALLOW_TEST_OVERRIDES=true.",
                    "test_override_disabled");
            }

            var result = await coordService.ResetSandboxAsync(ctx.RequestAborted);
            return Results.Ok(result);
        });

        app.MapGet("/v1/internal/coordinator/sandbox/pending", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            if (!opts.AllowTestOverrides)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Forbidden",
                    "Ізольована пісочниця дозволена лише при ALLOW_TEST_OVERRIDES=true.",
                    "test_override_disabled");
            }

            var result = await coordService.GetSandboxPendingAsync(ctx.RequestAborted);
            return Results.Ok(result);
        });

        app.MapPost("/v1/internal/coordinator/sandbox/assign", async (
            HttpContext ctx,
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            if (!VerifyInternalCoordinatorSecret(ctx, opts, out var secretProblem))
            {
                return secretProblem!;
            }

            if (!opts.AllowTestOverrides)
            {
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Forbidden",
                    "Ізольована пісочниця дозволена лише при ALLOW_TEST_OVERRIDES=true.",
                    "test_override_disabled");
            }

            var (req, err) = await HttpPayloadHelper.ReadAndValidateAsync<CoordinatorAssignRequestDto>(ctx, opts);
            if (err != null)
            {
                return err;
            }

            var res = await coordService.AssignSandboxAsync(req!, ctx.RequestAborted);
            return res.IsSuccess ? Results.Ok(res.Value) : res.ToProblemResult(ctx, opts);
        });

        return app;
    }

    private static bool VerifyInternalCoordinatorSecret(
        HttpContext ctx,
        ServiceOptions opts,
        out IResult? problemResult)
    {
        string provided = ctx.Request.Headers["X-Coordinator-Internal-Secret"].FirstOrDefault() ?? string.Empty;
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(opts.CoordinatorInternalSecret));
        if (!CryptographicOperations.FixedTimeEquals(a, b))
        {
            problemResult = ProblemDetailsMapper.CreateProblemResult(
                ctx, opts,
                StatusCodes.Status403Forbidden,
                "Forbidden",
                "Недійсний внутрішній секрет координатора X-Coordinator-Internal-Secret.",
                "invalid_coordinator_secret");
            return false;
        }

        problemResult = null;
        return true;
    }
}
