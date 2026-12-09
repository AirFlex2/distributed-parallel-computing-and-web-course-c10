using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class WebLab6CompatibilityAndLifecycleTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _baseFactory;

    public WebLab6CompatibilityAndLifecycleTests(WebApplicationFactory<Program> factory)
    {
        _baseFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("ALLOW_TEST_OVERRIDES", "true");
            builder.UseSetting("ENABLE_WORKERS", "false");
        });
    }

    private static async Task<string> LoginAsync(HttpClient client, string login)
    {
        using var resp = await client.PostAsync(
            "/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { login, password = "StudentPass2026!" }), Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private static string FindRepoFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"File not found: {Path.Combine(segments)}");
    }

    [SkippableFact]
    public async Task Web_O61_FeatureFlag_GatesSecondChoiceCreation()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var disabledFactory = _baseFactory.WithWebHostBuilder(b => b.UseSetting("SECOND_CHOICE_ENABLED", "false"));
        using var enabledFactory = _baseFactory.WithWebHostBuilder(b => b.UseSetting("SECOND_CHOICE_ENABLED", "true"));

        using var clientOff = disabledFactory.CreateClient();
        using var fOff = await clientOff.GetAsync("/v1/features");
        Assert.Equal(HttpStatusCode.OK, fOff.StatusCode);
        Assert.Contains("\"second_choice_enabled\":false", await fOff.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        string token = await LoginAsync(clientOff, "student-lr6-1");
        clientOff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var reqOff = new HttpRequestMessage(HttpMethod.Post, "/v1/second-choices");
        reqOff.Headers.Add("Idempotency-Key", "idem-off-" + Guid.NewGuid().ToString("N"));
        reqOff.Content = new StringContent(JsonSerializer.Serialize(new
        {
            primary_group_id = "DISC-LR6-PRIM-FULL",
            second_choice_group_id = "DISC-LR6-SEC-OPEN"
        }), Encoding.UTF8, "application/json");
        using var resOff = await clientOff.SendAsync(reqOff);
        Assert.Equal(HttpStatusCode.Conflict, resOff.StatusCode);
        Assert.Contains("second_choice_disabled", await resOff.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var clientOn = enabledFactory.CreateClient();
        using var fOn = await clientOn.GetAsync("/v1/features");
        Assert.Contains("\"second_choice_enabled\":true", await fOn.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        clientOn.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        string idem = "idem-on-" + Guid.NewGuid().ToString("N");
        using var reqOn = new HttpRequestMessage(HttpMethod.Post, "/v1/second-choices");
        reqOn.Headers.Add("Idempotency-Key", idem);
        reqOn.Content = new StringContent(JsonSerializer.Serialize(new
        {
            primary_group_id = "DISC-LR6-PRIM-FULL",
            second_choice_group_id = "DISC-LR6-SEC-OPEN"
        }), Encoding.UTF8, "application/json");
        using var resOn = await clientOn.SendAsync(reqOn);
        Assert.Equal(HttpStatusCode.Created, resOn.StatusCode);

        using var doc = JsonDocument.Parse(await resOn.Content.ReadAsStringAsync());
        string intentId = doc.RootElement.GetProperty("id").GetString()!;

        // Чистимо тестовий намір за собою
        using var cancelResp = await clientOn.PostAsync($"/v1/second-choices/{intentId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
    }

    [SkippableFact]
    public async Task Web_O62_ClientV1Replay_PassesAgainstV2Api()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        string replayPath = FindRepoFile("docs", "client-v1.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(replayPath));
        var steps = doc.RootElement.GetProperty("steps").EnumerateArray().ToList();
        Assert.True(steps.Count >= 6);

        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(@"
            DELETE FROM enrollment WHERE student_id = 'student-lr6-2';
            UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id = 'student-lr6-2';", conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        using var enabledFactory = _baseFactory.WithWebHostBuilder(b => b.UseSetting("SECOND_CHOICE_ENABLED", "true"));
        using var client = enabledFactory.CreateClient();
        string token = await LoginAsync(client, "student-lr6-2");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var savedIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var savedKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var savedEtags = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            string name = step.GetProperty("name").GetString()!;
            string method = step.GetProperty("method").GetString()!;
            string path = step.GetProperty("path").GetString()!;
            foreach (var kv in savedIds)
            {
                path = path.Replace($"{{{kv.Key}}}", kv.Value, StringComparison.Ordinal);
            }

            using var req = new HttpRequestMessage(new HttpMethod(method), path);
            if (step.TryGetProperty("idempotent", out var idemProp) && idemProp.GetBoolean())
            {
                string k = "v1-compat-" + Guid.NewGuid().ToString("N");
                savedKeys[name] = k;
                req.Headers.Add("Idempotency-Key", k);
            }
            if (step.TryGetProperty("same_key_as", out var sameKeyProp))
            {
                req.Headers.Add("Idempotency-Key", savedKeys[sameKeyProp.GetString()!]);
            }
            if (step.TryGetProperty("if_match_from", out var ifMatchProp))
            {
                req.Headers.TryAddWithoutValidation("If-Match", savedEtags[ifMatchProp.GetString()!]);
            }
            if (step.TryGetProperty("body", out var bodyProp))
            {
                req.Content = new StringContent(bodyProp.GetRawText(), Encoding.UTF8, "application/json");
            }

            using var resp = await client.SendAsync(req);
            int expectedStatus = step.GetProperty("status").GetInt32();
            Assert.Equal(expectedStatus, (int)resp.StatusCode);

            if (resp.Headers.ETag != null)
            {
                savedEtags[name] = resp.Headers.ETag.Tag;
            }

            string raw = await resp.Content.ReadAsStringAsync();
            using var respDoc = JsonDocument.Parse(raw);
            if (step.TryGetProperty("save", out var saveProp))
            {
                savedIds[saveProp.GetString()!] = respDoc.RootElement.GetProperty("id").GetString()!;
            }
            if (step.TryGetProperty("same_id_as", out var sameIdProp))
            {
                Assert.Equal(savedIds[sameIdProp.GetString()!], respDoc.RootElement.GetProperty("id").GetString());
            }
            if (step.TryGetProperty("fields", out var fieldsProp))
            {
                foreach (var f in fieldsProp.EnumerateArray())
                {
                    Assert.True(respDoc.RootElement.TryGetProperty(f.GetString()!, out _));
                }
            }
        }
    }

    [SkippableFact]
    public async Task Web_O62_V1RegistrationRequestedFixture_ProcessedByWorkerNPlus1_WithSideEffectsAndIdempotency()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        string fixturePath = FindRepoFile("docs", "fixtures", "v1-registration-requested.json");
        var v1Node = JsonNode.Parse(await File.ReadAllTextAsync(fixturePath))!.AsObject();
        Assert.Equal("registration.requested", v1Node["event_type"]?.GetValue<string>());
        Assert.Equal(1, v1Node["entity_version"]?.GetValue<int>());
        var dataTemplate = v1Node["data"]!.AsObject();
        // Стара подія v1 не містить полів v2 (зокрема second_choice_group_id)
        Assert.False(dataTemplate.ContainsKey("second_choice_group_id"));

        string studentId = "student-lr6-9";
        string groupId = "DISC-DB-01";
        string disciplineId = "DISC-DB";
        Guid eventId = Guid.NewGuid();
        Guid enrollmentId = Guid.NewGuid();
        Guid operationId = Guid.NewGuid();
        Guid requestId = operationId;

        await using (var setupConn = await TestEnvironment.OpenConnectionAsync())
        await using (var setupCmd = new NpgsqlCommand(@"
            DELETE FROM decanate_roster WHERE student_id = @stud;
            DELETE FROM dpc_applied_effects WHERE student_id = @stud;
            DELETE FROM operations WHERE student_id = @stud;
            DELETE FROM enrollment_requests WHERE student_id = @stud;
            DELETE FROM enrollment WHERE student_id = @stud;
            DELETE FROM notifications WHERE user_id = @stud;
            DELETE FROM user_notification_counters WHERE user_id = @stud;
            UPDATE student SET active_count = 1, active_ects = 4.0 WHERE id = @stud;

            INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
            VALUES (@eid, @stud, @gid, @did, 'held', 1, NOW(), NOW() + INTERVAL '15 minutes');
            INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, execution_channel, enrollment_id)
            VALUES (@rid, @stud, @gid, 'processing', NOW(), 'kafka_outbox', @eid);
            INSERT INTO operations (id, user_id, student_id, enrollment_id, request_id, status)
            VALUES (@op, @stud, @stud, @eid, @rid, 'pending');", setupConn))
        {
            setupCmd.Parameters.AddWithValue("stud", studentId);
            setupCmd.Parameters.AddWithValue("gid", groupId);
            setupCmd.Parameters.AddWithValue("did", disciplineId);
            setupCmd.Parameters.AddWithValue("eid", enrollmentId);
            setupCmd.Parameters.AddWithValue("rid", requestId);
            setupCmd.Parameters.AddWithValue("op", operationId);
            await setupCmd.ExecuteNonQueryAsync();
        }

        // Формуємо реальне v1-повідомлення без жодного нового поля v2
        v1Node["event_id"] = eventId.ToString("D");
        v1Node["entity_id"] = enrollmentId.ToString("D");
        dataTemplate["operation_id"] = operationId.ToString("D");
        dataTemplate["request_id"] = requestId.ToString("D");
        dataTemplate["enrollment_id"] = enrollmentId.ToString("D");
        dataTemplate["user_id"] = studentId;
        dataTemplate["student_id"] = studentId;
        dataTemplate["group_id"] = groupId;
        dataTemplate["discipline_id"] = disciplineId;
        dataTemplate["ects"] = 4.0m;
        string v1Json = v1Node.ToJsonString();

        var stubSimFactory = new StubExternalSimHttpClientFactory($"eff-v1-{operationId:N}".Substring(0, 20));
        using var workerFactory = _baseFactory.WithWebHostBuilder(b =>
            b.UseSetting("SECOND_CHOICE_ENABLED", "true"));
        using var scope = workerFactory.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var worker = new KafkaRegistrationWorkerService(
            sp.GetRequiredService<IDbConnectionFactory>(),
            stubSimFactory,
            sp.GetRequiredService<OperationRepository>(),
            sp.GetRequiredService<OutboxRepository>(),
            sp.GetRequiredService<EnrollmentRepository>(),
            sp.GetRequiredService<EnrollmentRequestRepository>(),
            sp.GetRequiredService<GroupRepository>(),
            sp.GetRequiredService<DecanateRepository>(),
            sp.GetRequiredService<ServiceOptions>());

        try
        {
            // 1. Перша обробка події v1 воркером v2 -> повний предметний ефект
            bool firstOk = await worker.ProcessMessageAsync(v1Json);
            Assert.True(firstOk);
            Assert.Equal(1, stubSimFactory.CallCount);

            await using (var chkConn = await TestEnvironment.OpenConnectionAsync())
            {
                await using (var opCmd = new NpgsqlCommand("SELECT status, effect_id FROM operations WHERE id = @op;", chkConn))
                {
                    opCmd.Parameters.AddWithValue("op", operationId);
                    await using var rd = await opCmd.ExecuteReaderAsync();
                    Assert.True(await rd.ReadAsync());
                    Assert.Equal("succeeded", rd.GetString(0));
                    Assert.False(rd.IsDBNull(1));
                }

                await using (var enrCmd = new NpgsqlCommand("SELECT status FROM enrollment WHERE id = @eid;", chkConn))
                {
                    enrCmd.Parameters.AddWithValue("eid", enrollmentId);
                    Assert.Equal("confirmed", (string?)await enrCmd.ExecuteScalarAsync());
                }

                await using (var rosCmd = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @rid;", chkConn))
                {
                    rosCmd.Parameters.AddWithValue("rid", requestId);
                    Assert.Equal(1L, (long)(await rosCmd.ExecuteScalarAsync() ?? 0L));
                }

                await using (var pmCmd = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM processed_messages WHERE handler_id = 'registration-worker' AND event_id = @evt;", chkConn))
                {
                    pmCmd.Parameters.AddWithValue("evt", eventId);
                    Assert.Equal(1L, (long)(await pmCmd.ExecuteScalarAsync() ?? 0L));
                }

                await using (var notifCmd = new NpgsqlCommand(
                    "SELECT position, kind FROM notifications WHERE operation_id = @op;", chkConn))
                {
                    notifCmd.Parameters.AddWithValue("op", operationId);
                    await using var rd = await notifCmd.ExecuteReaderAsync();
                    Assert.True(await rd.ReadAsync());
                    Assert.True(rd.GetInt64(0) >= 1);
                    Assert.Equal("registration.succeeded", rd.GetString(1));
                }
                await using (var outboxCmd = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM outbox_events WHERE topic = 'notifications' AND partition_key = @stud;", chkConn))
                {
                    outboxCmd.Parameters.AddWithValue("stud", studentId);
                    Assert.True((long)(await outboxCmd.ExecuteScalarAsync() ?? 0L) >= 1L);
                }
            }

            // 2. Повторна доставка тієї самої v1-події (at-least-once replay) -> ідемпотентно без повторного виклику external-sim
            bool replayOk = await worker.ProcessMessageAsync(v1Json);
            Assert.True(replayOk);
            Assert.Equal(1, stubSimFactory.CallCount);

            await using var postConn = await TestEnvironment.OpenConnectionAsync();
            await using var postRos = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @rid;", postConn);
            postRos.Parameters.AddWithValue("rid", requestId);
            Assert.Equal(1L, (long)(await postRos.ExecuteScalarAsync() ?? 0L));
        }
        finally
        {
            await using var cleanConn = await TestEnvironment.OpenConnectionAsync();
            await using var cleanCmd = new NpgsqlCommand(@"
                DELETE FROM outbox_events WHERE entity_id = @eid::text OR partition_key = @stud;
                DELETE FROM processed_messages WHERE event_id = @evt;
                DELETE FROM decanate_roster WHERE student_id = @stud;
                DELETE FROM dpc_applied_effects WHERE student_id = @stud;
                DELETE FROM operations WHERE student_id = @stud;
                DELETE FROM enrollment_requests WHERE student_id = @stud;
                DELETE FROM enrollment WHERE student_id = @stud;
                DELETE FROM notifications WHERE user_id = @stud;
                DELETE FROM user_notification_counters WHERE user_id = @stud;
                UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id = @stud;", cleanConn);
            cleanCmd.Parameters.AddWithValue("stud", studentId);
            cleanCmd.Parameters.AddWithValue("eid", enrollmentId);
            cleanCmd.Parameters.AddWithValue("evt", eventId);
            await cleanCmd.ExecuteNonQueryAsync();
        }
    }

    private sealed class StubExternalSimHttpClientFactory : IHttpClientFactory
    {
        private readonly CountingHandler _handler;

        public StubExternalSimHttpClientFactory(string effectId) => _handler = new CountingHandler(effectId);

        public int CallCount => _handler.CallCount;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);

        private sealed class CountingHandler : HttpMessageHandler
        {
            private readonly string _effectId;
            private int _count;

            public CountingHandler(string effectId) => _effectId = effectId;

            public int CallCount => Volatile.Read(ref _count);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _count);
                string payload = JsonSerializer.Serialize(new
                {
                    status = "accepted",
                    effect_id = _effectId
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            }
        }
    }

    [SkippableFact]
    public async Task Web_O63_ReadinessEndpoint_Returns200WhenHealthy()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var client = _baseFactory.CreateClient();
        using var resp = await client.GetAsync("/ready");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string raw = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"ready\"", raw, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Web_O63_ReadinessEndpoint_WhenDraining_Returns503ProblemDetailsWithRetryAfter()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var drainFactory = _baseFactory.WithWebHostBuilder(b => b.UseSetting("INSTANCE_ID", "app-drain-test"));
        using var client = drainFactory.CreateClient();
        var gatewayRegistry = drainFactory.Services.GetRequiredService<GatewayConnectionRegistry>();
        await gatewayRegistry.BeginShutdownDrainAsync("app-drain-test");

        using var resp = await client.GetAsync("/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        Assert.True(resp.Headers.TryGetValues("Retry-After", out var retryVals) && retryVals.Contains("1"));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("https://urn.c10.edu.ua/problems/service_draining", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(503, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("service_draining", doc.RootElement.GetProperty("error_code").GetString());
        Assert.Equal("draining", doc.RootElement.GetProperty("reason").GetString());
    }

    [SkippableFact]
    public async Task Web_O63_ReadinessEndpoint_WhenDatabaseUnavailable_Returns503ProblemDetailsWithRetryAfter()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        var toggleDb = new ToggleableDbConnectionFactory(new ServiceOptions
        {
            DbConnectionString = TestEnvironment.ConnectionString
        });

        using var failFactory = _baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<IDbConnectionFactory>(toggleDb)));
        using var client = failFactory.CreateClient();
        toggleDb.ShouldFail = true;

        using var resp = await client.GetAsync("/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        Assert.True(resp.Headers.TryGetValues("Retry-After", out var retryVals) && retryVals.Contains("1"));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("https://urn.c10.edu.ua/problems/database_unavailable", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(503, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("database_unavailable", doc.RootElement.GetProperty("error_code").GetString());
        Assert.Equal("database_unavailable", doc.RootElement.GetProperty("reason").GetString());
    }

    private sealed class ToggleableDbConnectionFactory : IDbConnectionFactory
    {
        private readonly NpgsqlConnectionFactory _inner;
        public bool ShouldFail { get; set; }

        public ToggleableDbConnectionFactory(ServiceOptions options) => _inner = new NpgsqlConnectionFactory(options);

        public Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                throw new NpgsqlException("Simulated database unavailability for /ready 503 test.");
            }
            return _inner.OpenConnectionAsync(cancellationToken);
        }
    }
}
