using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnrollmentService.Http;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Routing;

namespace EnrollmentService.Endpoints;

public static class GatewayWebSocketEndpoints
{
    public static IEndpointRouteBuilder MapGatewayWebSocketEndpoints(this IEndpointRouteBuilder app)
    {
        // Web ЛР5 (О5.1–О5.2) та Web ЛР6 (О6.3):
        // Перевірка Origin та одноразового 30s квитка виконується ДО HTTP 101 Switching Protocols.
        // Значення ?ticket=... ніколи не записується в журнали.
        app.Map("/v1/ws", async (
            HttpContext ctx,
            WsTicketRepository ticketRepo,
            AuthRepository authRepo,
            GatewayConnectionRegistry registry,
            ServiceOptions opts) =>
        {
            if (registry.IsDraining)
            {
                ctx.Response.Headers["Retry-After"] = "1";
                await ProblemDetailsMapper.WriteProblemResponseAsync(
                    ctx, opts,
                    StatusCodes.Status503ServiceUnavailable,
                    "Шлюз завершує роботу",
                    "WebSocket-шлюз отримав сигнал SIGTERM і не приймає нові підключення.",
                    "gateway_draining");
                return;
            }

            string origin = ctx.Request.Headers.Origin.ToString().Trim();
            if (string.IsNullOrWhiteSpace(origin) ||
                !opts.AllowedOrigins.Any(allowed => string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase)))
            {
                StructuredJsonLogger.LogEvent(opts.InstanceId, "ws_handshake_rejected_origin", new Dictionary<string, object?>
                {
                    ["origin"] = string.IsNullOrEmpty(origin) ? null : origin
                });
                await ProblemDetailsMapper.WriteProblemResponseAsync(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Заборонене походження (Origin)",
                    "Заголовок Origin відсутній або не входить до списку дозволених походжень клієнта.",
                    "forbidden_origin");
                return;
            }

            string rawTicket = ctx.Request.Query["ticket"].FirstOrDefault()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawTicket) || rawTicket.Length > 256 || rawTicket.Contains('\0'))
            {
                await ProblemDetailsMapper.WriteProblemResponseAsync(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Недійсний або відсутній квиток WebSocket",
                    "Одноразовий квиток у параметрі ?ticket= відсутній або має некоректний формат.",
                    "invalid_ws_ticket");
                return;
            }

            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                await ProblemDetailsMapper.WriteProblemResponseAsync(
                    ctx, opts,
                    StatusCodes.Status400BadRequest,
                    "Очікується WebSocket Upgrade",
                    "Маршрут /v1/ws приймає виключно WebSocket-підключення.",
                    "websocket_upgrade_required");
                return;
            }

            string ticketHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawTicket))).ToLowerInvariant();
            ConsumedWsTicket? consumed = await ticketRepo.TryConsumeValidTicketAtomicAsync(
                ticketHash,
                opts.InstanceId,
                ctx.RequestAborted);

            if (consumed == null)
            {
                StructuredJsonLogger.LogEvent(opts.InstanceId, "ws_handshake_rejected_ticket", new Dictionary<string, object?>
                {
                    ["reason"] = "missing_expired_used_or_revoked"
                });
                await ProblemDetailsMapper.WriteProblemResponseAsync(
                    ctx, opts,
                    StatusCodes.Status403Forbidden,
                    "Квиток WebSocket недійсний або вже використаний",
                    "Одноразовий квиток прострочений (>30 с), вже використаний на іншому шлюзі або сесію відкликано.",
                    "ws_ticket_rejected");
                return;
            }

            using WebSocket socket = await ctx.WebSockets.AcceptWebSocketAsync();
            Guid connectionId = Guid.NewGuid();

            bool sessionStillActive = !_registrySessionRevoked(registry, consumed.SessionTokenHash)
                && await authRepo.IsSessionActiveAsync(consumed.SessionTokenHash, ctx.RequestAborted);

            if (!sessionStillActive || !registry.TryRegisterConnection(connectionId, consumed.UserId, consumed.SessionTokenHash, socket))
            {
                try
                {
                    await socket.CloseAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Session revoked or gateway shutting down",
                        CancellationToken.None);
                }
                catch
                {
                }
                return;
            }

            StructuredJsonLogger.LogEvent(opts.InstanceId, "ws_connected", new Dictionary<string, object?>
            {
                ["connection_id"] = connectionId.ToString("D"),
                ["user_id"] = consumed.UserId
            });

            try
            {
                string helloJson = JsonSerializer.Serialize(new
                {
                    type = "hello",
                    gateway = opts.InstanceId,
                    user_id = consumed.UserId,
                    connection_id = connectionId.ToString("D"),
                    connected_at = DateTimeOffset.UtcNow.ToString("O")
                });
                await registry.SendTextSequentialAsync(connectionId, helloJson, CancellationToken.None);

                byte[] buffer = new byte[2048];
                while (socket.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    WebSocketReceiveResult recv;
                    try
                    {
                        recv = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ctx.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (WebSocketException)
                    {
                        break;
                    }

                    if (recv.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            if (socket.State == WebSocketState.CloseReceived)
                            {
                                await socket.CloseOutputAsync(
                                    recv.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                    recv.CloseStatusDescription ?? "Closed by client",
                                    CancellationToken.None);
                            }
                        }
                        catch
                        {
                        }
                        break;
                    }
                }
            }
            finally
            {
                registry.UnregisterConnection(connectionId);
                StructuredJsonLogger.LogEvent(opts.InstanceId, "ws_disconnected", new Dictionary<string, object?>
                {
                    ["connection_id"] = connectionId.ToString("D"),
                    ["user_id"] = consumed.UserId
                });
            }
        });

        return app;
    }

    private static bool _registrySessionRevoked(GatewayConnectionRegistry registry, string sessionTokenHash)
        => registry.IsSessionRecentlyRevoked(sessionTokenHash);
}
