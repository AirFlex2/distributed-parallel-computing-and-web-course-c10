using System.Globalization;
using System.Text.RegularExpressions;
using EnrollmentService.Http;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class PanelEndpoints
{
    private static readonly Regex ValidKafkaTopicRegex = new("^[A-Za-z0-9._-]{1,249}$", RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapPanelEndpoints(this IEndpointRouteBuilder app)
    {
        // РПО ЛР5 (О5.2–О5.5): Фіналізовані вікна потокової обробки Spark Structured Streaming
        app.MapGet("/v1/panel", async (
            HttpContext ctx,
            StreamPanelService panelService,
            ServiceOptions opts) =>
        {
            string? streamKey = null;
            if (ctx.Request.Query.TryGetValue("stream_key", out var keyVals))
            {
                string? rawKey = keyVals.Count == 1 ? keyVals[0] : null;
                if (keyVals.Count != 1 ||
                    rawKey == null ||
                    rawKey.Length > 128 ||
                    rawKey.Any(c => c == '\0' || char.IsControl(c)))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр stream_key",
                        "Параметр 'stream_key' має бути одним рядком довжиною до 128 символів без керуючих і NUL-символів.",
                        "invalid_stream_key");
                }
                streamKey = rawKey;
            }

            var result = await panelService.GetStreamPanelAsync(streamKey, ctx.RequestAborted);
            return Results.Ok(result);
        });

        // РПО ЛР5 (О5.5): Незалежний пакетний розрахунок тих самих вікон за подіями Kafka-топіку `enrollments`
        app.MapGet("/v1/panel/batch", async (
            HttpContext ctx,
            StreamPanelService panelService,
            ServiceOptions opts) =>
        {
            string? topic = null;
            if (ctx.Request.Query.TryGetValue("topic", out var topicVals))
            {
                string? rawTopic = topicVals.Count == 1 ? topicVals[0] : null;
                if (topicVals.Count != 1 ||
                    rawTopic == null ||
                    rawTopic.Any(c => c == '\0' || char.IsControl(c)) ||
                    (!string.IsNullOrEmpty(rawTopic) &&
                     (rawTopic is "." or ".." || !ValidKafkaTopicRegex.IsMatch(rawTopic))))
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр topic",
                        "Параметр 'topic' має бути допустимим ім'ям Kafka-топіку.",
                        "invalid_topic");
                }
                topic = rawTopic;
            }

            int? wmSeconds = null;
            if (ctx.Request.Query.TryGetValue("watermark_seconds", out var wmVals))
            {
                string? rawWm = wmVals.Count == 1 ? wmVals[0] : null;
                if (wmVals.Count != 1 ||
                    string.IsNullOrWhiteSpace(rawWm) ||
                    rawWm.Contains('\0') ||
                    rawWm.Any(char.IsWhiteSpace) ||
                    !int.TryParse(rawWm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWm) ||
                    parsedWm < 0)
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр watermark_seconds",
                        "Параметр 'watermark_seconds' має бути цілим невід'ємним числом (>= 0).",
                        "invalid_watermark_seconds");
                }
                wmSeconds = parsedWm;
            }

            var result = await panelService.ComputeBatchPanelFromKafkaAsync(topic, wmSeconds, ctx.RequestAborted);
            return Results.Ok(result);
        });

        return app;
    }
}
