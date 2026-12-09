using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class DpcLab6CoordinatorFencingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public DpcLab6CoordinatorFencingTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("ALLOW_TEST_OVERRIDES", "true");
            builder.UseSetting("ENABLE_WORKERS", "false");
            builder.UseSetting("SECOND_CHOICE_ENABLED", "true");
            builder.UseSetting("COORDINATOR_INTERNAL_SECRET", "c10-internal-coordinator-secret");
        });
    }

    [SkippableFact]
    public async Task Dpc_O62_O63_DirectPostgresTransaction_FencesStaleGeneration_AndHistoryCheckPasses()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        string studentId = "student-lr6-5";
        Guid intentId = Guid.NewGuid();
        Guid requestId = Guid.NewGuid();

        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(@"
            DELETE FROM decanate_roster WHERE student_id = @stud;
            DELETE FROM enrollment_requests WHERE student_id = @stud;
            DELETE FROM second_choice_intents WHERE student_id = @stud;
            DELETE FROM enrollment WHERE student_id = @stud;
            DELETE FROM coordinator_history;
            DELETE FROM coordinator_state;
            DELETE FROM unsafe_fencing_sandbox_assignments;
            DELETE FROM unsafe_fencing_sandbox_intents;
            UPDATE unsafe_fencing_sandbox_groups SET seats = 1, available = 1 WHERE group_id = 'UNSAFE-SANDBOX-G1';
            UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id = @stud;
            UPDATE discipline_group SET available = seats, closed = TRUE WHERE id = 'DISC-LR6-PRIM-FULL';
            UPDATE discipline_group SET available = seats, closed = FALSE WHERE id = 'DISC-LR6-SEC-TWO';

            INSERT INTO second_choice_intents (
                id, request_id, user_id, student_id,
                primary_group_id, primary_discipline_id, primary_enrollment_id, primary_failure_code,
                second_group_id, second_discipline_id, status
            ) VALUES (
                @intentId, @reqId, @stud, @stud,
                'DISC-LR6-PRIM-FULL', 'DISC-LR6-P1', NULL, 'no_available_seats',
                'DISC-LR6-SEC-TWO', 'DISC-LR6-S2', 'pending'
            );", conn))
        {
            cmd.Parameters.AddWithValue("stud", studentId);
            cmd.Parameters.AddWithValue("intentId", intentId);
            cmd.Parameters.AddWithValue("reqId", requestId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Реєструємо gen=1 та gen=2 напряму в БД, після чого викликаємо /v1/internal/coordinator/assign
        // (та перевіряємо /v1/history й /v1/history/check через HTTP API)
        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO coordinator_state (role, owner, generation, registered_at)
            VALUES ('assigner', 'coordinator-b', 200, NOW())
            ON CONFLICT (role) DO UPDATE SET owner = 'coordinator-b', generation = 200, registered_at = NOW();
            INSERT INTO coordinator_history (event_kind, role, owner, generation, current_registered_generation, fencing_enabled, accepted, is_isolated_test)
            VALUES ('generation_registered', 'assigner', 'coordinator-a', 100, 100, TRUE, TRUE, FALSE),
                   ('generation_registered', 'assigner', 'coordinator-b', 200, 200, TRUE, TRUE, FALSE);", conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        using var dpc = _factory.CreateClient();
        dpc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        dpc.DefaultRequestHeaders.Add("X-Coordinator-Internal-Secret", "c10-internal-coordinator-secret");

        // 1. Застарілий координатор A з G1=100 < G2=200 отримує 409 stale_generation
        using var staleAssign = await dpc.PostAsync(
            "/v1/internal/coordinator/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner",
                owner = "coordinator-a",
                generation = 100,
                intent_id = intentId,
                request_id = requestId,
                student_id = studentId,
                target_group_id = "DISC-LR6-SEC-TWO"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, staleAssign.StatusCode);
        Assert.Contains("stale_generation", await staleAssign.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 2. Поточний лідер B з G2=200 успішно призначає місце в одній транзакції
        using var validAssign = await dpc.PostAsync(
            "/v1/internal/coordinator/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner",
                owner = "coordinator-b",
                generation = 200,
                intent_id = intentId,
                request_id = requestId,
                student_id = studentId,
                target_group_id = "DISC-LR6-SEC-TWO"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, validAssign.StatusCode);
        using var validDoc = JsonDocument.Parse(await validAssign.Content.ReadAsStringAsync());
        Assert.True(validDoc.RootElement.GetProperty("assigned").GetBoolean());
        Assert.Equal(1, validDoc.RootElement.GetProperty("remaining_seats").GetInt32());

        // 3. Повторне призначення тим самим G1=100 знову відхиляється з 409 stale_generation
        using var staleAfter = await dpc.PostAsync(
            "/v1/internal/coordinator/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner",
                owner = "coordinator-a",
                generation = 100,
                intent_id = intentId,
                request_id = requestId,
                student_id = studentId,
                target_group_id = "DISC-LR6-SEC-TWO"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, staleAfter.StatusCode);

        // 4. Перевірка історії та /v1/history/check -> ok=true
        using var histResp = await dpc.GetAsync("/v1/history");
        Assert.Equal(HttpStatusCode.OK, histResp.StatusCode);
        string histJson = await histResp.Content.ReadAsStringAsync();
        Assert.Contains("\"assign_rejected\"", histJson, StringComparison.Ordinal);
        Assert.Contains("\"assign_accepted\"", histJson, StringComparison.Ordinal);

        using var checkResp = await dpc.GetAsync("/v1/history/check");
        Assert.Equal(HttpStatusCode.OK, checkResp.StatusCode);
        using var checkDoc = JsonDocument.Parse(await checkResp.Content.ReadAsStringAsync());
        Assert.True(checkDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(checkDoc.RootElement.GetProperty("violations").EnumerateArray());

        // 5. Ізольований експеримент без fencing у окремій пісочниці виявляє порушення інваріанта (ok=false)
        // 5. Перевірка пісочниці (О6.3): при ALLOW_TEST_OVERRIDES=false -> 403;
        //    при FENCING=on застарілий G1 відхиляється (ok=true), при FENCING=off однаковий SQL пропускає G1 (ok=false)
        using var deniedFactory = _factory.WithWebHostBuilder(b => b.UseSetting("ALLOW_TEST_OVERRIDES", "false"));
        using var deniedClient = deniedFactory.CreateClient();
        deniedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        deniedClient.DefaultRequestHeaders.Add("X-Coordinator-Internal-Secret", "c10-internal-coordinator-secret");
        using var deniedReset = await deniedClient.PostAsync("/v1/internal/coordinator/sandbox/reset", null);
        Assert.Equal(HttpStatusCode.Forbidden, deniedReset.StatusCode);

        // 5a. Safe fencing ON на пісочниці
        using var safeResetResp = await dpc.PostAsync("/v1/internal/coordinator/sandbox/reset", null);
        Assert.Equal(HttpStatusCode.OK, safeResetResp.StatusCode);
        using var safeResetDoc = JsonDocument.Parse(await safeResetResp.Content.ReadAsStringAsync());
        string sandboxIntentId = safeResetDoc.RootElement.GetProperty("intent_id").GetString()!;
        string sandboxReqId = safeResetDoc.RootElement.GetProperty("request_id").GetString()!;

        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO coordinator_state (role, owner, generation, registered_at)
            VALUES ('assigner-sandbox', 'coordinator-b', 200, NOW())
            ON CONFLICT (role) DO UPDATE SET owner = 'coordinator-b', generation = 200, registered_at = NOW();
            INSERT INTO coordinator_history (event_kind, role, owner, generation, current_registered_generation, fencing_enabled, accepted, is_isolated_test)
            VALUES ('generation_registered', 'assigner-sandbox', 'coordinator-a', 100, 100, TRUE, TRUE, TRUE),
                   ('generation_registered', 'assigner-sandbox', 'coordinator-b', 200, 200, TRUE, TRUE, TRUE);", conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        using var sbSafeB = await dpc.PostAsync("/v1/internal/coordinator/sandbox/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner-sandbox",
                owner = "coordinator-b",
                generation = 200,
                intent_id = sandboxIntentId,
                request_id = sandboxReqId,
                student_id = "student-sandbox-1",
                target_group_id = "UNSAFE-SANDBOX-G1"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, sbSafeB.StatusCode);

        using var sbSafeStaleA = await dpc.PostAsync("/v1/internal/coordinator/sandbox/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner-sandbox",
                owner = "coordinator-a",
                generation = 100,
                intent_id = sandboxIntentId,
                request_id = sandboxReqId,
                student_id = "student-sandbox-1",
                target_group_id = "UNSAFE-SANDBOX-G1"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, sbSafeStaleA.StatusCode);

        using var sbSafeCheck = await dpc.GetAsync("/v1/history/check?scope=unsafe_test");
        using var sbSafeCheckDoc = JsonDocument.Parse(await sbSafeCheck.Content.ReadAsStringAsync());
        Assert.True(sbSafeCheckDoc.RootElement.GetProperty("ok").GetBoolean());

        // 5b. Unsafe fencing OFF на тій самій послідовності -> застарілий G1 приймається і порушує інваріант (ok=false)
        using var unsafeFactory = _factory.WithWebHostBuilder(b => b.UseSetting("FENCING", "off"));
        using var unsafeClient = unsafeFactory.CreateClient();
        unsafeClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        unsafeClient.DefaultRequestHeaders.Add("X-Coordinator-Internal-Secret", "c10-internal-coordinator-secret");

        using var unsafeResetResp = await unsafeClient.PostAsync("/v1/internal/coordinator/sandbox/reset", null);
        Assert.Equal(HttpStatusCode.OK, unsafeResetResp.StatusCode);
        using var unsafeResetDoc = JsonDocument.Parse(await unsafeResetResp.Content.ReadAsStringAsync());
        string uIntentId = unsafeResetDoc.RootElement.GetProperty("intent_id").GetString()!;
        string uReqId = unsafeResetDoc.RootElement.GetProperty("request_id").GetString()!;

        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO coordinator_state (role, owner, generation, registered_at)
            VALUES ('assigner-sandbox', 'coordinator-b', 200, NOW())
            ON CONFLICT (role) DO UPDATE SET owner = 'coordinator-b', generation = 200, registered_at = NOW();
            INSERT INTO coordinator_history (event_kind, role, owner, generation, current_registered_generation, fencing_enabled, accepted, is_isolated_test)
            VALUES ('generation_registered', 'assigner-sandbox', 'coordinator-a', 100, 100, FALSE, TRUE, TRUE),
                   ('generation_registered', 'assigner-sandbox', 'coordinator-b', 200, 200, FALSE, TRUE, TRUE);", conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        using var sbUnsafeB = await unsafeClient.PostAsync("/v1/internal/coordinator/sandbox/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner-sandbox",
                owner = "coordinator-b",
                generation = 200,
                intent_id = uIntentId,
                request_id = uReqId,
                student_id = "student-sandbox-1",
                target_group_id = "UNSAFE-SANDBOX-G1"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, sbUnsafeB.StatusCode);

        using var sbUnsafeStaleA = await unsafeClient.PostAsync("/v1/internal/coordinator/sandbox/assign",
            new StringContent(JsonSerializer.Serialize(new
            {
                role = "assigner-sandbox",
                owner = "coordinator-a",
                generation = 100,
                intent_id = uIntentId,
                request_id = uReqId,
                student_id = "student-sandbox-1",
                target_group_id = "UNSAFE-SANDBOX-G1"
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, sbUnsafeStaleA.StatusCode);

        using var unsafeCheckResp = await unsafeClient.GetAsync("/v1/history/check?scope=unsafe_test");
        using var unsafeCheckDoc = JsonDocument.Parse(await unsafeCheckResp.Content.ReadAsStringAsync());
        Assert.False(unsafeCheckDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.NotEmpty(unsafeCheckDoc.RootElement.GetProperty("violations").EnumerateArray());

        // Production /v1/history/check залишається повністю чистим
        using var checkAfterResp = await dpc.GetAsync("/v1/history/check");
        using var checkAfterDoc = JsonDocument.Parse(await checkAfterResp.Content.ReadAsStringAsync());
        Assert.True(checkAfterDoc.RootElement.GetProperty("ok").GetBoolean());

        // Очищаємо тестові дані після перевірки
        await using (var conn = await TestEnvironment.OpenConnectionAsync())
        await using (var cleanup = new NpgsqlCommand(@"
            DELETE FROM decanate_roster WHERE student_id = @stud;
            DELETE FROM enrollment_requests WHERE student_id = @stud;
            DELETE FROM second_choice_intents WHERE student_id = @stud;
            DELETE FROM enrollment WHERE student_id = @stud;
            DELETE FROM coordinator_history;
            DELETE FROM coordinator_state;
            DELETE FROM unsafe_fencing_sandbox_assignments;
            DELETE FROM unsafe_fencing_sandbox_intents;
            UPDATE unsafe_fencing_sandbox_groups SET seats = 1, available = 1 WHERE group_id = 'UNSAFE-SANDBOX-G1';
            UPDATE student SET active_count = 0, active_ects = 0.0 WHERE id = @stud;
            UPDATE discipline_group SET available = seats, closed = FALSE WHERE id IN ('DISC-LR6-PRIM-FULL', 'DISC-LR6-SEC-TWO');", conn))
        {
            cleanup.Parameters.AddWithValue("stud", studentId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData("/v1/history?limit=0", "invalid_limit")]
    [InlineData("/v1/history?limit=501", "invalid_limit")]
    [InlineData("/v1/history?limit=abc", "invalid_limit")]
    [InlineData("/v1/history?include_isolated_test=abc", "invalid_include_isolated_test")]
    [InlineData("/v1/history/check?scope=invalid", "invalid_scope")]
    public async Task Dpc_O11_HistoryEndpoints_InvalidQueryParameters_Return400ProblemDetails(string url, string expectedErrorCode)
    {
        using var dpc = _factory.CreateClient();
        dpc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

        using var resp = await dpc.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(expectedErrorCode, doc.RootElement.GetProperty("error_code").GetString());
    }

    [SkippableFact]
    public async Task Dpc_O11_HistoryEndpoints_ValidAndDefaultParameters_Return200()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var dpc = _factory.CreateClient();
        dpc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

        foreach (string validUrl in new[]
        {
            "/v1/history",
            "/v1/history?limit=1&include_isolated_test=false",
            "/v1/history?limit=500&include_isolated_test=true",
            "/v1/history/check",
            "/v1/history/check?scope=production",
            "/v1/history/check?scope=unsafe_test"
        })
        {
            using var resp = await dpc.GetAsync(validUrl);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }
}
