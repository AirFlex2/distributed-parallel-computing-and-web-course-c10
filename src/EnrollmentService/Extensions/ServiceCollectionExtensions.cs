using EnrollmentService.Metrics;
using EnrollmentService.Queues;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using EnrollmentService.Services.Compute;
using EnrollmentService.Services.Processing;

namespace EnrollmentService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInfrastructureServices(
        this IServiceCollection services,
        IConfiguration configuration,
        out ServiceOptions serviceOptions)
    {
        serviceOptions = ServiceOptions.FromConfiguration(configuration);
        services.AddSingleton(serviceOptions);

        var opts = serviceOptions;
        services.AddSingleton<IBoundedRequestQueue>(_ =>
        {
            if (string.Equals(opts.QueueEngine, "system_channel", StringComparison.OrdinalIgnoreCase))
            {
                return new ChannelRequestQueue(opts.QueueCapacity);
            }
            return new MonitorRequestQueue(opts.QueueCapacity);
        });

        services.AddSingleton<DatabaseInitializer>();
        services.AddSingleton<IDbConnectionFactory, NpgsqlConnectionFactory>();

        return services;
    }

    public static IServiceCollection AddRepositories(this IServiceCollection services)
    {
        services.AddSingleton<GroupRepository>();
        services.AddSingleton<StudentRepository>();
        services.AddSingleton<WebIdempotencyRepository>();
        services.AddSingleton<EnrollmentExpirationRepository>();
        services.AddSingleton(sp => new EnrollmentRepository(
            sp.GetRequiredService<IDbConnectionFactory>(),
            sp.GetRequiredService<ServiceOptions>(),
            sp.GetRequiredService<StudentRepository>(),
            sp.GetRequiredService<WebIdempotencyRepository>(),
            sp.GetRequiredService<EnrollmentExpirationRepository>()));
        services.AddSingleton<EnrollmentRequestRepository>();
        services.AddSingleton<DecanateRepository>();
        services.AddSingleton<AuthRepository>();
        services.AddSingleton<OutboxRepository>();
        services.AddSingleton<OperationRepository>();
        services.AddSingleton<SparkReportRepository>();
        services.AddSingleton<WsTicketRepository>();
        services.AddSingleton<NotificationRepository>();
        services.AddSingleton<SecondChoiceRepository>();
        services.AddSingleton<StreamPanelRepository>();
        services.AddSingleton<CoordinatorRepository>();
        return services;
    }

    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddHttpClient("RayDispatcher", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120);
        });
        services.AddSingleton<EnrollmentCreationService>();
        services.AddSingleton<EnrollmentModificationService>();
        services.AddSingleton<EnrollmentQueryService>();
        services.AddSingleton<RosterConfirmationService>();
        services.AddSingleton(sp => new EnrollmentService.Services.EnrollmentService(
            sp.GetRequiredService<EnrollmentCreationService>(),
            sp.GetRequiredService<EnrollmentModificationService>(),
            sp.GetRequiredService<EnrollmentQueryService>(),
            sp.GetRequiredService<RosterConfirmationService>()));
        services.AddSingleton<IWebEnrollmentConfirmationService>(sp => sp.GetRequiredService<EnrollmentService.Services.EnrollmentService>());
        services.AddSingleton<IWebEnrollmentNotifier, WebEnrollmentNotifier>();
        services.AddSingleton<RegistrationOperationService>();
        services.AddSingleton<OutboxPublisherService>();
        services.AddSingleton<ExternalDecanateClient>();
        services.AddSingleton<RegistrationEventHandler>();
        services.AddSingleton(sp => new KafkaRegistrationWorkerService(
            sp.GetRequiredService<RegistrationEventHandler>(),
            sp.GetRequiredService<ServiceOptions>()));
        services.AddSingleton<SparkReportService>();
        services.AddSingleton<ParallelComputeService>();
        services.AddSingleton<WebAuthService>();
        services.AddSingleton<SecondChoiceService>();
        services.AddSingleton<StreamPanelService>();
        services.AddSingleton<CoordinatorGenerationService>();
        services.AddSingleton<SecondChoiceAssignmentService>();
        services.AddSingleton<CoordinatorHistoryService>();
        services.AddSingleton<FencingExperimentService>();
        services.AddSingleton<CoordinatorService>();
        services.AddSingleton<GatewayConnectionRegistry>();
        return services;
    }

    public static IServiceCollection AddWorkerProcessing(
        this IServiceCollection services,
        bool backgroundRunnerMode,
        bool gatewayMode = false)
    {
        services.AddSingleton<RayEffectReceiverService>();
        services.AddSingleton<IRayTaskClient, RayTaskClient>();
        services.AddSingleton<EnrollmentRequestProcessor>();
        services.AddSingleton<IEnrollmentRequestProcessor>(sp => sp.GetRequiredService<EnrollmentRequestProcessor>());
        services.AddSingleton<EnrollmentWorkerPool>();

        if (!backgroundRunnerMode)
        {
            services.AddHostedService(sp => sp.GetRequiredService<EnrollmentWorkerPool>());
            services.AddHostedService<HeldEnrollmentExpirationBackgroundService>();
        }
        else if (gatewayMode)
        {
            services.AddHostedService<GatewayKafkaConsumerService>();
        }

        return services;
    }

    public static IServiceCollection AddObservability(this IServiceCollection services)
    {
        services.AddSingleton<MetricsCollector>();
        return services;
    }
}
