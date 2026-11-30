using System.Text.Json;
using EnrollmentService.Http;
using EnrollmentService.Services;

namespace EnrollmentService.Endpoints;

public static class ReportEndpoints
{
    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        // РПО ЛР4 (О4.2): Запуск пакетного звіту Apache Spark через API (202 Accepted)
        app.MapPost("/v1/reports/main/refresh", async (
            HttpContext ctx,
            SparkReportService reportService,
            ServiceOptions opts) =>
        {
            SparkReportRefreshRequestDto? req = null;
            using (var reader = new StreamReader(ctx.Request.Body, leaveOpen: true))
            {
                string rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    try
                    {
                        req = JsonSerializer.Deserialize<SparkReportRefreshRequestDto>(rawBody);
                    }
                    catch (JsonException)
                    {
                        return ProblemDetailsMapper.CreateProblemResult(
                            ctx, opts,
                            StatusCodes.Status400BadRequest,
                            "Некоректний JSON",
                            "Не вдалося розібрати параметри запуску звіту.",
                            "invalid_json");
                    }
                }
            }

            req ??= new SparkReportRefreshRequestDto();
            if (string.IsNullOrWhiteSpace(req.Dataset) && ctx.Request.Query.TryGetValue("dataset", out var qDataset))
            {
                req.Dataset = qDataset.ToString();
            }
            if (string.IsNullOrWhiteSpace(req.Mode) && ctx.Request.Query.TryGetValue("mode", out var qMode))
            {
                req.Mode = qMode.ToString();
            }
            if (!req.Partitions.HasValue && ctx.Request.Query.TryGetValue("partitions", out var qParts) && int.TryParse(qParts, out int parsedParts))
            {
                req.Partitions = parsedParts;
            }
            if (!req.SaltBuckets.HasValue && ctx.Request.Query.TryGetValue("salt_buckets", out var qSalt) && int.TryParse(qSalt, out int parsedSalt))
            {
                req.SaltBuckets = parsedSalt;
            }

            var result = await reportService.RefreshReportAsync(req, ctx.RequestAborted);
            if (!result.IsSuccess)
            {
                return result.ToProblemResult(ctx, opts);
            }

            ctx.Response.Headers.Location = "/v1/reports/main";
            return Results.Accepted("/v1/reports/main", result.Value);
        });

        // РПО ЛР4 (О4.2): Отримання стану та результату пакетного звіту (узгоджено між app-a та app-b через PostgreSQL)
        app.MapGet("/v1/reports/main", async (
            HttpContext ctx,
            SparkReportService reportService,
            ServiceOptions opts) =>
        {
            var result = await reportService.GetMainReportAsync(ctx.RequestAborted);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
        });

        // РПО ЛР4 (О4.3): Незалежний еталонний розрахунок того самого звіту без Spark
        app.MapGet("/v1/reports/main/reference", async (
            HttpContext ctx,
            SparkReportService reportService,
            ServiceOptions opts) =>
        {
            string? dataset = ctx.Request.Query.TryGetValue("dataset", out var qDataset)
                ? qDataset.ToString()
                : null;
            var result = await reportService.GetReferenceReportAsync(dataset, ctx.RequestAborted);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemResult(ctx, opts);
        });

        return app;
    }
}
