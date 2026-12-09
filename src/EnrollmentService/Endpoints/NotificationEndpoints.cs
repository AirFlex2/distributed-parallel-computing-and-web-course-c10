using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EnrollmentService.Http;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        // Web ЛР5 (О5.1): Видача одноразового квитка WebSocket (строк дії 30 с, без передавання токена в URL)
        app.MapPost("/v1/ws-tickets", async (
            HttpContext ctx,
            WsTicketRepository ticketRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            byte[] randBytes = RandomNumberGenerator.GetBytes(32);
            string rawTicket = "wst_" + Convert.ToBase64String(randBytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
            string ticketHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawTicket))).ToLowerInvariant();
            DateTimeOffset expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(opts.WsTicketTtlSeconds, 5, 120));

            await ticketRepo.CreateTicketAsync(
                ticketHash,
                webUser!.UserId,
                webUser.TokenHash,
                expiresAt,
                ctx.RequestAborted);

            StructuredJsonLogger.LogEvent(opts.InstanceId, "ws_ticket_issued", new Dictionary<string, object?>
            {
                ["user_id"] = webUser.UserId,
                ["expires_at"] = expiresAt.UtcDateTime.ToString("O")
            });

            return Results.Created("/v1/ws", new WsTicketResponseDto(rawTicket, expiresAt));
        });

        // Web ЛР5 (О5.3): Стрічка сповіщень поточного користувача після позиції after у зростаючому порядку
        app.MapGet("/v1/me/notifications", async (
            HttpContext ctx,
            NotificationRepository notificationRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            long after = 0;
            if (ctx.Request.Query.TryGetValue("after", out var afterVals) && !string.IsNullOrWhiteSpace(afterVals))
            {
                if (!long.TryParse(afterVals.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out after) || after < 0)
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр after",
                        "Параметр after має бути невід'ємним цілим числом.",
                        "invalid_after_cursor");
                }
            }

            int limit = 20;
            if (ctx.Request.Query.TryGetValue("limit", out var limitVals) && !string.IsNullOrWhiteSpace(limitVals))
            {
                if (!int.TryParse(limitVals.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > 50)
                {
                    return ProblemDetailsMapper.CreateProblemResult(
                        ctx, opts,
                        StatusCodes.Status400BadRequest,
                        "Некоректний параметр limit",
                        "Параметр limit має бути цілим числом у діапазоні 1..50.",
                        "invalid_limit");
                }
            }

            var items = await notificationRepo.ListAfterAsync(webUser!.UserId, after, limit, ctx.RequestAborted);
            return Results.Ok(new NotificationFeedResponseDto(items));
        });

        // Web ЛР5 (О5.3): Поточна найбільша зафіксована позиція стрічки користувача
        app.MapGet("/v1/me/notifications/head", async (
            HttpContext ctx,
            NotificationRepository notificationRepo,
            ServiceOptions opts) =>
        {
            if (!RequestIdentity.TryRequireAuthenticatedUser(ctx, opts, out var webUser, out var authProblem))
            {
                return authProblem!;
            }

            long head = await notificationRepo.GetHeadPositionAsync(webUser!.UserId, ctx.RequestAborted);
            return Results.Ok(new NotificationHeadResponseDto(head));
        });

        return app;
    }
}
