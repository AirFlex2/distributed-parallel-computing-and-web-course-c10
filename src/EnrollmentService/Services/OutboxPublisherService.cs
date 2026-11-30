using Confluent.Kafka;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

/// <summary>
/// Окремий процес публікатора Transactional Outbox (Web О4.2, О4.4).
/// Читає неопубліковані події порціями через FOR UPDATE SKIP LOCKED, публікує до Kafka (domain-events)
/// з ключем entity_id та позначає published_at лише після підтвердження брокера.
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
            ["topic"] = _options.KafkaDomainEventsTopic,
            ["batch_size"] = _options.OutboxBatchSize
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                int publishedCount = await PublishNextBatchAsync(producer, cancellationToken);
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
                await Task.Delay(1500, cancellationToken);
            }
        }
    }

    public async Task<int> PublishNextBatchAsync(
        IProducer<string, string> producer,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var batch = await _outboxRepo.LockUnpublishedBatchAsync(
            _options.OutboxBatchSize,
            conn,
            tx,
            cancellationToken);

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
            try
            {
                var delivery = await producer.ProduceAsync(
                    _options.KafkaDomainEventsTopic,
                    new Message<string, string>
                    {
                        Key = evt.EntityId,
                        Value = evt.PayloadJson
                    },
                    cancellationToken);

                if (delivery.Status is PersistenceStatus.Persisted or PersistenceStatus.PossiblyPersisted)
                {
                    publishedIds.Add(evt.EventId);
                    StructuredJsonLogger.LogEvent(_options.InstanceId, "outbox_event_published", new Dictionary<string, object?>
                    {
                        ["event_id"] = evt.EventId.ToString("D"),
                        ["event_type"] = evt.EventType,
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
                throw;
            }
            catch (Exception ex)
            {
                failedIds.Add(evt.EventId);
                lastError = ex.Message;
                StructuredJsonLogger.LogEvent(_options.InstanceId, "outbox_publish_failed", new Dictionary<string, object?>
                {
                    ["event_id"] = evt.EventId.ToString("D"),
                    ["event_type"] = evt.EventType,
                    ["entity_id"] = evt.EntityId,
                    ["error"] = ex.Message
                });
                break;
            }
        }

        if (publishedIds.Count > 0)
        {
            await _outboxRepo.MarkPublishedAsync(publishedIds, DateTimeOffset.UtcNow, conn, tx, cancellationToken);
        }

        if (failedIds.Count > 0)
        {
            await _outboxRepo.RecordPublishFailureAsync(failedIds, lastError ?? "Kafka broker unavailable", conn, tx, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        if (failedIds.Count > 0)
        {
            await Task.Delay(1500, cancellationToken);
        }

        return publishedIds.Count;
    }
}
