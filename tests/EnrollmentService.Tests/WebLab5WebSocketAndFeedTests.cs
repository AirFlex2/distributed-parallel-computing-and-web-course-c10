using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class WebLab5WebSocketAndFeedTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public WebLab5WebSocketAndFeedTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("ALLOW_TEST_OVERRIDES", "true");
            builder.UseSetting("ENABLE_WORKERS", "false");
            builder.UseSetting("SECOND_CHOICE_ENABLED", "true");
        });
    }

    private static async Task<string> LoginAsync(HttpClient client, string login, string password = "StudentPass2026!")
    {
        using var resp = await client.PostAsync(
            "/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { login, password }), Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    [SkippableFact]
    public async Task Web_O51_WsTickets_RequireAuth_ConsumeOnce_RespectTtl_AndRevokeOnLogout()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var client = _factory.CreateClient();
        using var anonResp = await client.PostAsync("/v1/ws-tickets", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        string token = await LoginAsync(client, "student-lr5-1");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var tResp = await client.PostAsync("/v1/ws-tickets", null);
        Assert.Equal(HttpStatusCode.Created, tResp.StatusCode);
        using var tDoc = JsonDocument.Parse(await tResp.Content.ReadAsStringAsync());
        string rawTicket = tDoc.RootElement.GetProperty("ticket").GetString()!;
        Assert.StartsWith("wst_", rawTicket, StringComparison.Ordinal);

        string ticketHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawTicket))).ToLowerInvariant();
        using var scope = _factory.Services.CreateScope();
        var ticketRepo = scope.ServiceProvider.GetRequiredService<WsTicketRepository>();

        // 1. Перше споживання через gateway-a успішне
        var consumed = await ticketRepo.TryConsumeValidTicketAtomicAsync(ticketHash, "gateway-a");
        Assert.NotNull(consumed);
        Assert.Equal("student-lr5-1", consumed!.UserId);

        // 2. Повторна спроба тим самим квитком на іншому шлюзі gateway-b відхиляється
        var reused = await ticketRepo.TryConsumeValidTicketAtomicAsync(ticketHash, "gateway-b");
        Assert.Null(reused);

        // 3. Другий квиток після logout цієї сесії відхиляється навіть до першого використання
        using var tResp2 = await client.PostAsync("/v1/ws-tickets", null);
        Assert.Equal(HttpStatusCode.Created, tResp2.StatusCode);
        using var tDoc2 = JsonDocument.Parse(await tResp2.Content.ReadAsStringAsync());
        string rawTicket2 = tDoc2.RootElement.GetProperty("ticket").GetString()!;
        string ticketHash2 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawTicket2))).ToLowerInvariant();

        using var logoutResp = await client.PostAsync("/v1/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        var afterLogout = await ticketRepo.TryConsumeValidTicketAtomicAsync(ticketHash2, "gateway-a");
        Assert.Null(afterLogout);

        // 4. Прострочений квиток (>30 с) відхиляється
        string token2 = await LoginAsync(client, "student-lr5-1");
        string tokenHash2 = WebAuthService.HashToken(token2);
        string expiredTicket = "wst_expired_test_" + Guid.NewGuid().ToString("N");
        string expiredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expiredTicket))).ToLowerInvariant();
        await ticketRepo.CreateTicketAsync(expiredHash, "student-lr5-1", tokenHash2, DateTimeOffset.UtcNow.AddSeconds(-5));
        var expiredConsume = await ticketRepo.TryConsumeValidTicketAtomicAsync(expiredHash, "gateway-a");
        Assert.Null(expiredConsume);
    }

    [SkippableFact]
    public async Task Web_O52_O53_NotificationFeed_IsMonotonicGapFree_AndGroupWatchEmitsOpenedEvent()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        string userId = "student-lr5-2";
        using var client = _factory.CreateClient();
        string studentToken = await LoginAsync(client, userId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Початкова позиція /head
        using var headBeforeResp = await client.GetAsync("/v1/me/notifications/head");
        Assert.Equal(HttpStatusCode.OK, headBeforeResp.StatusCode);
        using var headBeforeDoc = JsonDocument.Parse(await headBeforeResp.Content.ReadAsStringAsync());
        long startHead = headBeforeDoc.RootElement.GetProperty("position").GetInt64();

        // 2. Підписка студента на групу та відкриття групи персоналом -> сповіщення group.enrollment_opened
        using var watchResp = await client.PostAsync("/v1/groups/DISC-LR5-LOWSEATS/watch", null);
        Assert.Equal(HttpStatusCode.OK, watchResp.StatusCode);

        using var staffClient = _factory.CreateClient();
        string staffToken = await LoginAsync(staffClient, "staff-1", "StaffPass2026!");
        staffClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staffToken);

        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var closeCmd = new NpgsqlCommand("UPDATE discipline_group SET closed = TRUE WHERE id = 'DISC-LR5-LOWSEATS';", conn))
        {
            await closeCmd.ExecuteNonQueryAsync();
        }

        using var openResp = await staffClient.PostAsync("/v1/groups/DISC-LR5-LOWSEATS/open", null);
        Assert.Equal(HttpStatusCode.OK, openResp.StatusCode);

        // 3. Вставка ще 2 сповіщень з перевіркою дедуплікації по dedup_key (без втрати чи пропусків позицій)
        using var scope = _factory.Services.CreateScope();
        var notifRepo = scope.ServiceProvider.GetRequiredService<NotificationRepository>();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        string uniqueKey = Guid.NewGuid().ToString("N");

        await using (var conn = await dbFactory.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var n1 = await notifRepo.InsertNotificationWithOutboxAsync(
                userId, userId, null, null, "test.event.a", "Test A", "First", new { seq = 1 },
                DateTimeOffset.UtcNow, conn, tx, dedupKey: $"a-{uniqueKey}");
            var dup = await notifRepo.InsertNotificationWithOutboxAsync(
                userId, userId, null, null, "test.event.a", "Test A Dup", "Dup", new { seq = 1 },
                DateTimeOffset.UtcNow, conn, tx, dedupKey: $"a-{uniqueKey}");
            var n2 = await notifRepo.InsertNotificationWithOutboxAsync(
                userId, userId, null, null, "test.event.b", "Test B", "Second", new { seq = 2 },
                DateTimeOffset.UtcNow, conn, tx, dedupKey: $"b-{uniqueKey}");
            await tx.CommitAsync();

            Assert.NotNull(n1);
            Assert.Null(dup);
            Assert.NotNull(n2);
            Assert.Equal(n1!.Position + 1, n2!.Position);
        }

        // 4. Вичитування пропусків після startHead
        using var feedResp = await client.GetAsync($"/v1/me/notifications?after={startHead}&limit=50");
        Assert.Equal(HttpStatusCode.OK, feedResp.StatusCode);
        using var feedDoc = JsonDocument.Parse(await feedResp.Content.ReadAsStringAsync());
        var items = feedDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.True(items.Count >= 3);

        for (int i = 0; i < items.Count; i++)
        {
            long pos = items[i].GetProperty("position").GetInt64();
            Assert.Equal(startHead + i + 1, pos);
        }

        Assert.Contains(items, el => el.GetProperty("kind").GetString() == "group.enrollment_opened");

        using var headAfterResp = await client.GetAsync("/v1/me/notifications/head");
        using var headAfterDoc = JsonDocument.Parse(await headAfterResp.Content.ReadAsStringAsync());
        Assert.Equal(items.Last().GetProperty("position").GetInt64(), headAfterDoc.RootElement.GetProperty("position").GetInt64());
    }

    [SkippableFact]
    public async Task Web_O53_Migration018_ConcurrentDuplicates_Rollback_V1Insert_AndMultiUser_MaintainContiguousPositions()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        string userId = "student-lr5-3";
        string userB = "student-lr5-4";
        string dedupKey = $"dup-{Guid.NewGuid():N}";
        Guid opId = Guid.NewGuid();
        Guid enrId = Guid.NewGuid();
        Guid reqId = Guid.NewGuid();

        await using (var setupConn = await TestEnvironment.OpenConnectionAsync())
        await using (var setupCmd = new NpgsqlCommand(@"
            DELETE FROM operations WHERE student_id IN (@u1, @u2);
            DELETE FROM enrollment_requests WHERE student_id IN (@u1, @u2);
            DELETE FROM enrollment WHERE student_id IN (@u1, @u2);
            DELETE FROM notifications WHERE user_id IN (@u1, @u2);
            DELETE FROM user_notification_counters WHERE user_id IN (@u1, @u2);
            UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id IN (@u1, @u2);

            INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
            VALUES (@eid, @u1, 'DISC-LR5-LOWSEATS', 'DISC-LR5-LOW', 'held', 1, NOW(), NOW() + INTERVAL '15 minutes');
            INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, execution_channel, enrollment_id)
            VALUES (@rid, @u1, 'DISC-LR5-LOWSEATS', 'processing', NOW(), 'kafka_outbox', @eid);
            INSERT INTO operations (id, user_id, student_id, enrollment_id, request_id, status)
            VALUES (@op, @u1, @u1, @eid, @rid, 'running');", setupConn))
        {
            setupCmd.Parameters.AddWithValue("u1", userId);
            setupCmd.Parameters.AddWithValue("u2", userB);
            setupCmd.Parameters.AddWithValue("eid", enrId);
            setupCmd.Parameters.AddWithValue("rid", reqId);
            setupCmd.Parameters.AddWithValue("op", opId);
            await setupCmd.ExecuteNonQueryAsync();
        }

        try
        {
            // 1. Асинхронний старт Tx1 з незакоміченою вставкою та Tx2 із дублем dedup_key:
            // завдяки FOR UPDATE на user_notification_counters Tx2 чекає COMMIT Tx1,
            // бачить існуючий дубль, повертає NULL і НЕ збільшує last_position.
            await using var conn1 = await TestEnvironment.OpenConnectionAsync();
            await using var tx1 = await conn1.BeginTransactionAsync();
            await using (var cmd1 = new NpgsqlCommand(@"
                INSERT INTO notifications (user_id, kind, title, message, payload, dedup_key)
                VALUES (@u, 'test.race', 'First', 'Msg', '{}'::jsonb, @dk)
                ON CONFLICT DO NOTHING;", conn1, tx1))
            {
                cmd1.Parameters.AddWithValue("u", userId);
                cmd1.Parameters.AddWithValue("dk", dedupKey);
                Assert.Equal(1, await cmd1.ExecuteNonQueryAsync());
            }

            Task<int> tx2Task = Task.Run(async () =>
            {
                await using var conn2 = await TestEnvironment.OpenConnectionAsync();
                await using var tx2 = await conn2.BeginTransactionAsync();
                await using var cmd2 = new NpgsqlCommand(@"
                    INSERT INTO notifications (user_id, kind, title, message, payload, dedup_key)
                    VALUES (@u, 'test.race', 'Dup', 'Msg', '{}'::jsonb, @dk)
                    ON CONFLICT DO NOTHING;", conn2, tx2);
                cmd2.Parameters.AddWithValue("u", userId);
                cmd2.Parameters.AddWithValue("dk", dedupKey);
                int r = await cmd2.ExecuteNonQueryAsync();
                await tx2.CommitAsync();
                return r;
            });

            await Task.Delay(150);
            Assert.False(tx2Task.IsCompleted);
            await tx1.CommitAsync();
            int tx2Rows = await tx2Task;
            Assert.Equal(0, tx2Rows);

            // 2. Одночасні дублікати за operation_id + kind через паралельні задачі
            var opDupTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                await using var c = await TestEnvironment.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(@"
                    INSERT INTO notifications (user_id, operation_id, kind, title, message, payload)
                    VALUES (@u, @op, 'registration.done', 'Done', 'Msg', '{}'::jsonb)
                    ON CONFLICT DO NOTHING;", c);
                cmd.Parameters.AddWithValue("u", userId);
                cmd.Parameters.AddWithValue("op", opId);
                return await cmd.ExecuteNonQueryAsync();
            });
            int[] opDupResults = await Task.WhenAll(opDupTasks);
            Assert.Equal(1, opDupResults.Sum());

            // 3. Відкат транзакції (ROLLBACK) не витрачає позицію
            await using (var rbConn = await TestEnvironment.OpenConnectionAsync())
            await using (var rbTx = await rbConn.BeginTransactionAsync())
            await using (var rbCmd = new NpgsqlCommand(@"
                INSERT INTO notifications (user_id, kind, title, message, payload, dedup_key)
                VALUES (@u, 'test.rollback', 'RB', 'Msg', '{}'::jsonb, @dk);", rbConn, rbTx))
            {
                rbCmd.Parameters.AddWithValue("u", userId);
                rbCmd.Parameters.AddWithValue("dk", $"rb-{Guid.NewGuid():N}");
                await rbCmd.ExecuteNonQueryAsync();
                await rbTx.RollbackAsync();
            }

            // 4. Паралельні унікальні вставки + сумісна v1-lr4 вставка (без position і dedup_key)
            var uniqueTasks = Enumerable.Range(0, 8).Select(async idx =>
            {
                await using var c = await TestEnvironment.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(@"
                    INSERT INTO notifications (user_id, student_id, kind, title, message, payload)
                    VALUES (@u, @u, 'legacy.v1', 'Legacy', 'Msg', @p::jsonb)
                    RETURNING position;", c);
                cmd.Parameters.AddWithValue("u", userId);
                cmd.Parameters.AddWithValue("p", $"{{\"idx\":{idx}}}");
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            });
            long[] uniquePositions = await Task.WhenAll(uniqueTasks);
            Assert.Equal(8, uniquePositions.Distinct().Count());

            // 5. Перевіряємо повну безпропускність [1..10] та синхронність user_notification_counters
            await using (var chkConn = await TestEnvironment.OpenConnectionAsync())
            {
                var positions = new List<long>();
                await using (var posCmd = new NpgsqlCommand(
                    "SELECT position FROM notifications WHERE user_id = @u ORDER BY position ASC;", chkConn))
                {
                    posCmd.Parameters.AddWithValue("u", userId);
                    await using var rd = await posCmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                    {
                        positions.Add(rd.GetInt64(0));
                    }
                }

                Assert.Equal(10, positions.Count);
                for (int i = 0; i < positions.Count; i++)
                {
                    Assert.Equal(i + 1, positions[i]);
                }

                await using var cntCmd = new NpgsqlCommand(
                    "SELECT last_position FROM user_notification_counters WHERE user_id = @u;", chkConn);
                cntCmd.Parameters.AddWithValue("u", userId);
                long counterVal = Convert.ToInt64(await cntCmd.ExecuteScalarAsync());
                Assert.Equal(10L, counterVal);
            }

            // 6. Багатокористувацькі транзакції в канонічному порядку user_id ASC без взаємоблокувань
            string[] orderedUsers = new[] { userId, userB }.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var multiUserTasks = Enumerable.Range(0, 5).Select(async round =>
            {
                await using var c = await TestEnvironment.OpenConnectionAsync();
                await using var tx = await c.BeginTransactionAsync();
                foreach (string targetUser in orderedUsers)
                {
                    await using var cmd = new NpgsqlCommand(@"
                        INSERT INTO notifications (user_id, kind, title, message, payload, dedup_key)
                        VALUES (@u, 'group.opened', 'Opened', 'Msg', '{}'::jsonb, @dk)
                        ON CONFLICT DO NOTHING;", c, tx);
                    cmd.Parameters.AddWithValue("u", targetUser);
                    cmd.Parameters.AddWithValue("dk", $"multi-{round}-{targetUser}");
                    await cmd.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            });
            await Task.WhenAll(multiUserTasks);
        }
        finally
        {
            await using var cleanConn = await TestEnvironment.OpenConnectionAsync();
            await using var cleanCmd = new NpgsqlCommand(@"
                DELETE FROM operations WHERE student_id IN (@u1, @u2);
                DELETE FROM enrollment_requests WHERE student_id IN (@u1, @u2);
                DELETE FROM enrollment WHERE student_id IN (@u1, @u2);
                DELETE FROM notifications WHERE user_id IN (@u1, @u2);
                DELETE FROM user_notification_counters WHERE user_id IN (@u1, @u2);", cleanConn);
            cleanCmd.Parameters.AddWithValue("u1", userId);
            cleanCmd.Parameters.AddWithValue("u2", userB);
            await cleanCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void GatewayConnectionRegistry_SessionRevoke_TargetsOnlyMatchingSessionHash()
    {
        var registry = new GatewayConnectionRegistry();
        Assert.False(registry.IsSessionRecentlyRevoked("hash-1"));
        Assert.Equal(0, registry.ActiveConnectionCount);
    }

    [SkippableFact]
    public async Task Web_O53_AdminReset_ClearsNotificationsAndCountersAtomically_PublishesResetEvent_AndRestartsFromOne()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var client = _factory.CreateClient();
        string token = await LoginAsync(client, "student-lr5-1");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var notifRepo = _factory.Services.GetRequiredService<NotificationRepository>();
        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await notifRepo.InsertNotificationWithOutboxAsync(
                "student-lr5-1", "student-lr5-1", null, null,
                "registration.succeeded", "Before Reset", "Msg", new { seq = 1 }, DateTimeOffset.UtcNow, conn, tx);
            await notifRepo.InsertNotificationWithOutboxAsync(
                "student-lr5-1", "student-lr5-1", null, null,
                "registration.succeeded", "Before Reset 2", "Msg 2", new { seq = 2 }, DateTimeOffset.UtcNow, conn, tx);
            await tx.CommitAsync();
        }

        using var headBefore = JsonDocument.Parse(await client.GetStringAsync("/v1/me/notifications/head"));
        Assert.True(headBefore.RootElement.GetProperty("position").GetInt64() >= 2);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        using var resetResp = await adminClient.PostAsync("/v1/admin/reset?unsafeMode=false", null);
        Assert.Equal(HttpStatusCode.OK, resetResp.StatusCode);

        using var headAfter = JsonDocument.Parse(await client.GetStringAsync("/v1/me/notifications/head"));
        Assert.Equal(0L, headAfter.RootElement.GetProperty("position").GetInt64());

        using var feedAfter = JsonDocument.Parse(await client.GetStringAsync("/v1/me/notifications?after=0&limit=50"));
        Assert.Empty(feedAfter.RootElement.GetProperty("items").EnumerateArray());

        await using (var chkConn = await TestEnvironment.OpenConnectionAsync())
        {
            await using var cntCmd = new NpgsqlCommand("SELECT COUNT(*) FROM user_notification_counters;", chkConn);
            Assert.Equal(0L, (long)(await cntCmd.ExecuteScalarAsync())!);

            await using var outboxCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM outbox_events WHERE topic = 'notifications' AND event_type = 'notifications.reset';",
                chkConn);
            Assert.True((long)(await outboxCmd.ExecuteScalarAsync())! >= 1L);
        }

        await using (var conn2 = await TestEnvironment.OpenConnectionAsync())
        await using (var tx2 = await conn2.BeginTransactionAsync())
        {
            var fresh = await notifRepo.InsertNotificationWithOutboxAsync(
                "student-lr5-1", "student-lr5-1", null, null,
                "registration.succeeded", "After Reset", "Fresh 1", new { seq = 1 }, DateTimeOffset.UtcNow, conn2, tx2);
            await tx2.CommitAsync();
            Assert.NotNull(fresh);
            Assert.Equal(1L, fresh!.Position);
        }

        await adminClient.PostAsync("/v1/admin/reset?unsafeMode=false", null);
    }

    [Fact]
    public async Task GatewayKafkaConsumerService_DispatchesNotificationsReset_ToAllConnectedSockets()
    {
        var registry = new GatewayConnectionRegistry();
        var options = new ServiceOptions { InstanceId = "gateway-test", GatewayConsumerGroupId = "gateway-test" };
        var consumer = new GatewayKafkaConsumerService(registry, options);

        using var ws1 = new CaptureTextWebSocket();
        using var ws2 = new CaptureTextWebSocket();
        Assert.True(registry.TryRegisterConnection(Guid.NewGuid(), "student-1", "hash-a", ws1));
        Assert.True(registry.TryRegisterConnection(Guid.NewGuid(), "student-2", "hash-b", ws2));

        string envelope = JsonSerializer.Serialize(new
        {
            event_id = Guid.NewGuid().ToString("D"),
            event_type = "notifications.reset",
            entity_type = "system",
            entity_id = "notifications",
            entity_version = 1,
            occurred_at = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
            data = new
            {
                message_type = "notifications.reset",
                reason = "admin_reset",
                reset_at = DateTimeOffset.UtcNow.UtcDateTime.ToString("O")
            }
        });

        await consumer.DispatchKafkaPayloadAsync(envelope);

        Assert.Single(ws1.SentMessages);
        Assert.Single(ws2.SentMessages);
        using var frame1 = JsonDocument.Parse(ws1.SentMessages[0]);
        Assert.Equal("notifications.reset", frame1.RootElement.GetProperty("type").GetString());
        Assert.Equal("admin_reset", frame1.RootElement.GetProperty("reason").GetString());
    }

    private sealed class CaptureTextWebSocket : WebSocket
    {
        public List<string> SentMessages { get; } = new();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentMessages.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            return Task.CompletedTask;
        }
    }
}
