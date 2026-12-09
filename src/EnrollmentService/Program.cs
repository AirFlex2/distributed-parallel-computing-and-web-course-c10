using System.Runtime.InteropServices;
using EnrollmentService;
using EnrollmentService.Endpoints;
using EnrollmentService.Extensions;
using EnrollmentService.Http;
using EnrollmentService.Services;
using EnrollmentService.Services.Compute;

// РПО ЛР2 (О2.1, О2.4): Якщо процес запущено як дочірній воркер обчислення інтеграла (--compute-worker),
// виконуємо чисельне інтегрування на виділеному піддіапазоні та завершуємо процес без старту веб-сервера Kestrel.
if (args.Length > 0 && string.Equals(args[0], ComputeWorkerProcess.WorkerArgFlag, StringComparison.Ordinal))
{
    int exitCode = ComputeWorkerProcess.Run(args);
    Environment.Exit(exitCode);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Прибираємо стандартний багаторядковий текстовий логер ASP.NET Core:
// усі HTTP-запити та події життєвого циклу (міграції, старт воркерів, SIGTERM) пишуться
// через StructuredJsonLogger рівно одним рядком JSON у stdout (О1.6 Web, Д1.4 РПО).
builder.Logging.ClearProviders();

builder.Services.Configure<HostOptions>(opts =>
{
    opts.ShutdownTimeout = TimeSpan.FromSeconds(55);
});

bool migrateOnly = args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase);
bool publisherMode = args.Contains("--publisher", StringComparer.OrdinalIgnoreCase);
bool workerMode = args.Contains("--worker", StringComparer.OrdinalIgnoreCase);
bool gatewayMode = args.Contains("--gateway", StringComparer.OrdinalIgnoreCase);
bool backgroundRunnerMode = migrateOnly || publisherMode || workerMode || gatewayMode;

builder.Services
    .AddInfrastructureServices(builder.Configuration, out var serviceOptions)
    .AddRepositories()
    .AddApplicationServices()
    .AddWorkerProcessing(backgroundRunnerMode, gatewayMode)
    .AddObservability();

// П. 3 (Д1.4): Замінюємо стандартний ConsoleLifetime на no-op реалізацію, щоб Kestrel
// НЕ зупинявся завчасно при SIGTERM і не спричиняв 502 у балансувальника Nginx.
// Сигнали обробляються нашим власним PosixSignalRegistration, нові запити отримують 503,
// а StopApplication() викликається тільки після повного спустошення черги воркерів.
builder.Services.AddSingleton<IHostLifetime, DisabledConsoleLifetime>();

// Web ЛР3 (О3.3): Явна заборона AllowAnyOrigin (*); дозволено виключно явно задані origin клієнта
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(serviceOptions.AllowedOrigins)
              .WithHeaders("Content-Type", "Authorization", "Idempotency-Key", "X-Request-ID", "If-Match", "traceparent", "X-User-Id")
              .WithMethods("GET", "POST", "PATCH", "OPTIONS")
              .WithExposedHeaders("X-Request-ID", "X-Instance-Id", "X-Trace-Id", "Location", "Retry-After", "ETag"));
});

var app = builder.Build();

// Застосування версіонованих SQL-міграцій із таблицею schema_migrations
using (var scope = app.Services.CreateScope())
{
    var dbInit = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await dbInit.InitializeAsync();
    var authService = scope.ServiceProvider.GetRequiredService<EnrollmentService.Services.WebAuthService>();
    await authService.SyncConfiguredDemoPasswordsAsync();
}

if (migrateOnly)
{
    return;
}

if (publisherMode || workerMode)
{
    using var workerCts = new CancellationTokenSource();
    var regs = new List<IDisposable>();
    try
    {
        regs.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            workerCts.Cancel();
        }));
        regs.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            workerCts.Cancel();
        }));
    }
    catch (PlatformNotSupportedException)
    {
    }

    if (publisherMode)
    {
        var publisher = app.Services.GetRequiredService<OutboxPublisherService>();
        await publisher.RunAsync(workerCts.Token);
    }
    else
    {
        var kafkaWorker = app.Services.GetRequiredService<KafkaRegistrationWorkerService>();
        await kafkaWorker.RunAsync(workerCts.Token);
    }

    GC.KeepAlive(regs);
    foreach (var r in regs) r.Dispose();
    return;
}

