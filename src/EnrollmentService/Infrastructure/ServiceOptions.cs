using System.Globalization;

namespace EnrollmentService;

public sealed class ServiceOptions
{
    public string InstanceId { get; set; } = "app-a";
    public string DbConnectionString { get; set; } = "Host=localhost;Port=5432;Database=dpc_c10;Username=dpc_user;Password=dpc_password;Maximum Pool Size=50";
    public string ApiAuthToken { get; set; } = "secret-c10-token-2026";
    public int QueueCapacity { get; set; } = 100;
    public int Workers { get; set; } = 3;
    public bool UnsafeMode { get; set; } = false;
    public string ExecutionModel { get; set; } = "async_tasks";
    public string QueueEngine { get; set; } = "custom_monitor";
    public int SlowCallMinMs { get; set; } = 200;
    public int SlowCallMaxMs { get; set; } = 700;
    public bool AllowTestOverrides { get; set; } = false;
    public bool EnableWorkers { get; set; } = true;

    // Web ЛР2 (О2.2 та О2.3): TTL ідемпотентних ключів, пакетне очищення та контрольовані відмови (/faults)
    public int IdempotencyKeyTtlMinutes { get; set; } = 1440;
    public int IdempotencyCleanupBatchSize { get; set; } = 100;
    public bool FaultsEnabled { get; set; } = false;
    public string FaultsDirectory { get; set; } = "/faults";

    // РПО ЛР2 (О2.1–О2.4): параметри математичної моделі інтенсивності потоку заявок C10 λ(t) = B + A·exp(-t/τ)
    public double ComputeModelA { get; set; } = 50.0;
    public double ComputeModelB { get; set; } = 5.0;
    public double ComputeModelTau { get; set; } = 10.0;
    public double ComputeModelT { get; set; } = 60.0;
    public int ComputeWorkerTimeoutMs { get; set; } = 60000;

    // Web ЛР3 (О3.1–О3.3): серверна автентифікація (непрозорі токени) та захист браузерних запитів (CORS)
    public int AuthTokenTtlMinutes { get; set; } = 120;
    public string DemoStudentPassword { get; set; } = "StudentPass2026!";
    public string DemoStaffPassword { get; set; } = "StaffPass2026!";
    public string[] AllowedOrigins { get; set; } = new[]
    {
        "http://localhost:3000",
        "http://127.0.0.1:3000",
        "http://localhost:8081",
        "http://127.0.0.1:8081",
        "http://localhost:8083",
        "http://127.0.0.1:8083"
    };

    // РПО ЛР3 (О3.1–О3.4): Ray-кластер, обмеження кількості незавершених задач (IN_FLIGHT_LIMIT) та внутрішній приймач ефектів
    private int? _inFlightLimit;
    public int InFlightLimit
    {
        get => _inFlightLimit ?? Math.Max(1, Workers);
        set => _inFlightLimit = value > 0 ? value : null;
    }
    public string ResourceMode { get; set; } = "locked";
    public string DpcExecutionBackend { get; set; } = "ray";
    public int ReceiverDelayMs { get; set; } = 0;
    public string RayDispatcherUrl { get; set; } = string.Empty;
    public int RayTaskMaxRetries { get; set; } = 3;
    public string InternalReceiverUrl { get; set; } = "http://app-a:8080/v1/internal/ray-effect-receiver";
    public string InternalReceiverSecret { get; set; } = "c10-internal-ray-secret";

    // Web ЛР4 (О4.1–О4.4): Асинхронні операції, Kafka Transactional Outbox та зовнішній симулятор деканату
    public string KafkaBootstrapServers { get; set; } = "localhost:9094";
    public string KafkaDomainEventsTopic { get; set; } = "domain-events";
    public string KafkaWorkerGroupId { get; set; } = "registration-worker";
    public int OutboxPollIntervalMs { get; set; } = 250;
    public int OutboxBatchSize { get; set; } = 50;
    public string ExternalSimUrl { get; set; } = "http://localhost:8090";
    public int ExternalSimTimeoutMs { get; set; } = 8000;
    public string RegistrationExecutionMode { get; set; } = "kafka_outbox";
    public int OperationRetryAfterSeconds { get; set; } = 2;

