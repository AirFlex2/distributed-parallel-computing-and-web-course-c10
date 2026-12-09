using System.Net.WebSockets;
using System.Text.Json;
using Confluent.Kafka;

namespace EnrollmentService.Services;

/// <summary>
/// Споживач Kafka теми `notifications` для WebSocket-шлюзу (Web ЛР5 О5.1–О5.2).
/// Кожен екземпляр (gateway-a, gateway-b) має ВЛАСНУ consumer group (`GROUP_ID`), тому кожен шлюз
/// отримує всі події сповіщень та відкликів сесій і доставляє їх локальним підключеним сокетам.
/// </summary>
public sealed class GatewayKafkaConsumerService : BackgroundService
{
    private readonly GatewayConnectionRegistry _registry;
    private readonly ServiceOptions _options;

    public GatewayKafkaConsumerService(
        GatewayConnectionRegistry registry,
        ServiceOptions options)
    {
        _registry = registry;
        _options = options;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.Run(() => RunConsumerLoopAsync(stoppingToken), CancellationToken.None);

    private async Task RunConsumerLoopAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = _options.KafkaBootstrapServers,
            GroupId = _options.GatewayConsumerGroupId,
            ClientId = _options.InstanceId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            SessionTimeoutMs = 6000,
            HeartbeatIntervalMs = 2000,
            MaxPollIntervalMs = 300000
        };

        StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_kafka_consumer_starting", new Dictionary<string, object?>
        {
            ["bootstrap_servers"] = _options.KafkaBootstrapServers,
            ["topic"] = _options.KafkaNotificationsTopic,
            ["group_id"] = _options.GatewayConsumerGroupId
        });

        while (!stoppingToken.IsCancellationRequested && !_registry.IsDraining)
        {
            try
            {
                using var consumer = new ConsumerBuilder<string, string>(config).Build();
                consumer.Subscribe(_options.KafkaNotificationsTopic);

                StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_kafka_consumer_started", new Dictionary<string, object?>
                {
                    ["topic"] = _options.KafkaNotificationsTopic,
                    ["group_id"] = _options.GatewayConsumerGroupId
                });

                try
                {
                    while (!stoppingToken.IsCancellationRequested && !_registry.IsDraining)
                    {
                        ConsumeResult<string, string>? result;
                        try
                        {
                            result = consumer.Consume(TimeSpan.FromMilliseconds(250));
                        }
                        catch (ConsumeException ex)
                        {
                            bool shouldRecreate = ex.Error.IsFatal ||
                                ex.Error.Code is ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownPartition;
                            StructuredJsonLogger.LogEvent(_options.InstanceId,
                                shouldRecreate ? "gateway_kafka_consumer_reconnecting" : "gateway_kafka_consume_error",
                                new Dictionary<string, object?>
                                {
                                    ["error"] = ex.Error.Reason,
                                    ["code"] = ex.Error.Code.ToString()
                                });
                            await Task.Delay(1000, stoppingToken);
                            if (shouldRecreate)
                            {
                                break;
                            }
                            continue;
                        }

                        if (result == null || result.IsPartitionEOF || result.Message == null)
                        {
                            continue;
                        }

                        await DispatchKafkaPayloadAsync(result.Message.Value, stoppingToken);
                        consumer.Commit(result);
                    }
                }
                finally
                {
                    try { consumer.Close(); } catch { }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_kafka_loop_error", new Dictionary<string, object?>
                {
                    ["error"] = ex.Message
                });
                try
                {
                    await Task.Delay(1500, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    public async Task DispatchKafkaPayloadAsync(string rawJson, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return;
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        JsonElement data = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
            ? dataEl
            : root;

        string messageType = data.TryGetProperty("message_type", out var mtEl)
            ? (mtEl.GetString() ?? string.Empty)
            : string.Empty;

        if (string.Equals(messageType, "session.revoked", StringComparison.Ordinal))
        {
            string? sessionHash = data.TryGetProperty("session_token_hash", out var shEl) ? shEl.GetString() : null;
            string? userId = data.TryGetProperty("user_id", out var uidEl) ? uidEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(sessionHash))
            {
                int closed = await _registry.CloseSessionConnectionsAsync(
                    sessionHash,
                    WebSocketCloseStatus.PolicyViolation,
                    "Session revoked by logout",
                    cancellationToken);

                StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_session_revoked_handled", new Dictionary<string, object?>
                {
                    ["user_id"] = userId,
                    ["closed_connections"] = closed
                });
            }
            return;
        }

        if (string.Equals(messageType, "notifications.reset", StringComparison.Ordinal))
        {
            string reason = data.TryGetProperty("reason", out var reasonEl) ? (reasonEl.GetString() ?? "admin_reset") : "admin_reset";
            string? resetAt = data.TryGetProperty("reset_at", out var resetAtEl) ? resetAtEl.GetString() : null;
            string payloadJson = JsonSerializer.Serialize(new
            {
                type = "notifications.reset",
                reason,
                reset_at = resetAt
            });

            int notified = await _registry.BroadcastSystemEventToAllAsync(payloadJson, cancellationToken);
            StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_notifications_reset_handled", new Dictionary<string, object?>
            {
                ["group_id"] = _options.GatewayConsumerGroupId,
                ["reason"] = reason,
                ["notified_sockets"] = notified
            });
            return;
        }

        if (string.Equals(messageType, "notification", StringComparison.Ordinal) ||
            (data.TryGetProperty("user_id", out _) && data.TryGetProperty("notification", out _)))
        {
            string? userId = data.TryGetProperty("user_id", out var uidEl) ? uidEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(userId) || !data.TryGetProperty("notification", out var notifEl))
            {
                return;
            }

            string frameJson = notifEl.GetRawText();
            int delivered = await _registry.SendNotificationToUserAsync(userId, frameJson, cancellationToken);

            long pos = notifEl.TryGetProperty("position", out var pEl) && pEl.TryGetInt64(out var pVal) ? pVal : 0L;
            string kind = notifEl.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "") : "";

            StructuredJsonLogger.LogEvent(_options.InstanceId, "gateway_notification_dispatched", new Dictionary<string, object?>
            {
                ["group_id"] = _options.GatewayConsumerGroupId,
                ["user_id"] = userId,
                ["position"] = pos,
                ["kind"] = kind,
                ["delivered_sockets"] = delivered
            });
        }
    }
}
