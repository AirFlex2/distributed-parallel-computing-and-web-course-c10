using Confluent.Kafka;
using EnrollmentService.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace EnrollmentService.Services;

/// <summary>
/// Окремий процес споживача Kafka для подій registration.requested (Web О4.3, О4.4 + інтеграція С10).
/// Делегує предметну обробку RegistrationEventHandler та виконує ручний commit offset ТІЛЬКИ після COMMIT PostgreSQL.
/// </summary>
public sealed class KafkaRegistrationWorkerService
{
    public const string HandlerId = "registration-worker";

    private readonly RegistrationEventHandler _handler;
    private readonly ServiceOptions _options;

    [ActivatorUtilitiesConstructor]
    public KafkaRegistrationWorkerService(RegistrationEventHandler handler, ServiceOptions options)
    {
        _handler = handler;
        _options = options;
    }

    public KafkaRegistrationWorkerService(
        IDbConnectionFactory connectionFactory,
        IHttpClientFactory httpClientFactory,
        OperationRepository operationRepo,
        OutboxRepository outboxRepo,
        EnrollmentRepository enrollmentRepo,
        EnrollmentRequestRepository requestRepo,
        GroupRepository groupRepo,
        DecanateRepository decanateRepo,
        ServiceOptions options)
    {
        _options = options;
        var extClient = new ExternalDecanateClient(httpClientFactory, options);
        _handler = new RegistrationEventHandler(
            connectionFactory,
            extClient,
            operationRepo,
            outboxRepo,
            enrollmentRepo,
            requestRepo,
            groupRepo,
            decanateRepo,
            options);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = _options.KafkaBootstrapServers,
            GroupId = _options.KafkaWorkerGroupId,
            ClientId = _options.InstanceId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            SessionTimeoutMs = 6000,
            HeartbeatIntervalMs = 2000,
            MaxPollIntervalMs = 300000
        };

        StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_worker_started", new Dictionary<string, object?>
        {
            ["bootstrap_servers"] = _options.KafkaBootstrapServers,
            ["topic"] = _options.KafkaDomainEventsTopic,
            ["group_id"] = _options.KafkaWorkerGroupId,
            ["external_sim_url"] = _options.ExternalSimUrl
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            bool drainingStopRequested = false;
            try
            {
                using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
                consumer.Subscribe(_options.KafkaDomainEventsTopic);

                try
                {
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        ConsumeResult<string, string>? result = null;
                        try
                        {
                            result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                        }
                        catch (ConsumeException ex)
                        {
                            bool shouldRecreate = ex.Error.IsFatal ||
                                ex.Error.Code is ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownPartition;
                            StructuredJsonLogger.LogEvent(_options.InstanceId,
                                shouldRecreate ? "kafka_consumer_reconnecting" : "kafka_consume_error",
                                new Dictionary<string, object?>
                                {
                                    ["error"] = ex.Error.Reason,
                                    ["code"] = ex.Error.Code.ToString()
                                });
                            await Task.Delay(1500, cancellationToken);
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

                        // Web О6.3: Завершуємо поточну обробку з бюджетом дренування та комітимо offset ТІЛЬКИ після COMMIT БД.
                        using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                        bool processed = await ProcessMessageAsync(result.Message.Value, drainCts.Token);
                        if (processed)
                        {
                            consumer.Commit(result);
                        }

                        if (cancellationToken.IsCancellationRequested)
                        {
                            StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_worker_draining_completed", new Dictionary<string, object?>
                            {
                                ["partition"] = result.Partition.Value,
                                ["offset"] = result.Offset.Value,
                                ["committed"] = processed
                            });
                            drainingStopRequested = true;
                            break;
                        }
                    }
                }
                finally
                {
                    try
                    {
                        consumer.Close();
                    }
                    catch
                    {
                    }
                }

                if (drainingStopRequested)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                StructuredJsonLogger.LogEvent(_options.InstanceId, "kafka_worker_loop_error", new Dictionary<string, object?>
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
    }

    public Task<bool> ProcessMessageAsync(string messageJson, CancellationToken cancellationToken = default)
        => _handler.ProcessMessageAsync(messageJson, cancellationToken);
}
