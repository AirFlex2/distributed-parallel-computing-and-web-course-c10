using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class WebLab4AsyncOutboxTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _baseFactory;

    public WebLab4AsyncOutboxTests(WebApplicationFactory<Program> factory)
    {
        _baseFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("REGISTRATION_EXECUTION_MODE", "kafka_outbox");
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", "localhost:9094");
            builder.UseSetting("EXTERNAL_SIM_URL", "http://localhost:8090");
            builder.UseSetting("ALLOW_TEST_OVERRIDES", "true");
            builder.UseSetting("ENABLE_WORKERS", "false");
        });
    }

    private static async Task<bool> IsPostgresAndKafkaAndSimReadyAsync()
    {
        if (!await TestEnvironment.IsDatabaseAvailableAsync())
        {
            return false;
        }

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", 9094).WaitAsync(TimeSpan.FromMilliseconds(800));
        }
        catch
        {
            return false;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var resp = await http.GetAsync("http://localhost:8090/health");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task EnsureTestStudentAndGroupAsync(
        string studentId,
        string groupId,
        string discId,
        int seats = 5,
        int available = 5)
    {
        await using var conn = await TestEnvironment.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
            VALUES (@studId, @email, @studName, 5, 0, 0.0)
            ON CONFLICT (id) DO UPDATE SET max_disciplines = 5, active_count = 0, active_ects = 0.0;

            INSERT INTO discipline (id, code, title, ects, is_test_only)
            VALUES (@discId, 'CODE-' || @discId, 'Lab4 Test ' || @discId, 3.0, TRUE)
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO discipline_group (id, discipline_id, group_code, seats, available, opens_at, closes_at, university_tz, closed, dpc_sandbox_enabled)
            VALUES (@grpId, @discId, 'GC-' || @grpId, @seats, @available, NOW() - INTERVAL '1 day', NOW() + INTERVAL '1 day', 'Europe/Kyiv', FALSE, TRUE)
            ON CONFLICT (id) DO UPDATE SET seats = @seats, available = @available, closed = FALSE;", conn);
        cmd.Parameters.AddWithValue("studId", studentId);
        cmd.Parameters.AddWithValue("email", $"{studentId}@test.local");
        cmd.Parameters.AddWithValue("studName", $"Lab4 Student {studentId}");
        cmd.Parameters.AddWithValue("discId", discId);
        cmd.Parameters.AddWithValue("grpId", groupId);
        cmd.Parameters.AddWithValue("seats", seats);
        cmd.Parameters.AddWithValue("available", available);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> LoginAsync(HttpClient client, string studentId)
    {
        var resp = await client.PostAsync(
            "/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { login = studentId, password = "StudentPass2026!" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        string token = doc.RootElement.GetProperty("access_token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    private static async Task CreateTopicAsync(string topicName)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = "localhost:9094" }).Build();
        try
        {
            await admin.CreateTopicsAsync(new[]
            {
                new TopicSpecification { Name = topicName, NumPartitions = 1, ReplicationFactor = 1 }
            });
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
        {
        }
    }

    private static double SimDraw(Guid opId, int attempt)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"42/{opId:D}/{attempt}"));
        ulong hi = BinaryPrimitives.ReadUInt64BigEndian(digest.AsSpan(0, 8));
        return hi / 18446744073709551616.0;
    }

    private static Guid FindDeterministicOpId(Func<Guid, bool> predicate)
    {
        byte[] baseBytes = Guid.NewGuid().ToByteArray();
        for (uint i = 1; i < 100000; i++)
        {
            BitConverter.GetBytes(i).CopyTo(baseBytes, 0);
            var candidate = new Guid(baseBytes);
            if (predicate(candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("Unable to find matching deterministic operation UUID");
    }

    [SkippableFact]
    public async Task Web_O41_AsyncOperation_AuthOwnership_IdempotencyAcrossInstances_And_DuplicateActiveGuard()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL is not accessible.");

        string stud1 = $"student-e2e-o41-1-{Guid.NewGuid():N}"[..28];
        string stud2 = $"student-e2e-o41-2-{Guid.NewGuid():N}"[..28];
        string grp = $"GRP-E2E-O41-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-O41-{Guid.NewGuid():N}"[..24];

        try
        {
            await EnsureTestStudentAndGroupAsync(stud1, grp, disc, seats: 5, available: 5);
            await EnsureTestStudentAndGroupAsync(stud2, grp, disc, seats: 5, available: 5);

            using var factoryA = _baseFactory.WithWebHostBuilder(b => b.UseSetting("INSTANCE_ID", "app-a"));
            using var factoryB = _baseFactory.WithWebHostBuilder(b => b.UseSetting("INSTANCE_ID", "app-b"));
            using var clientA = factoryA.CreateClient();
            using var clientB = factoryB.CreateClient();
            using var otherClient = factoryA.CreateClient();
            using var anonClient = factoryA.CreateClient();
            using var dpcTokenClient = factoryA.CreateClient();
            dpcTokenClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            string token1 = await LoginAsync(clientA, stud1);
            clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            await LoginAsync(otherClient, stud2);

            // 1. Створюємо held запис для stud1 на app-a
            using var enrReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            enrReq.Headers.Add("Idempotency-Key", $"ik-o41-e-{Guid.NewGuid():N}");
            enrReq.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
            using var enrResp = await clientA.SendAsync(enrReq);
            Assert.Equal(HttpStatusCode.Created, enrResp.StatusCode);
            using var enrDoc = JsonDocument.Parse(await enrResp.Content.ReadAsStringAsync());
            Guid enrollmentId = Guid.Parse(enrDoc.RootElement.GetProperty("id").GetString()!);

            // 2. Асинхронна операція: 202 + Location + Retry-After + стани + версія
            string opIk = $"ik-o41-op-{Guid.NewGuid():N}";
            using var regReqA = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId:D}/registrations");
            regReqA.Headers.Add("Idempotency-Key", opIk);
            regReqA.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var regRespA = await clientA.SendAsync(regReqA);

            Assert.Equal(HttpStatusCode.Accepted, regRespA.StatusCode);
            string location = regRespA.Headers.Location?.ToString() ?? "";
            Assert.StartsWith("/v1/operations/", location);
            Assert.True(regRespA.Headers.TryGetValues("Retry-After", out _), "Має повертатися заголовок Retry-After");

            using var regDocA = JsonDocument.Parse(await regRespA.Content.ReadAsStringAsync());
            string opId = regDocA.RootElement.GetProperty("id").GetString()!;
            Assert.Equal("pending", regDocA.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, regDocA.RootElement.GetProperty("version").GetInt32());

            // 3. Повтор на app-b із тим самим Idempotency-Key -> та сама операція
            using var regReqB = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId:D}/registrations");
            regReqB.Headers.Add("Idempotency-Key", opIk);
            using var regRespB = await clientB.SendAsync(regReqB);
            Assert.Equal(HttpStatusCode.Accepted, regRespB.StatusCode);
            using var regDocB = JsonDocument.Parse(await regRespB.Content.ReadAsStringAsync());
            Assert.Equal(opId, regDocB.RootElement.GetProperty("id").GetString());

            // 4. Повтор із тим самим ключем і зміненим тілом -> 422; іншим студентом -> 409
            using var badBodyReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId:D}/registrations");
            badBodyReq.Headers.Add("Idempotency-Key", opIk);
            badBodyReq.Content = new StringContent("{\"note\":\"changed\"}", Encoding.UTF8, "application/json");
            using var badBodyResp = await clientB.SendAsync(badBodyReq);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badBodyResp.StatusCode);

            using var otherEnrReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            otherEnrReq.Headers.Add("Idempotency-Key", $"ik-o41-e2-{Guid.NewGuid():N}");
            otherEnrReq.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
            using var otherEnrResp = await otherClient.SendAsync(otherEnrReq);
            Assert.Equal(HttpStatusCode.Created, otherEnrResp.StatusCode);
            using var otherEnrDoc = JsonDocument.Parse(await otherEnrResp.Content.ReadAsStringAsync());
            Guid otherEnrId = Guid.Parse(otherEnrDoc.RootElement.GetProperty("id").GetString()!);

            using var crossUserReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{otherEnrId:D}/registrations");
            crossUserReq.Headers.Add("Idempotency-Key", opIk);
            using var crossUserResp = await otherClient.SendAsync(crossUserReq);
            Assert.Equal(HttpStatusCode.Conflict, crossUserResp.StatusCode);

            // 5. Заборона другого активного запису для того самого enrollment з іншим ключем -> 409
            using var secondOpReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId:D}/registrations");
            secondOpReq.Headers.Add("Idempotency-Key", $"ik-o41-dup-{Guid.NewGuid():N}");
            using var secondOpResp = await clientA.SendAsync(secondOpReq);
            Assert.Equal(HttpStatusCode.Conflict, secondOpResp.StatusCode);
            using var secondErr = JsonDocument.Parse(await secondOpResp.Content.ReadAsStringAsync());
            Assert.Equal("active_registration_in_progress", secondErr.RootElement.GetProperty("error_code").GetString());

            // 6. Auth & ownership на GET /v1/operations/{op}: anon->401, DPC token->401, owner->200, чужа==неіснуюча->404
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync(location)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await dpcTokenClient.GetAsync(location)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync(location)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync(location)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync($"/v1/operations/{Guid.NewGuid():D}")).StatusCode);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(stud1, grp, disc);
            await TestEnvironment.CleanupTestDataAsync(stud2, grp, disc);
        }
    }

    [SkippableFact]
    public async Task Web_O42_O43_O44_RealKafkaOutbox_ExternalSim_Deduplication_And_FaultRecovery()
    {
        Skip.If(!await IsPostgresAndKafkaAndSimReadyAsync(), "PostgreSQL, Kafka broker (9094), or external-sim (8090) not accessible.");

        string topic = $"domain-events-test-{Guid.NewGuid():N}";
        await CreateTopicAsync(topic);

        string faultDir = Path.Combine(Path.GetTempPath(), $"c10-faults-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(faultDir);

        string studAcc = $"student-e2e-o43-a-{Guid.NewGuid():N}"[..28];
        string studRej = $"student-e2e-o43-r-{Guid.NewGuid():N}"[..28];
        string stud503 = $"student-e2e-o43-s-{Guid.NewGuid():N}"[..28];
        string grp = $"GRP-E2E-O43-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-O43-{Guid.NewGuid():N}"[..24];

        try
        {
            // Очищуємо старі неопубліковані outbox-події в тестовій БД перед ізольованим прогоном publisher
            await using (var cleanConn = await TestEnvironment.OpenConnectionAsync())
            await using (var cleanCmd = new NpgsqlCommand("DELETE FROM outbox_events WHERE published_at IS NULL;", cleanConn))
            {
                await cleanCmd.ExecuteNonQueryAsync();
            }

            // seats = 3, щоб останній запис (stud503) довів available до 0 і породив group.full
            await EnsureTestStudentAndGroupAsync(studAcc, grp, disc, seats: 3, available: 3);
            await EnsureTestStudentAndGroupAsync(studRej, grp, disc, seats: 3, available: 3);
            await EnsureTestStudentAndGroupAsync(stud503, grp, disc, seats: 3, available: 3);

            using var factory = _baseFactory.WithWebHostBuilder(b =>
            {
                b.UseSetting("KAFKA_DOMAIN_EVENTS_TOPIC", topic);
                b.UseSetting("FAULTS", "on");
                b.UseSetting("FAULTS_DIR", faultDir);
                b.UseSetting("EXTERNAL_SIM_TIMEOUT_MS", "8000");
            });

            using var clientAcc = factory.CreateClient();
            using var clientRej = factory.CreateClient();
            using var client503 = factory.CreateClient();
            await LoginAsync(clientAcc, studAcc);
            await LoginAsync(clientRej, studRej);
            await LoginAsync(client503, stud503);

            Guid opAcc = FindDeterministicOpId(id => SimDraw(id, 1) >= 0.16);
            Guid opRej = FindDeterministicOpId(id => { double d = SimDraw(id, 1); return d >= 0.06 && d < 0.14; });
            Guid op503 = FindDeterministicOpId(id => SimDraw(id, 1) < 0.04 && SimDraw(id, 2) >= 0.16);

            async Task<Guid> CreateEnrAndOpAsync(HttpClient c, Guid forcedOpId)
            {
                using var rEnr = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
                rEnr.Headers.Add("Idempotency-Key", $"ik-e-{forcedOpId:N}");
                rEnr.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
                var eResp = await c.SendAsync(rEnr);
                Assert.Equal(HttpStatusCode.Created, eResp.StatusCode);
                using var eDoc = JsonDocument.Parse(await eResp.Content.ReadAsStringAsync());
                Guid enrId = Guid.Parse(eDoc.RootElement.GetProperty("id").GetString()!);

                using var rOp = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrId:D}/registrations");
                rOp.Headers.Add("Idempotency-Key", $"ik-op-{forcedOpId:N}");
                rOp.Headers.Add("X-Test-Operation-Id", forcedOpId.ToString("D"));
                var oResp = await c.SendAsync(rOp);
                Assert.Equal(HttpStatusCode.Accepted, oResp.StatusCode);
                return enrId;
            }

            Guid enrAcc = await CreateEnrAndOpAsync(clientAcc, opAcc);
            Guid enrRej = await CreateEnrAndOpAsync(clientRej, opRej);
            Guid enr503 = await CreateEnrAndOpAsync(client503, op503);

            var publisher = factory.Services.GetRequiredService<OutboxPublisherService>();
            var worker = factory.Services.GetRequiredService<KafkaRegistrationWorkerService>();
            var testOpts = factory.Services.GetRequiredService<ServiceOptions>();

            // О4.4 Fault 1: publisher_before_send перехоплюється перед відправкою в Kafka
            using var producer = new ProducerBuilder<string, string>(new ProducerConfig
            {
                BootstrapServers = "localhost:9094",
                Acks = Acks.All,
                EnableIdempotence = true
            }).Build();

            int faultHitsPublisher = 0;
            FaultInjector.InProcessPublisherFaultIntercept = (_, _, _) =>
            {
                faultHitsPublisher++;
                throw new InvalidOperationException("simulated_publisher_crash_137");
            };
            await File.WriteAllTextAsync(Path.Combine(faultDir, FaultInjector.PublisherBeforeSendFaultName), "1");
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishNextBatchAsync(producer));
            }
            finally
            {
                FaultInjector.InProcessPublisherFaultIntercept = null;
            }
            Assert.Equal(1, faultHitsPublisher);

            // Повторна публікація доставляє всі події (enrollment.created x3, group.full x1, registration.requested x3) зі збереженими event_id
            int published = await publisher.PublishNextBatchAsync(producer);
            Assert.True(published >= 7, $"Очікувалось >= 7 подій в outbox (фактично {published})");

            // Читаємо повідомлення із реального Kafka топіку та обробляємо worker-ом (включаючи імітацію краху after_external_before_commit для opAcc)
            using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
            {
                BootstrapServers = "localhost:9094",
                GroupId = $"test-grp-{Guid.NewGuid():N}",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false
            }).Build();
            consumer.Subscribe(topic);

            var consumedMessages = new List<ConsumeResult<string, string>>();
            var deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline && consumedMessages.Count < published)
            {
                var cr = consumer.Consume(TimeSpan.FromMilliseconds(250));
                if (cr != null && !cr.IsPartitionEOF)
                {
                    consumedMessages.Add(cr);
                }
            }
            Assert.Equal(published, consumedMessages.Count);

            var eventTypes = consumedMessages
                .Select(m => JsonDocument.Parse(m.Message.Value).RootElement.GetProperty("event_type").GetString())
                .ToList();
            Assert.Contains("enrollment.created", eventTypes);
            Assert.Contains("group.full", eventTypes);
            Assert.Contains("registration.requested", eventTypes);

            // О4.4 Fault 2: after_external_before_commit для opAcc + повторна доставка з Kafka
            int faultHitsAfterExternal = 0;
            FaultInjector.InProcessAfterExternalFaultIntercept = (_, _, _, _) =>
            {
                faultHitsAfterExternal++;
                throw new InvalidOperationException("simulated_worker_crash_137");
            };
            ConsumeResult<string, string>? accKafkaMsg = null;

            foreach (var msg in consumedMessages)
            {
                string payload = msg.Message.Value;
                using var mDoc = JsonDocument.Parse(payload);
                string evtType = mDoc.RootElement.GetProperty("event_type").GetString()!;
                bool isAccReg = evtType == "registration.requested"
                    && mDoc.RootElement.GetProperty("data").GetProperty("operation_id").GetString() == opAcc.ToString("D");

                if (isAccReg)
                {
                    accKafkaMsg = msg;
                    await File.WriteAllTextAsync(Path.Combine(faultDir, FaultInjector.AfterExternalBeforeCommitFaultName), "1");
                    await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessMessageAsync(payload));
                    Assert.Equal(1, faultHitsAfterExternal);
                }

                bool ok = await worker.ProcessMessageAsync(payload);
                Assert.True(ok);
            }

            FaultInjector.InProcessAfterExternalFaultIntercept = null;
            Assert.NotNull(accKafkaMsg);

            // Повторна доставка тієї ж Kafka-події (дедуплікація processed_messages)
            Assert.True(await worker.ProcessMessageAsync(accKafkaMsg!.Message.Value));

            // Допублікуємо створені події registration.done
            int donePublished = await publisher.PublishNextBatchAsync(producer);
            Assert.Equal(2, donePublished);

            // Перевіряємо фінальний стан усіх 3 операцій, external-sim /effects та інваріантів БД
            using var opAccDoc = JsonDocument.Parse(await (await clientAcc.GetAsync($"/v1/operations/{opAcc:D}")).Content.ReadAsStringAsync());
            Assert.Equal("succeeded", opAccDoc.RootElement.GetProperty("status").GetString());

            using var op503Doc = JsonDocument.Parse(await (await client503.GetAsync($"/v1/operations/{op503:D}")).Content.ReadAsStringAsync());
            Assert.Equal("succeeded", op503Doc.RootElement.GetProperty("status").GetString());

            using var opRejDoc = JsonDocument.Parse(await (await clientRej.GetAsync($"/v1/operations/{opRej:D}")).Content.ReadAsStringAsync());
            Assert.Equal("failed", opRejDoc.RootElement.GetProperty("status").GetString());
            Assert.Contains("заборгованість", opRejDoc.RootElement.GetProperty("reason").GetString() ?? "", StringComparison.OrdinalIgnoreCase);

            using var httpSim = new HttpClient();
            using var effDoc = JsonDocument.Parse(await httpSim.GetStringAsync($"http://localhost:8090/effects?key={opAcc:D}&key={opRej:D}&key={op503:D}"));
            Assert.Equal(1, effDoc.RootElement.GetProperty("effects").GetProperty(opAcc.ToString("D")).GetProperty("effects").GetInt32());
            Assert.Equal(1, effDoc.RootElement.GetProperty("effects").GetProperty(op503.ToString("D")).GetProperty("effects").GetInt32());
            Assert.Equal(0, effDoc.RootElement.GetProperty("effects").GetProperty(opRej.ToString("D")).GetProperty("effects").GetInt32());

            await using (var checkConn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdChk = new NpgsqlCommand(@"
                    SELECT
                        (SELECT COUNT(*) FROM decanate_roster WHERE group_id = @grp) AS roster_cnt,
                        (SELECT available FROM discipline_group WHERE id = @grp) AS available,
                        (SELECT COUNT(*) FROM notifications WHERE operation_id = @opAcc) AS n_acc,
                        (SELECT COUNT(*) FROM notifications WHERE operation_id = @opRej) AS n_rej,
                        (SELECT COUNT(*) FROM notifications WHERE operation_id = @op503) AS n_503,
                        (SELECT status FROM enrollment WHERE id = @enrAcc) AS s_acc,
                        (SELECT status FROM enrollment WHERE id = @enrRej) AS s_rej;", checkConn);
                cmdChk.Parameters.AddWithValue("grp", grp);
                cmdChk.Parameters.AddWithValue("opAcc", opAcc);
                cmdChk.Parameters.AddWithValue("opRej", opRej);
                cmdChk.Parameters.AddWithValue("op503", op503);
                cmdChk.Parameters.AddWithValue("enrAcc", enrAcc);
                cmdChk.Parameters.AddWithValue("enrRej", enrRej);

                await using var rd = await cmdChk.ExecuteReaderAsync();
                Assert.True(await rd.ReadAsync());
                Assert.Equal(2L, rd.GetInt64(0)); // opAcc + op503 у відомості, opRej відсутній
                Assert.Equal(0, rd.GetInt32(1));  // 3 місця списані рівно по 1 разу при held (подвійного списання немає)
                Assert.Equal(1L, rd.GetInt64(2)); // 1 сповіщення попри дубль Kafka
                Assert.Equal(1L, rd.GetInt64(3)); // 1 сповіщення про відмову
                Assert.Equal(1L, rd.GetInt64(4)); // 1 сповіщення після ретраю 503
                Assert.Equal("confirmed", rd.GetString(5));
                Assert.Equal("held", rd.GetString(6));
            }
        }
        finally
        {
            FaultInjector.InProcessPublisherFaultIntercept = null;
            FaultInjector.InProcessAfterExternalFaultIntercept = null;
            try
            {
                using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = "localhost:9094" }).Build();
                await admin.DeleteTopicsAsync(new[] { topic });
            }
            catch { }
            try { if (Directory.Exists(faultDir)) Directory.Delete(faultDir, true); } catch { }
            await TestEnvironment.CleanupTestDataAsync(studAcc, grp, disc);
            await TestEnvironment.CleanupTestDataAsync(studRej, grp, disc);
            await TestEnvironment.CleanupTestDataAsync(stud503, grp, disc);
        }
    }

    [SkippableFact]
    public async Task Web_O4_ActiveOperation_BlocksPatchCancelAndBackgroundExpiration_WhileOrdinaryHeldExpires()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL is not accessible.");

        string studActive = $"student-e2e-o4c-1-{Guid.NewGuid():N}"[..28];
        string studOrdinary = $"student-e2e-o4c-2-{Guid.NewGuid():N}"[..28];
        string grp1 = $"GRP-E2E-O4C1-{Guid.NewGuid():N}"[..24];
        string grp2 = $"GRP-E2E-O4C2-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-O4C-{Guid.NewGuid():N}"[..24];

        try
        {
            await EnsureTestStudentAndGroupAsync(studActive, grp1, disc, seats: 5, available: 5);
            await EnsureTestStudentAndGroupAsync(studOrdinary, grp2, disc, seats: 5, available: 5);

            using var client1 = _baseFactory.CreateClient();
            using var client2 = _baseFactory.CreateClient();
            await LoginAsync(client1, studActive);
            await LoginAsync(client2, studOrdinary);

            // 1. Активна операція для studActive у grp1
            using var r1 = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            r1.Headers.Add("Idempotency-Key", $"ik-c1-{Guid.NewGuid():N}");
            r1.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp1 }), Encoding.UTF8, "application/json");
            using var resp1 = await client1.SendAsync(r1);
            Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
            string idActive = JsonDocument.Parse(await resp1.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

            using var opReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{idActive}/registrations");
            opReq.Headers.Add("Idempotency-Key", $"ik-op1-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Accepted, (await client1.SendAsync(opReq)).StatusCode);

            // 2. Звичайний held без операції для studOrdinary у grp2
            using var r2 = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            r2.Headers.Add("Idempotency-Key", $"ik-c2-{Guid.NewGuid():N}");
            r2.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp2 }), Encoding.UTF8, "application/json");
            using var resp2 = await client2.SendAsync(r2);
            Assert.Equal(HttpStatusCode.Created, resp2.StatusCode);
            string idOrdinary = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

            // Зсуваємо expires_at у минуле для обох записів
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            await using (var expCmd = new NpgsqlCommand("UPDATE enrollment SET created_at = NOW() - INTERVAL '2 hours', expires_at = NOW() - INTERVAL '1 hour' WHERE id IN (@a, @b);", conn))
            {
                expCmd.Parameters.AddWithValue("a", Guid.Parse(idActive));
                expCmd.Parameters.AddWithValue("b", Guid.Parse(idOrdinary));
                await expCmd.ExecuteNonQueryAsync();
            }

            // PATCH і cancel для запису з активною операцією мають повертати 409 registration_in_progress
            using var patchResp = await client1.PatchAsync(
                $"/v1/enrollments/{idActive}",
                new StringContent(JsonSerializer.Serialize(new { group_id = grp2 }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, patchResp.StatusCode);
            Assert.Equal("registration_in_progress",
                JsonDocument.Parse(await patchResp.Content.ReadAsStringAsync()).RootElement.GetProperty("error_code").GetString());

            using var cancelResp = await client1.PostAsync($"/v1/enrollments/{idActive}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, cancelResp.StatusCode);
            Assert.Equal("registration_in_progress",
                JsonDocument.Parse(await cancelResp.Content.ReadAsStringAsync()).RootElement.GetProperty("error_code").GetString());

            // Фонове автозакінчення ExpireStaleHeldEnrollmentsAsync НЕ має чіпати idActive, але зобов'язане звільнити idOrdinary
            var repo = _baseFactory.Services.GetRequiredService<EnrollmentRepository>();
            await repo.ExpireStaleHeldEnrollmentsAsync();

            using var getActive = JsonDocument.Parse(await client1.GetStringAsync($"/v1/enrollments/{idActive}"));
            using var getOrdinary = JsonDocument.Parse(await client2.GetStringAsync($"/v1/enrollments/{idOrdinary}"));
            Assert.Equal("held", getActive.RootElement.GetProperty("status").GetString());
            Assert.Equal("expired", getOrdinary.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studActive, grp1, disc);
            await TestEnvironment.CleanupTestDataAsync(studOrdinary, grp2, disc);
        }
    }

    [SkippableFact]
    public async Task Web_O4_Confirm_BlockedWith409_WhenActiveOperationExists_EvenIfExpired()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL is not accessible.");

        string stud = $"student-e2e-o4cf-{Guid.NewGuid():N}"[..28];
        string grp = $"GRP-E2E-O4CF-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-O4CF-{Guid.NewGuid():N}"[..24];

        try
        {
            await EnsureTestStudentAndGroupAsync(stud, grp, disc, seats: 5, available: 5);

            using var client = _baseFactory.CreateClient();
            await LoginAsync(client, stud);

            using var rEnr = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            rEnr.Headers.Add("Idempotency-Key", $"ik-cf-{Guid.NewGuid():N}");
            rEnr.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
            using var respEnr = await client.SendAsync(rEnr);
            Assert.Equal(HttpStatusCode.Created, respEnr.StatusCode);
            string enrId = JsonDocument.Parse(await respEnr.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

            using var rOp = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrId}/registrations");
            rOp.Headers.Add("Idempotency-Key", $"ik-cf-op-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(rOp)).StatusCode);

            // Прострочуємо held у минуле під час активної операції (pending)
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            await using (var expCmd = new NpgsqlCommand(
                "UPDATE enrollment SET created_at = NOW() - INTERVAL '2 hours', expires_at = NOW() - INTERVAL '1 hour' WHERE id = @id;", conn))
            {
                expCmd.Parameters.AddWithValue("id", Guid.Parse(enrId));
                await expCmd.ExecuteNonQueryAsync();
            }

            using var confirmResp = await client.PostAsync($"/v1/enrollments/{enrId}/confirm", null);
            Assert.Equal(HttpStatusCode.Conflict, confirmResp.StatusCode);
            Assert.Equal("registration_in_progress",
                JsonDocument.Parse(await confirmResp.Content.ReadAsStringAsync()).RootElement.GetProperty("error_code").GetString());

            // Стан held і зайняте місце (available = 4) не повинні змінитися
            using var getEnr = JsonDocument.Parse(await client.GetStringAsync($"/v1/enrollments/{enrId}"));
            Assert.Equal("held", getEnr.RootElement.GetProperty("status").GetString());

            await using (var connChk = await TestEnvironment.OpenConnectionAsync())
            await using (var cmdAvail = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grp;", connChk))
            {
                cmdAvail.Parameters.AddWithValue("grp", grp);
                Assert.Equal(4, (int)(await cmdAvail.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(stud, grp, disc);
        }
    }

    [SkippableFact]
    public async Task Web_O4_ConcurrentRayAndKafkaRegistration_BlockedMutually()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL is not accessible.");

        string studA = $"student-e2e-rk1-{Guid.NewGuid():N}"[..28];
        string studB = $"student-e2e-rk2-{Guid.NewGuid():N}"[..28];
        string grp = $"GRP-E2E-RK-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-RK-{Guid.NewGuid():N}"[..24];

        try
        {
            await EnsureTestStudentAndGroupAsync(studA, grp, disc, seats: 5, available: 5);
            await EnsureTestStudentAndGroupAsync(studB, grp, disc, seats: 5, available: 5);

            using var clientA = _baseFactory.CreateClient();
            using var clientB = _baseFactory.CreateClient();
            await LoginAsync(clientA, studA);
            await LoginAsync(clientB, studB);

            // Напрямок 1: активна операція Kafka блокує прямий POST /v1/enrollment-requests з тим самим enrollment_id
            using var rEnrA = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            rEnrA.Headers.Add("Idempotency-Key", $"ik-rk-a-{Guid.NewGuid():N}");
            rEnrA.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
            using var respEnrA = await clientA.SendAsync(rEnrA);
            Assert.Equal(HttpStatusCode.Created, respEnrA.StatusCode);
            string enrIdA = JsonDocument.Parse(await respEnrA.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

            using var rOpA = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrIdA}/registrations");
            rOpA.Headers.Add("Idempotency-Key", $"ik-rk-op-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Accepted, (await clientA.SendAsync(rOpA)).StatusCode);

            using var dpcReqA = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests");
            dpcReqA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
            dpcReqA.Content = new StringContent(
                JsonSerializer.Serialize(new { student_id = studA, group_id = grp, enrollment_id = enrIdA }),
                Encoding.UTF8,
                "application/json");
            using var dpcRespA = await clientA.SendAsync(dpcReqA);
            Assert.Equal(HttpStatusCode.Conflict, dpcRespA.StatusCode);
            Assert.Equal("registration_in_progress",
                JsonDocument.Parse(await dpcRespA.Content.ReadAsStringAsync()).RootElement.GetProperty("error_code").GetString());

            // Напрямок 2: активна заявка dpc_queue (queued/processing) блокує запуск нової операції Kafka
            using var rEnrB = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
            rEnrB.Headers.Add("Idempotency-Key", $"ik-rk-b-{Guid.NewGuid():N}");
            rEnrB.Content = new StringContent(JsonSerializer.Serialize(new { group_id = grp }), Encoding.UTF8, "application/json");
            using var respEnrB = await clientB.SendAsync(rEnrB);
            Assert.Equal(HttpStatusCode.Created, respEnrB.StatusCode);
            string enrIdB = JsonDocument.Parse(await respEnrB.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            await using (var insCmd = new NpgsqlCommand(@"
                INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, enrollment_id, requested_enrollment_id, execution_channel)
                VALUES (@rid, @stud, @grp, 'processing', NOW(), @eid, @eid, 'dpc_queue');", conn))
            {
                insCmd.Parameters.AddWithValue("rid", Guid.NewGuid());
                insCmd.Parameters.AddWithValue("stud", studB);
                insCmd.Parameters.AddWithValue("grp", grp);
                insCmd.Parameters.AddWithValue("eid", Guid.Parse(enrIdB));
                await insCmd.ExecuteNonQueryAsync();
            }

            using var rOpB = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrIdB}/registrations");
            rOpB.Headers.Add("Idempotency-Key", $"ik-rk-opb-{Guid.NewGuid():N}");
            using var respOpB = await clientB.SendAsync(rOpB);
            Assert.Equal(HttpStatusCode.Conflict, respOpB.StatusCode);
            Assert.Equal("active_registration_in_progress",
                JsonDocument.Parse(await respOpB.Content.ReadAsStringAsync()).RootElement.GetProperty("error_code").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studA, grp, disc);
            await TestEnvironment.CleanupTestDataAsync(studB, grp, disc);
        }
    }

    [SkippableFact]
    public async Task Web_O4_WorkerRosterConflictAndExpiredRejection_SafeSavepointAndAccurateResult()
    {
        bool ready = await TestEnvironment.IsDatabaseAvailableAsync();
        if (ready)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                using var resp = await http.GetAsync("http://localhost:8090/health");
                ready = resp.IsSuccessStatusCode;
            }
            catch
            {
                ready = false;
            }
        }
        Skip.If(!ready, "PostgreSQL or external-sim (:8090) is not accessible.");

        string studDupEnr = $"student-e2e-sp1-{Guid.NewGuid():N}"[..28];
        string studDupDisc = $"student-e2e-sp2-{Guid.NewGuid():N}"[..28];
        string studExpRej = $"student-e2e-sp3-{Guid.NewGuid():N}"[..28];
        string grp1 = $"GRP-E2E-SP1-{Guid.NewGuid():N}"[..24];
        string grp2 = $"GRP-E2E-SP2-{Guid.NewGuid():N}"[..24];
        string disc = $"DISC-E2E-SP-{Guid.NewGuid():N}"[..24];

        try
        {
            await EnsureTestStudentAndGroupAsync(studDupEnr, grp1, disc, seats: 5, available: 5);
            await EnsureTestStudentAndGroupAsync(studDupDisc, grp1, disc, seats: 5, available: 5);
            await EnsureTestStudentAndGroupAsync(studExpRej, grp1, disc, seats: 5, available: 5);

            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            await using (var cmdGrp2 = new NpgsqlCommand(@"
                INSERT INTO discipline_group (id, discipline_id, group_code, seats, available, opens_at, closes_at, university_tz, closed, dpc_sandbox_enabled)
                VALUES (@grp2, @discId, 'GC-' || @grp2, 5, 5, NOW() - INTERVAL '1 day', NOW() + INTERVAL '1 day', 'Europe/Kyiv', FALSE, TRUE)
                ON CONFLICT (id) DO UPDATE SET seats = 5, available = 5, closed = FALSE;", conn))
            {
                cmdGrp2.Parameters.AddWithValue("grp2", grp2);
                cmdGrp2.Parameters.AddWithValue("discId", disc);
                await cmdGrp2.ExecuteNonQueryAsync();
            }

            using var cDupEnr = _baseFactory.CreateClient();
            using var cDupDisc = _baseFactory.CreateClient();
            using var cExpRej = _baseFactory.CreateClient();
            await LoginAsync(cDupEnr, studDupEnr);
            await LoginAsync(cDupDisc, studDupDisc);
            await LoginAsync(cExpRej, studExpRej);

            Guid opDupEnr = FindDeterministicOpId(id => SimDraw(id, 1) >= 0.16);
            Guid opDupDisc = FindDeterministicOpId(id => SimDraw(id, 1) >= 0.16);
            Guid opExpRej = FindDeterministicOpId(id => { double d = SimDraw(id, 1); return d >= 0.06 && d < 0.14; });

            async Task<(Guid EnrId, string Payload)> CreateRegistrationAsync(HttpClient c, string groupId, Guid forcedOpId)
            {
                using var rEnr = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
                rEnr.Headers.Add("Idempotency-Key", $"ik-sp-e-{forcedOpId:N}");
                rEnr.Content = new StringContent(JsonSerializer.Serialize(new { group_id = groupId }), Encoding.UTF8, "application/json");
                using var respEnr = await c.SendAsync(rEnr);
                Assert.Equal(HttpStatusCode.Created, respEnr.StatusCode);
                Guid enrId = Guid.Parse(JsonDocument.Parse(await respEnr.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);

                using var rOp = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrId:D}/registrations");
                rOp.Headers.Add("Idempotency-Key", $"ik-sp-op-{forcedOpId:N}");
                rOp.Headers.Add("X-Test-Operation-Id", forcedOpId.ToString("D"));
                Assert.Equal(HttpStatusCode.Accepted, (await c.SendAsync(rOp)).StatusCode);

                await using var conn = await TestEnvironment.OpenConnectionAsync();
                await using var cmdOut = new NpgsqlCommand(
                    "SELECT payload::text FROM outbox_events WHERE event_type = 'registration.requested' AND entity_id = @eid ORDER BY seq_id DESC LIMIT 1;", conn);
                cmdOut.Parameters.AddWithValue("eid", enrId.ToString("D"));
                string payload = (string)(await cmdOut.ExecuteScalarAsync())!;
                return (enrId, payload);
            }

            var (enrDupEnr, payloadDupEnr) = await CreateRegistrationAsync(cDupEnr, grp1, opDupEnr);
            var (enrDupDisc, payloadDupDisc) = await CreateRegistrationAsync(cDupDisc, grp2, opDupDisc);
            var (enrExpRej, payloadExpRej) = await CreateRegistrationAsync(cExpRej, grp1, opExpRej);

            // Імітуємо попередній запис у decanate_roster + прострочений held для сценарію відмови
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using (var preRoster = new NpgsqlCommand(@"
                    INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, finished_at, execution_channel)
                    VALUES (@r1, @s1, @g1, 'done', NOW(), NOW(), 'dpc_queue'),
                           (@r2, @s2, @g1, 'done', NOW(), NOW(), 'dpc_queue');

                    INSERT INTO decanate_roster (request_id, student_id, group_id, discipline_id, ects, enrollment_id, assignment_type, created_at)
                    VALUES (@r1, @s1, @g1, @disc, 3.0, @eid1, 'joint_web_enrollment', NOW()),
                           (@r2, @s2, @g1, @disc, 3.0, NULL, 'primary_roster', NOW());

                    UPDATE enrollment SET created_at = NOW() - INTERVAL '2 hours', expires_at = NOW() - INTERVAL '1 hour' WHERE id = @eid3;", conn))
                {
                    preRoster.Parameters.AddWithValue("r1", Guid.NewGuid());
                    preRoster.Parameters.AddWithValue("r2", Guid.NewGuid());
                    preRoster.Parameters.AddWithValue("s1", studDupEnr);
                    preRoster.Parameters.AddWithValue("s2", studDupDisc);
                    preRoster.Parameters.AddWithValue("g1", grp1);
                    preRoster.Parameters.AddWithValue("disc", disc);
                    preRoster.Parameters.AddWithValue("eid1", enrDupEnr);
                    preRoster.Parameters.AddWithValue("eid3", enrExpRej);
                    await preRoster.ExecuteNonQueryAsync();
                }
            }

            var worker = _baseFactory.Services.GetRequiredService<KafkaRegistrationWorkerService>();
            Assert.True(await worker.ProcessMessageAsync(payloadDupEnr));
            Assert.True(await worker.ProcessMessageAsync(payloadDupDisc));
            Assert.True(await worker.ProcessMessageAsync(payloadExpRej));

            // 1. duplicate_enrollment + accepted -> succeeded + confirmed без 25P02
            using var opDoc1 = JsonDocument.Parse(await cDupEnr.GetStringAsync($"/v1/operations/{opDupEnr:D}"));
            Assert.Equal("succeeded", opDoc1.RootElement.GetProperty("status").GetString());
            using var enrDoc1 = JsonDocument.Parse(await cDupEnr.GetStringAsync($"/v1/enrollments/{enrDupEnr:D}"));
            Assert.Equal("confirmed", enrDoc1.RootElement.GetProperty("status").GetString());

            // 2. duplicate_discipline для іншого enrollment + accepted -> savepoint rollback без 25P02 -> failed зі збереженням effect_id
            using var opDoc2 = JsonDocument.Parse(await cDupDisc.GetStringAsync($"/v1/operations/{opDupDisc:D}"));
            Assert.Equal("failed", opDoc2.RootElement.GetProperty("status").GetString());
            Assert.False(string.IsNullOrWhiteSpace(opDoc2.RootElement.GetProperty("result").GetProperty("effect_id").GetString()));

            // 3. expired held + external rejected -> result.enrollment_status = "expired" (не жорстко "held")
            using var opDoc3 = JsonDocument.Parse(await cExpRej.GetStringAsync($"/v1/operations/{opExpRej:D}"));
            Assert.Equal("failed", opDoc3.RootElement.GetProperty("status").GetString());
            Assert.Equal("expired", opDoc3.RootElement.GetProperty("result").GetProperty("enrollment_status").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studDupEnr, grp1, disc);
            await TestEnvironment.CleanupTestDataAsync(studDupDisc, grp2, disc);
            await TestEnvironment.CleanupTestDataAsync(studExpRej, grp1, disc);
        }
    }
}