    // РПО ЛР4 (О4.2–О4.5): Apache Spark batch-звіт та runner
    public string SparkRunnerUrl { get; set; } = "http://localhost:8095";
    public string SparkDefaultDataset { get; set; } = "main";
    public int SparkDefaultPartitions { get; set; } = 16;

    // Web ЛР5 (О5.1–О5.4): WebSocket-шлюзи, квитки, стрічка сповіщень
    public string KafkaNotificationsTopic { get; set; } = "notifications";
    public string GatewayConsumerGroupId { get; set; } = "gateway-a";
    public int WsTicketTtlSeconds { get; set; } = 30;
    public int LowSeatsThreshold { get; set; } = 5;

    // РПО ЛР5 (О5.1–О5.5): Потокова аналітика Spark Structured Streaming (Kafka enrollments -> panel)
    public string KafkaEnrollmentsTopic { get; set; } = "enrollments";
    public int StreamWatermarkSeconds { get; set; } = 60;
    public string StreamKey { get; set; } = "default";

    // Web ЛР6 (О6.1–О6.4) та РПО ЛР6 (О6.1–О6.3): Другий вибір С10, feature flag, etcd та fencing
    public bool SecondChoiceEnabled { get; set; } = false;
    public string EtcdUrl { get; set; } = "http://etcd:2379";
    public string CoordinatorRoleKey { get; set; } = "/roles/assigner";
    public string CoordinatorRoleName { get; set; } = "assigner";
    public string CoordinatorInternalSecret { get; set; } = "c10-internal-coordinator-secret";
    public bool FencingEnabled { get; set; } = true;

