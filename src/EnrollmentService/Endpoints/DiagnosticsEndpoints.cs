using EnrollmentService.Http;
using EnrollmentService.Metrics;
using EnrollmentService.Queues;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class DiagnosticsEndpoints
{
    public static IEndpointRouteBuilder MapDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/", (ServiceOptions opts) => Results.Ok(new
        {
            service = "C10 Enrollment Service (Web + DPC, Labs 1-4)",
            instance_id = opts.InstanceId,
            endpoints = new
            {
                health = "/health",
                metrics = "/metrics",
                auth_login = "/v1/auth/login",
                auth_logout = "/v1/auth/logout",
                me = "/v1/me",
                disciplines = "/v1/disciplines",
                enrollments = "/v1/enrollments",
                operations = "/v1/operations/{op}",
                enrollment_requests = "/v1/enrollment-requests",
                group_seats = "/v1/group-seats",
                decanate_roster = "/v1/decanate-roster",
                compute = "/v1/compute",
                reports = "/v1/reports/main"
            },
            client = "http://localhost:3000"
        }));

        // ПУНКТ О1.6 (Web) та О1.2 (РПО): Службовий маршрут перевірки живучості GET /health
        app.MapGet("/health", (EnrollmentWorkerPool workerPool, GatewayConnectionRegistry gatewayRegistry, IBoundedRequestQueue queue, ServiceOptions opts) =>
        {
            bool shuttingDown = workerPool.IsShuttingDown || gatewayRegistry.IsDraining;
            return Results.Ok(new
            {
                status = shuttingDown ? "shutting_down" : "ok",
                instance_id = opts.InstanceId,
                instance = opts.InstanceId,
                timestamp_utc = DateTimeOffset.UtcNow,
                queue_length = queue.Count,
                queue_capacity = queue.Capacity,
                allow_test_overrides = opts.AllowTestOverrides
            });
        });

        // Web ЛР6 (О6.3): Маршрут готовності приймати запити GET /ready (окремо від /health)
        // Повертає 200 OK коли БД доступна і процес не завершується, та 503 після SIGTERM або недоступності БД.
        app.MapGet("/ready", async (
            HttpContext ctx,
            Repositories.IDbConnectionFactory connectionFactory,
            EnrollmentWorkerPool workerPool,
            GatewayConnectionRegistry gatewayRegistry,
            ServiceOptions opts) =>
        {
            if (workerPool.IsShuttingDown || gatewayRegistry.IsDraining)
            {
                ctx.Response.Headers["Retry-After"] = "1";
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status503ServiceUnavailable,
                    "Service Unavailable",
                    "Екземпляр завершує роботу і не приймає новий трафік.",
                    "service_draining",
                    new Dictionary<string, object?>
                    {
                        ["reason"] = "draining",
                        ["instance"] = opts.InstanceId
                    });
            }

            try
            {
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                pingCts.CancelAfter(TimeSpan.FromSeconds(2));
                await using var conn = await connectionFactory.OpenConnectionAsync(pingCts.Token);
                await using var cmd = new Npgsql.NpgsqlCommand("SELECT 1;", conn);
                await cmd.ExecuteScalarAsync(pingCts.Token);
                return Results.Ok(new { status = "ready", instance = opts.InstanceId });
            }
            catch
            {
                ctx.Response.Headers["Retry-After"] = "1";
                return ProblemDetailsMapper.CreateProblemResult(
                    ctx, opts,
                    StatusCodes.Status503ServiceUnavailable,
                    "Service Unavailable",
                    "База даних PostgreSQL тимчасово недоступна.",
                    "database_unavailable",
                    new Dictionary<string, object?>
                    {
                        ["reason"] = "database_unavailable",
                        ["instance"] = opts.InstanceId
                    });
            }
        });

        // ПУНКТ О1.5 та Д1.2 (РПО): Службовий маршрут GET /metrics (JSON)
        app.MapGet("/metrics", (
            MetricsCollector metrics,
            IBoundedRequestQueue queue,
            ServiceOptions opts,
            EnrollmentWorkerPool pool) =>
        {
            var snapshot = metrics.BuildMetricsSnapshot(queue.Count, opts, pool.IsShuttingDown);
            return Results.Ok(snapshot);
        });

        return app;
    }
}
