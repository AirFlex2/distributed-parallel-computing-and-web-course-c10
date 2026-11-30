using EnrollmentService.Http;
using EnrollmentService.Services;

namespace EnrollmentService.Endpoints;

public static class OperationEndpoints
{
    public static IEndpointRouteBuilder MapOperationEndpoints(this IEndpointRouteBuilder app)
    {
        // Web ЛР4 (О4.1): Стан асинхронної операції, доступний лише власнику (чужа або відсутня — 404).
        app.MapGet("/v1/operations/{op}", async (
            string op,
            HttpContext ctx,
            RegistrationOperationService opService,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            var result = await opService.GetOperationForOwnerAsync(webUser!, op, ctx.RequestAborted);
            if (!result.IsSuccess)
            {
                return result.ToProblemResult(ctx, opts);
            }

            if (result.Value!.Status is "pending" or "running")
            {
                ctx.Response.Headers["Retry-After"] = opts.OperationRetryAfterSeconds.ToString();
            }

            return Results.Ok(result.Value);
        });

        return app;
    }
}