    public static ServiceOptions FromConfiguration(IConfiguration config)
    {
        var options = new ServiceOptions();
        options.InstanceId = FirstNonEmpty(config["INSTANCE_ID"], config["INSTANCE"]) ?? options.InstanceId;
        options.DbConnectionString = config["DB_CONNECTION_STRING"] ?? options.DbConnectionString;

        string? apiAuthToken = config["API_AUTH_TOKEN"]?.Trim();
        string? apiToken = config["API_TOKEN"]?.Trim();
        if (!string.IsNullOrWhiteSpace(apiToken) &&
            (string.IsNullOrWhiteSpace(apiAuthToken) ||
             string.Equals(apiAuthToken, "secret-c10-token-2026", StringComparison.Ordinal)))
        {
            options.ApiAuthToken = apiToken;
        }
        else if (!string.IsNullOrWhiteSpace(apiAuthToken))
        {
            options.ApiAuthToken = apiAuthToken;
        }

        if (int.TryParse(config["QUEUE_CAPACITY"], out var qc)) options.QueueCapacity = qc;
        if (int.TryParse(config["WORKERS"], out var w)) options.Workers = w;
        if (bool.TryParse(config["ALLOW_TEST_OVERRIDES"], out var ato)) options.AllowTestOverrides = ato;

        bool requestedUnsafe = false;
        if (bool.TryParse(config["UNSAFE_MODE"], out var um) && um)
        {
            requestedUnsafe = true;
        }

        string? resourceModeRaw = config["RESOURCE_MODE"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(resourceModeRaw))
        {
            if (resourceModeRaw is not ("locked" or "unprotected"))
            {
                throw new InvalidOperationException(
                    $"Некоректне значення RESOURCE_MODE='{config["RESOURCE_MODE"]}'. Допустимі значення: 'locked' або 'unprotected'.");
            }
            if (string.Equals(resourceModeRaw, "unprotected", StringComparison.Ordinal))
            {
                requestedUnsafe = true;
            }
        }

        options.UnsafeMode = options.AllowTestOverrides && requestedUnsafe;
        options.ResourceMode = options.UnsafeMode ? "unprotected" : "locked";

        options.ExecutionModel = config["EXECUTION_MODEL"] ?? options.ExecutionModel;
        options.QueueEngine = config["QUEUE_ENGINE"] ?? options.QueueEngine;

        if (int.TryParse(config["SLOW_CALL_MIN_MS"], out var minMs)) options.SlowCallMinMs = minMs;
        if (int.TryParse(config["SLOW_CALL_MAX_MS"], out var maxMs)) options.SlowCallMaxMs = maxMs;
        if (bool.TryParse(config["ENABLE_WORKERS"], out var ew)) options.EnableWorkers = ew;

        if (int.TryParse(config["IDEMPOTENCY_KEY_TTL_MINUTES"], out var ttlMin) && ttlMin > 0)
            options.IdempotencyKeyTtlMinutes = ttlMin;
        if (int.TryParse(config["IDEMPOTENCY_CLEANUP_BATCH_SIZE"], out var batchSz) && batchSz > 0)
            options.IdempotencyCleanupBatchSize = batchSz;

        var faultsRaw = config["FAULTS"]?.Trim();
        if (!string.IsNullOrEmpty(faultsRaw))
        {
            options.FaultsEnabled = string.Equals(faultsRaw, "on", StringComparison.OrdinalIgnoreCase)
                || string.Equals(faultsRaw, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(faultsRaw, "1", StringComparison.OrdinalIgnoreCase);
        }

        string? faultsDir = FirstNonEmpty(config["FAULTS_DIR"], config["FAULT_DIR"]);
        if (faultsDir != null)
            options.FaultsDirectory = faultsDir;

        if (double.TryParse(config["COMPUTE_MODEL_A"], NumberStyles.Float, CultureInfo.InvariantCulture, out var modelA) && modelA >= 0)
            options.ComputeModelA = modelA;
        if (double.TryParse(config["COMPUTE_MODEL_B"], NumberStyles.Float, CultureInfo.InvariantCulture, out var modelB) && modelB >= 0)
            options.ComputeModelB = modelB;
        if (double.TryParse(config["COMPUTE_MODEL_TAU"], NumberStyles.Float, CultureInfo.InvariantCulture, out var modelTau) && modelTau > 0)
            options.ComputeModelTau = modelTau;
        if (double.TryParse(config["COMPUTE_MODEL_T"], NumberStyles.Float, CultureInfo.InvariantCulture, out var modelT) && modelT > 0)
            options.ComputeModelT = modelT;
        if (int.TryParse(config["COMPUTE_WORKER_TIMEOUT_MS"], out var workerTimeout) && workerTimeout >= 1000)
            options.ComputeWorkerTimeoutMs = workerTimeout;

        if (int.TryParse(config["AUTH_TOKEN_TTL_MINUTES"], out var authTtl) && authTtl > 0)
            options.AuthTokenTtlMinutes = authTtl;
        if (!string.IsNullOrWhiteSpace(config["DEMO_STUDENT_PASSWORD"]))
            options.DemoStudentPassword = config["DEMO_STUDENT_PASSWORD"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["DEMO_STAFF_PASSWORD"]))
            options.DemoStaffPassword = config["DEMO_STAFF_PASSWORD"]!.Trim();

        var parsedOrigins = new List<string>();
        string? corsRaw = config["CORS_ALLOWED_ORIGINS"];
        if (!string.IsNullOrWhiteSpace(corsRaw))
        {
            parsedOrigins.AddRange(ParseOrigins(corsRaw));
        }

        string? clientOriginRaw = config["CLIENT_ORIGIN"];
        if (!string.IsNullOrWhiteSpace(clientOriginRaw))
        {
            parsedOrigins.AddRange(ParseOrigins(clientOriginRaw));
        }

        if (parsedOrigins.Count > 0)
        {
            options.AllowedOrigins = parsedOrigins
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (int.TryParse(config["IN_FLIGHT_LIMIT"], out var inFlightLimit) && inFlightLimit > 0)
        {
            options.InFlightLimit = inFlightLimit;
        }
        else
        {
            options.InFlightLimit = Math.Max(1, options.Workers);
        }

        string? dpcBackendRaw = config["DPC_EXECUTION_BACKEND"]?.Trim().ToLowerInvariant();
        string? executionRaw = config["EXECUTION"]?.Trim().ToLowerInvariant();
        string? resolvedBackend = null;

        if (!string.IsNullOrEmpty(executionRaw))
        {
            if (executionRaw is not ("local" or "ray"))
            {
                throw new InvalidOperationException(
                    $"Некоректне значення EXECUTION='{config["EXECUTION"]}'. Допустимі значення: 'local' або 'ray'.");
            }
            resolvedBackend = executionRaw;
        }

        if (!string.IsNullOrEmpty(dpcBackendRaw))
        {
            if (dpcBackendRaw is not ("local" or "ray"))
            {
                throw new InvalidOperationException(
                    $"Некоректне значення DPC_EXECUTION_BACKEND='{config["DPC_EXECUTION_BACKEND"]}'. Допустимі значення: 'local' або 'ray'.");
            }
            if (resolvedBackend == null || !string.Equals(dpcBackendRaw, "ray", StringComparison.Ordinal))
            {
                resolvedBackend = dpcBackendRaw;
            }
        }

        if (resolvedBackend != null)
        {
            options.DpcExecutionBackend = resolvedBackend;
        }

        if (int.TryParse(config["RECEIVER_DELAY_MS"], out var receiverDelayMs) && receiverDelayMs >= 0)
            options.ReceiverDelayMs = Math.Min(receiverDelayMs, 30000);

        if (!string.IsNullOrWhiteSpace(config["RAY_DISPATCHER_URL"]))
            options.RayDispatcherUrl = config["RAY_DISPATCHER_URL"]!.Trim().TrimEnd('/');
        if (int.TryParse(config["RAY_TASK_MAX_RETRIES"], out var rayRetries) && rayRetries >= 0)
            options.RayTaskMaxRetries = rayRetries;
        if (!string.IsNullOrWhiteSpace(config["INTERNAL_RECEIVER_URL"]))
            options.InternalReceiverUrl = config["INTERNAL_RECEIVER_URL"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["INTERNAL_RECEIVER_SECRET"]))
            options.InternalReceiverSecret = config["INTERNAL_RECEIVER_SECRET"]!.Trim();

        if (!string.IsNullOrWhiteSpace(config["KAFKA_BOOTSTRAP_SERVERS"]))
            options.KafkaBootstrapServers = config["KAFKA_BOOTSTRAP_SERVERS"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["KAFKA_DOMAIN_EVENTS_TOPIC"]))
            options.KafkaDomainEventsTopic = config["KAFKA_DOMAIN_EVENTS_TOPIC"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["KAFKA_WORKER_GROUP_ID"]))
            options.KafkaWorkerGroupId = config["KAFKA_WORKER_GROUP_ID"]!.Trim();
        if (int.TryParse(config["OUTBOX_POLL_INTERVAL_MS"], out var pollMs) && pollMs >= 25)
            options.OutboxPollIntervalMs = pollMs;
        if (int.TryParse(config["OUTBOX_BATCH_SIZE"], out var outboxBatch) && outboxBatch >= 1)
            options.OutboxBatchSize = outboxBatch;
        if (!string.IsNullOrWhiteSpace(config["EXTERNAL_SIM_URL"]))
            options.ExternalSimUrl = config["EXTERNAL_SIM_URL"]!.Trim().TrimEnd('/');
        if (int.TryParse(config["EXTERNAL_SIM_TIMEOUT_MS"], out var simTimeout) && simTimeout >= 500)
            options.ExternalSimTimeoutMs = simTimeout;

        string? regModeRaw = config["REGISTRATION_EXECUTION_MODE"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(regModeRaw))
        {
            if (regModeRaw is not ("kafka_outbox" or "dpc_queue"))
            {
                throw new InvalidOperationException(
                    $"Некоректне значення REGISTRATION_EXECUTION_MODE='{config["REGISTRATION_EXECUTION_MODE"]}'. Допустимі значення: 'kafka_outbox' або 'dpc_queue'.");
            }
            options.RegistrationExecutionMode = regModeRaw;
        }

        if (int.TryParse(config["OPERATION_RETRY_AFTER_SECONDS"], out var retryAfter) && retryAfter >= 1)
            options.OperationRetryAfterSeconds = retryAfter;

        if (!string.IsNullOrWhiteSpace(config["SPARK_RUNNER_URL"]))
            options.SparkRunnerUrl = config["SPARK_RUNNER_URL"]!.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(config["SPARK_DEFAULT_DATASET"]))
            options.SparkDefaultDataset = config["SPARK_DEFAULT_DATASET"]!.Trim();
        if (int.TryParse(config["SPARK_DEFAULT_PARTITIONS"], out var sparkParts) && sparkParts >= 1)
            options.SparkDefaultPartitions = sparkParts;

        if (!string.IsNullOrWhiteSpace(config["KAFKA_NOTIFICATIONS_TOPIC"]))
            options.KafkaNotificationsTopic = config["KAFKA_NOTIFICATIONS_TOPIC"]!.Trim();
        options.GatewayConsumerGroupId = FirstNonEmpty(config["GROUP_ID"], config["KAFKA_GATEWAY_GROUP_ID"], options.InstanceId) ?? "gateway-a";
        if (int.TryParse(config["WS_TICKET_TTL_SECONDS"], out var wsTtl) && wsTtl >= 1)
            options.WsTicketTtlSeconds = wsTtl;
        if (int.TryParse(config["LOW_SEATS_THRESHOLD"], out var lowSeats) && lowSeats >= 0)
            options.LowSeatsThreshold = lowSeats;

        if (!string.IsNullOrWhiteSpace(config["KAFKA_ENROLLMENTS_TOPIC"]))
            options.KafkaEnrollmentsTopic = config["KAFKA_ENROLLMENTS_TOPIC"]!.Trim();
        if (int.TryParse(config["WATERMARK_SECONDS"], out var wmSec) && wmSec >= 0)
            options.StreamWatermarkSeconds = wmSec;
        if (!string.IsNullOrWhiteSpace(config["STREAM_KEY"]))
            options.StreamKey = config["STREAM_KEY"]!.Trim();

        if (bool.TryParse(config["SECOND_CHOICE_ENABLED"], out var secondChoiceFlag))
            options.SecondChoiceEnabled = secondChoiceFlag;
        else if (string.Equals(config["SECOND_CHOICE_ENABLED"]?.Trim(), "on", StringComparison.OrdinalIgnoreCase))
            options.SecondChoiceEnabled = true;

        if (!string.IsNullOrWhiteSpace(config["ETCD_URL"]))
            options.EtcdUrl = config["ETCD_URL"]!.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(config["COORDINATOR_ROLE_KEY"]))
            options.CoordinatorRoleKey = config["COORDINATOR_ROLE_KEY"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["COORDINATOR_ROLE_NAME"]))
            options.CoordinatorRoleName = config["COORDINATOR_ROLE_NAME"]!.Trim();
        if (!string.IsNullOrWhiteSpace(config["COORDINATOR_INTERNAL_SECRET"]))
            options.CoordinatorInternalSecret = config["COORDINATOR_INTERNAL_SECRET"]!.Trim();

        var fencingRaw = config["FENCING"]?.Trim();
        if (!string.IsNullOrEmpty(fencingRaw))
        {
            bool requestedFencing = string.Equals(fencingRaw, "on", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fencingRaw, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fencingRaw, "1", StringComparison.OrdinalIgnoreCase);
            options.FencingEnabled = options.AllowTestOverrides ? requestedFencing : true;
        }

        bool isProduction = string.Equals(config["ASPNETCORE_ENVIRONMENT"], "Production", StringComparison.OrdinalIgnoreCase)
            || string.Equals(config["DOTNET_ENVIRONMENT"], "Production", StringComparison.OrdinalIgnoreCase);

        if (isProduction && (string.IsNullOrWhiteSpace(options.ApiAuthToken) || string.Equals(options.ApiAuthToken, "secret-c10-token-2026", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "[CRITICAL SECURITY ERROR]: Запуск у виробничому середовищі (Production) зі стандартним або порожнім API_AUTH_TOKEN заборонено. " +
                "Необхідно задати унікальний криптографічно стійкий секрет через конфігурацію виробничого оточення (змінна API_AUTH_TOKEN).");
        }

        return options;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return null;
    }

    private static IEnumerable<string> ParseOrigins(string raw)
        => raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Where(o => !string.Equals(o, "*", StringComparison.Ordinal));
}
