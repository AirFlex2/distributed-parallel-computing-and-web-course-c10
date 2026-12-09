using System.Globalization;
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
            CoordinatorRepository repo,
            ServiceOptions opts) =>
        {
            bool includeTest = false;
            if (ctx.Request.Query.TryGetValue("include_isolated_test", out var incVals))
            {
                string? rawInc = incVals.Count == 1 ? incVals[0] : null;
                if (incVals.Count != 1 ||
                    string.IsNullOrEmpty(rawInc) ||
                    rawInc.Contains('\0') ||
                    rawInc.Any(char.IsWhiteSpace) ||
                    !bool.TryParse(rawInc, out bool parsedInc))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр include_isolated_test",
                        "Параметр 'include_isolated_test' має бути логічним значенням (true або false).",
                        "invalid_include_isolated_test");
                }
                includeTest = parsedInc;
            }

            int limit = 100;
            if (ctx.Request.Query.TryGetValue("limit", out var limitVals))
            {
                string? rawLimit = limitVals.Count == 1 ? limitVals[0] : null;
                if (limitVals.Count != 1 ||
                    string.IsNullOrWhiteSpace(rawLimit) ||
                    rawLimit.Contains('\0') ||
                    rawLimit.Any(char.IsWhiteSpace) ||
                    !int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) ||
                    parsedLimit < 1 ||
                    parsedLimit > 500)
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр limit",
                        "Параметр 'limit' має бути цілим числом у діапазоні від 1 до 500.",
                        "invalid_limit");
                }
                limit = parsedLimit;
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
            CoordinatorService coordService,
            ServiceOptions opts) =>
        {
            string scope = "production";
            if (ctx.Request.Query.TryGetValue("scope", out var scopeVals))
            {
                string? rawScope = scopeVals.Count == 1 ? scopeVals[0] : null;
                if (scopeVals.Count != 1 ||
                    (!string.Equals(rawScope, "production", StringComparison.Ordinal) &&
                     !string.Equals(rawScope, "unsafe_test", StringComparison.Ordinal)))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр scope",
                        "Параметр 'scope' має приймати значення 'production' або 'unsafe_test'.",
                        "invalid_scope");
                }
                scope = rawScope!;
            }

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
