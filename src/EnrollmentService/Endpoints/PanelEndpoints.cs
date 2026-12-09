using EnrollmentService.Http;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class PanelEndpoints
{
    public static IEndpointRouteBuilder MapPanelEndpoints(this IEndpointRouteBuilder app)
    {
        // РПО ЛР5 (О5.2–О5.5): Фіналізовані вікна потокової обробки Spark Structured Streaming
        app.MapGet("/v1/panel", async (
            HttpContext ctx,
            StreamPanelService panelService) =>
        {
            string? streamKey = ctx.Request.Query["stream_key"].FirstOrDefault();
            var result = await panelService.GetStreamPanelAsync(streamKey, ctx.RequestAborted);
            return Results.Ok(result);
        });

        // РПО ЛР5 (О5.5): Незалежний пакетний розрахунок тих самих вікон за подіями Kafka-топіку `enrollments`
        app.MapGet("/v1/panel/batch", async (
            HttpContext ctx,
            StreamPanelService panelService) =>
        {
            string? topic = ctx.Request.Query["topic"].FirstOrDefault();
            int? wmSeconds = null;
            if (ctx.Request.Query.TryGetValue("watermark_seconds", out var wmRaw) &&
                int.TryParse(wmRaw.ToString(), out int parsedWm) && parsedWm >= 0)
            {
                wmSeconds = parsedWm;
            }

            var result = await panelService.ComputeBatchPanelFromKafkaAsync(topic, wmSeconds, ctx.RequestAborted);
            return Results.Ok(result);
        });

        return app;
    }
}