// П. 3 (Д1.4, О6.3): Перехоплення SIGTERM/SIGINT через PosixSignalRegistration.
// Для API: Kestrel не припиняє роботу завчасно, а продовжує відповідати 503 на /ready і нові змінні запити,
// поки активні задачі дообробляються, після чого викликається StopApplication().
// Для Gateway: /ready -> 503, відкриті WebSocket закриваються кодом 1012, після чого шлюз завершує роботу.
var workerPool = app.Services.GetRequiredService<EnrollmentWorkerPool>();
var gatewayRegistry = app.Services.GetRequiredService<GatewayConnectionRegistry>();
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var signalRegistrations = new List<IDisposable>();
try
{
    void HandleShutdownSignal(PosixSignalContext ctx)
    {
        ctx.Cancel = true;
        if (gatewayMode)
        {
            _ = Task.Run(async () =>
            {
                await gatewayRegistry.BeginShutdownDrainAsync(serviceOptions.InstanceId);
                await Task.Delay(1500);
                lifetime.StopApplication();
            });
        }
        else
        {
            workerPool.InitiateShutdown();
        }
    }

    signalRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, HandleShutdownSignal));
    signalRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, HandleShutdownSignal));
}
catch (PlatformNotSupportedException)
{
    // Fallback для платформ без підтримки POSIX-сигналів
}

// Конвеєр проміжного ПЗ (Middleware)
// 1. RequestIdentityMiddleware стоїть найпершим: фіксує X-Request-ID, X-Trace-Id та записує
//    рівно один JSON-рядок логу для абсолютно КОЖНОГО запиту, включно з CORS preflight OPTIONS (О1.6).
app.UseMiddleware<RequestIdentityMiddleware>();

// 2. UseCors стоїть після RequestIdentityMiddleware, обробляючи preflight OPTIONS-запити
//    та проставляючи заголовки Access-Control-* (О1.6, О3.3).
app.UseCors();

// 3. Обробка статусних кодів без тіла відповіді (невідомий шлях 404, непідтримуваний метод 405)
//    у форматі RFC 9457 Problem Details (О1.3).
app.UseStatusCodePages(async scContext =>
{
    var context = scContext.HttpContext;
    var opts = context.RequestServices.GetRequiredService<ServiceOptions>();
    int status = context.Response.StatusCode;

    if (status == StatusCodes.Status404NotFound)
    {
        await ProblemDetailsMapper.WriteProblemResponseAsync(
            context, opts,
            StatusCodes.Status404NotFound,
            "Маршрут не знайдено",
            $"Запитуваний шлях '{context.Request.Path}' не існує на сервері.",
            "route_not_found");
    }
    else if (status == StatusCodes.Status405MethodNotAllowed)
    {
        await ProblemDetailsMapper.WriteProblemResponseAsync(
            context, opts,
            StatusCodes.Status405MethodNotAllowed,
            "HTTP-метод не підтримується",
            $"HTTP-метод '{context.Request.Method}' не дозволений для шляху '{context.Request.Path}'.",
            "method_not_allowed");
    }
});

app.UseMiddleware<GracefulShutdownMiddleware>();
app.UseMiddleware<BearerAuthMiddleware>();

if (gatewayMode)
{
    app.UseWebSockets(new WebSocketOptions
    {
        KeepAliveInterval = TimeSpan.FromSeconds(25)
    });
    app.MapDiagnosticsEndpoints();
    app.MapGatewayWebSocketEndpoints();
}
else
{
    // Реєстрація модульних HTTP-маршрутів
    app.MapDiagnosticsEndpoints();
    app.MapAuthEndpoints();
    app.MapNotificationEndpoints();
    app.MapEnrollmentEndpoints();
    app.MapSecondChoiceEndpoints();
    app.MapOperationEndpoints();
    app.MapEnrollmentRequestEndpoints();
    app.MapGroupEndpoints();
    app.MapAdminEndpoints();
    app.MapComputeEndpoints();
    app.MapReportEndpoints();
    app.MapPanelEndpoints();
    app.MapCoordinatorEndpoints();
    app.MapInternalReceiverEndpoints();
}

app.Run();

GC.KeepAlive(signalRegistrations);
foreach (var reg in signalRegistrations)
{
    reg.Dispose();
}

public sealed class DisabledConsoleLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public partial class Program { }
