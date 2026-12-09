using Confluent.Kafka;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

/// <summary>
/// Окремий процес публікатора Transactional Outbox (Web О4.2, О4.4, О5.1–О5.2, О6.3, РПО ЛР5).
/// Читає неопубліковані події порціями через FOR UPDATE SKIP LOCKED, маршрутизує в потрібний топік
/// (domain-events, notifications, enrollments) і позначає published_at виключно після підтвердження Kafka.
/// При SIGTERM (О6.3) припиняє взяття нових порцій і дофіксовує підтвердження вже відправлених подій.
/// </summary>
public sealed class OutboxPublisherService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly OutboxRepository _outboxRepo;
    private readonly ServiceOptions _options;

    public OutboxPublisherService(
        IDbConnectionFactory connectionFactory,
        OutboxRepository outboxRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _outboxRepo = outboxRepo;
        _options = options;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var producerConfig = new ProducerConfig
        {
            BootstrapServers = _options.KafkaBootstrapServers,
            ClientId = _options.InstanceId,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageSendMaxRetries = 5,
            RetryBackoffMs = 200,
            MessageTimeoutMs = 5000,
            SocketTimeoutMs = 5000
        };

        using var producer = new ProducerBuilder<string, string>(producerConfig).Build();

        StructuredJsonLogger.LogEvent(_options.InstanceId, "publisher_started", new Dictionary<string, object?>
        {
            ["bootstrap_servers"] = _options.KafkaBootstrapServers,
            ["domain_topic"] = _options.KafkaDomainEventsTopic,
            ["notifications_topic"] = _options.KafkaNotificationsTopic,
            ["enrollments_topic"] = _options.KafkaEnrollmentsTopic,
            ["batch_size"] = _options.OutboxBatchSize
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                int publishedCount = await PublishNextBatchInternalAsync(producer, topicFilter: null, cancellationToken);
                if (publishedCount == 0)
                {
                    await Task.Delay(_options.OutboxPollIntervalMs, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                StructuredJsonLogger.LogEvent(_options.InstanceId, "publisher_loop_error", new Dictionary<string, object?>
                {
                    ["error"] = ex.Message
                });
                try
                {
                    await Task.Delay(1500, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        StructuredJsonLogger.LogEvent(_options.InstanceId, "publisher_stopped", new Dictionary<string, object?>
        {
            ["reason"] = "graceful_shutdown"
        });
    }

    /// <summary>
    /// Публікує наступну порцію доменних подій (domain-events), зберігаючи сумісність з тестами Web ЛР4.
    /// </summary>
    public Task<int> PublishNextBatchAsync(
        IProducer<string, string> producer,
        CancellationToken cancellationToken = default)
        => PublishNextBatchInternalAsync(producer, topicFilter: "domain-events", cancellationToken);

    /// <summary>
    /// Публікує наступну порцію подій (для всіх топіків або вказаного фільтра).
    /// </summary>
    public Task<int> PublishNextBatchAsync(
        IProducer<string, string> producer,
        string? topicFilter,
        CancellationToken cancellationToken = default)
        => PublishNextBatchInternalAsync(producer, topicFilter, cancellationToken);

    private async Task<int> PublishNextBatchInternalAsync(
        IProducer<string, string> producer,
        string? topicFilter,
        CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var batch = await _outboxRepo.LockUnpublishedBatchAsync(
            _options.OutboxBatchSize,
            conn,
            tx,
            cancellationToken,
            topicFilter);

        if (batch.Count == 0)
        {
            await tx.RollbackAsync(cancellationToken);
            return 0;
        }

        // Web О4.4: Керована відмова після вичитування з Outbox, але до відправлення в Kafka
        FaultInjector.MaybeTriggerPublisherBeforeSend(_options, batch[0].EventId, batch.Count);

        var publishedIds = new List<Guid>(batch.Count);
        var failedIds = new List<Guid>();
        string? lastError = null;

        foreach (var evt in batch)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            string targetTopic = evt.Topic switch
            {
                "domain-events" => _options.KafkaDomainEventsTopic,
                "notifications" => _options.KafkaNotificationsTopic,
                "enrollments" => _options.KafkaEnrollmentsTopic,
                _ => evt.Topic
            };
            string key = string.IsNullOrWhiteSpace(evt.PartitionKey) ? evt.EntityId : evt.PartitionKey!;

            try
            {
                // Не перериваємо ProduceAsync посеред очікування брокера на перших мілісекундах SIGTERM — завершуємо поточний запис безпечно
                using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var delivery = await producer.ProduceAsync(
                    targetTopic,
                    new Message<string, string>
                    {
                        Key = key,
                        Value = evt.PayloadJson
                    },
                    sendCts.Token);

                if (delivery.Status == PersistenceStatus.Persisted)
                {
                    publishedIds.Add(evt.EventId);
                    StructuredJsonLogger.LogEvent(_options.InstanceId, "outbox_event_published", new Dictionary<string, object?>
                    {
                        ["event_id"] = evt.EventId.ToString("D"),
                        ["event_type"] = evt.EventType,
                        ["topic"] = targetTopic,
                        ["entity_id"] = evt.EntityId,
                        ["partition"] = delivery.Partition.Value,
                        ["offset"] = delivery.Offset.Value
                    });
                }
                else
                {
                    failedIds.Add(evt.EventId);
                    lastError = $"Kafka persistence status: {delivery.Status}";
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failedIds.Add(evt.EventId);
                lastError = ex.Message;
                StructuredJsonLogger.LogEvent(_options.InstanceId, "outbox_publish_failed", new Dictionary<string, object?>
                {
                    ["event_id"] = evt.EventId.ToString("D"),
                    ["event_type"] = evt.EventType,
                    ["topic"] = targetTopic,
                    ["entity_id"] = evt.EntityId,
                    ["error"] = ex.Message
                });
                break;
            }
        }

        // Важливо для О6.3: якщо частину подій вже підтверджено Kafka до SIGTERM, обов'язково комітимо published_at з CancellationToken.None
        if (publishedIds.Count > 0)
        {
            await _outboxRepo.MarkPublishedAsync(publishedIds, DateTimeOffset.UtcNow, conn, tx, CancellationToken.None);
        }

        if (failedIds.Count > 0)
        {
            await _outboxRepo.RecordPublishFailureAsync(failedIds, lastError ?? "Kafka broker unavailable", conn, tx, CancellationToken.None);
        }

        await tx.CommitAsync(CancellationToken.None);

        if (failedIds.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(1500, cancellationToken);
        }

        return publishedIds.Count;
    }
}
