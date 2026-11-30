using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnrollmentService.Services;
using EnrollmentService.Services.Processing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed partial class E2EHttpEndpointTests
{
    [SkippableFact]
    public async Task JointScenario_NonExistentEnrollmentId_RejectedAndNoRoster()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-joint-ne";
        string groupId = "GRP-E2E-JOINT-NE";
        string discId = "DISC-E2E-JOINT-NE";
        Guid fakeEnrollmentId = Guid.NewGuid();
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    enrollment_id = fakeEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json");

            var resp = await client.PostAsync("/v1/enrollment-requests", content);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            createdRequestId = Guid.Parse(doc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            var pollResp = await client.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("rejected", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(0L, rosterCount);

            // Перевіряємо, що enrollment_id обнулено (FK violation), а requested_enrollment_id збережено
            await using var cmdReq = new NpgsqlCommand("SELECT enrollment_id, requested_enrollment_id FROM enrollment_requests WHERE id = @id;", conn);
            cmdReq.Parameters.AddWithValue("id", createdRequestId.Value);
            await using var reader = await cmdReq.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0), "enrollment_id має бути NULL при неіснуючому записі (FK violation)");
            Assert.Equal(fakeEnrollmentId, reader.GetGuid(1));
            await reader.CloseAsync();

            // Перевіряємо, що вільні місця в групі не зменшилися
            await using var cmdSeats = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
            cmdSeats.Parameters.AddWithValue("id", groupId);
            int availableSeats = (int)(await cmdSeats.ExecuteScalarAsync())!;
            Assert.Equal(5, availableSeats);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_NonExistentRequestedEnrollmentId_DpcSandboxDisabled_RejectedAndNoRoster()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-joint-dis";
        string groupId = "GRP-E2E-JOINT-DIS";
        string discId = "DISC-E2E-JOINT-DIS";
        Guid fakeEnrollmentId = Guid.NewGuid();
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: false);

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    enrollment_id = fakeEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json");

            var resp = await client.PostAsync("/v1/enrollment-requests", content);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            createdRequestId = Guid.Parse(doc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            var pollResp = await client.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("rejected", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(0L, rosterCount);

            await using var cmdReq = new NpgsqlCommand("SELECT enrollment_id, requested_enrollment_id FROM enrollment_requests WHERE id = @id;", conn);
            cmdReq.Parameters.AddWithValue("id", createdRequestId.Value);
            await using var reader = await cmdReq.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0), "enrollment_id має бути NULL при неіснуючому записі");
            Assert.Equal(fakeEnrollmentId, reader.GetGuid(1));
            await reader.CloseAsync();

            await using var cmdSeats = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
            cmdSeats.Parameters.AddWithValue("id", groupId);
            int availableSeats = (int)(await cmdSeats.ExecuteScalarAsync())!;
            Assert.Equal(5, availableSeats);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_MismatchedGroupId_RejectedAndNoRoster()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-joint-mg";
        string groupId1 = "GRP-E2E-JOINT-MG1";
        string discId1 = "DISC-E2E-JOINT-MG1";
        string groupId2 = "GRP-E2E-JOINT-MG2";
        string discId2 = "DISC-E2E-JOINT-MG2";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            // Створюємо Web-запис у групі 1
            var webClient = await CreateAuthenticatedWebClientAsync(studentId);
            webClient.DefaultRequestHeaders.Add("Idempotency-Key", $"web-idem-{Guid.NewGuid():N}");

            var webResp = await webClient.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId1}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, webResp.StatusCode);
            var webJson = await webResp.Content.ReadAsStringAsync();
            using var webDoc = JsonDocument.Parse(webJson);
            Guid heldEnrollmentId = Guid.Parse(webDoc.RootElement.GetProperty("id").GetString()!);

            // Надсилаємо DPC-заявку для групи 2, але вказуємо enrollment_id від групи 1
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var dpcResp = await dpcClient.PostAsync("/v1/enrollment-requests", new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId2,
                    enrollment_id = heldEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, dpcResp.StatusCode);

            var dpcJson = await dpcResp.Content.ReadAsStringAsync();
            using var dpcDoc = JsonDocument.Parse(dpcJson);
            createdRequestId = Guid.Parse(dpcDoc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(dpcClient, createdRequestId.Value);

            var pollResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("rejected", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var checkReq = new NpgsqlCommand("SELECT rejection_reason FROM enrollment_requests WHERE id = @id;", conn);
            checkReq.Parameters.AddWithValue("id", createdRequestId.Value);
            string reason = (string)(await checkReq.ExecuteScalarAsync())!;
            Assert.Contains(groupId1, reason);
            Assert.Contains(groupId2, reason);

            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(0L, rosterCount);

            // Перевіряємо, що Web-запис для групи 1 не було підтверджено
            await using var checkEnr = new NpgsqlCommand("SELECT status FROM enrollment WHERE id = @id;", conn);
            checkEnr.Parameters.AddWithValue("id", heldEnrollmentId);
            string enrStatus = (string)(await checkEnr.ExecuteScalarAsync())!;
            Assert.Equal("held", enrStatus);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1, createdRequestId);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        }
    }

    [SkippableFact]
    public async Task JointScenario_MismatchedStudentOrGroup_RejectedAndNoRoster()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string student1 = "student-e2e-joint-m1";
        string student2 = "student-e2e-joint-m2";
        string groupId = "GRP-E2E-JOINT-M";
        string discId = "DISC-E2E-JOINT-M";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(student1, groupId, discId);
        await TestEnvironment.CleanupTestDataAsync(student2, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(student1, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestStudentAsync(student2, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            // Створюємо Web-запис для student1
            var webClient = await CreateAuthenticatedWebClientAsync(student1);
            webClient.DefaultRequestHeaders.Add("Idempotency-Key", $"web-idem-{Guid.NewGuid():N}");

            var webContent = new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json");
            var webResp = await webClient.PostAsync("/v1/enrollments", webContent);
            Assert.Equal(HttpStatusCode.Created, webResp.StatusCode);
            var webJson = await webResp.Content.ReadAsStringAsync();
            using var webDoc = JsonDocument.Parse(webJson);
            Guid heldEnrollmentId = Guid.Parse(webDoc.RootElement.GetProperty("id").GetString()!);

            // Надсилаємо DPC-заявку для student2, але вказуємо enrollment_id від student1
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var dpcContent = new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = student2,
                    group_id = groupId,
                    enrollment_id = heldEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json");

            var dpcResp = await dpcClient.PostAsync("/v1/enrollment-requests", dpcContent);
            Assert.Equal(HttpStatusCode.Accepted, dpcResp.StatusCode);

            var dpcJson = await dpcResp.Content.ReadAsStringAsync();
            using var dpcDoc = JsonDocument.Parse(dpcJson);
            createdRequestId = Guid.Parse(dpcDoc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(dpcClient, createdRequestId.Value);

            var pollResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("rejected", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(0L, rosterCount);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(student1, groupId, discId, createdRequestId);
            await TestEnvironment.CleanupTestDataAsync(student2, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_AlreadyConfirmedEnrollment_RejectedAndNoRoster()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-joint-ac";
        string groupId = "GRP-E2E-JOINT-AC";
        string discId = "DISC-E2E-JOINT-AC";
        Guid? regRequestId = null;
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var webClient = await CreateAuthenticatedWebClientAsync(studentId);
            webClient.DefaultRequestHeaders.Add("Idempotency-Key", $"web-idem-{Guid.NewGuid():N}");

            var webResp = await webClient.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, webResp.StatusCode);
            var webJson = await webResp.Content.ReadAsStringAsync();
            using var webDoc = JsonDocument.Parse(webJson);
            Guid heldEnrollmentId = Guid.Parse(webDoc.RootElement.GetProperty("id").GetString()!);

            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            // Підтверджуємо запис через штатний маршрут РПО (POST /registrations -> decanate_roster -> confirmed)
            var regResp = await webClient.PostAsync($"/v1/enrollments/{heldEnrollmentId}/registrations", null);
            Assert.Equal(HttpStatusCode.Accepted, regResp.StatusCode);
            using var regDoc = JsonDocument.Parse(await regResp.Content.ReadAsStringAsync());
            regRequestId = Guid.Parse(regDoc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(dpcClient, regRequestId.Value);

            string? confirmedStatus = null;
            for (int i = 0; i < 40; i++)
            {
                var getResp = await webClient.GetAsync($"/v1/enrollments/{heldEnrollmentId}");
                if (getResp.StatusCode == HttpStatusCode.OK)
                {
                    using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
                    confirmedStatus = getDoc.RootElement.GetProperty("status").GetString();
                    if (confirmedStatus == "confirmed") break;
                }
                await Task.Delay(50);
            }
            Assert.Equal("confirmed", confirmedStatus);

            // Тепер передаємо цей вже підтверджений запис у DPC
            var dpcResp = await dpcClient.PostAsync("/v1/enrollment-requests", new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    enrollment_id = heldEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, dpcResp.StatusCode);

            var dpcJson = await dpcResp.Content.ReadAsStringAsync();
            using var dpcDoc = JsonDocument.Parse(dpcJson);
            createdRequestId = Guid.Parse(dpcDoc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(dpcClient, createdRequestId.Value);

            var pollResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("rejected", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(0L, rosterCount);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
            if (regRequestId.HasValue)
            {
                await TestEnvironment.CleanupTestDataAsync(null, null, null, regRequestId);
            }
        }
    }

    [SkippableFact]
    public async Task JointScenario_Success_WebHeld_ThenConfirmedByDpcWorker()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-joint-ok";
        string groupId = "GRP-E2E-JOINT-OK";
        string discId = "DISC-E2E-JOINT-OK";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var webClient = await CreateAuthenticatedWebClientAsync(studentId);
            webClient.DefaultRequestHeaders.Add("Idempotency-Key", $"web-idem-{Guid.NewGuid():N}");

            var webResp = await webClient.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, webResp.StatusCode);
            var webJson = await webResp.Content.ReadAsStringAsync();
            using var webDoc = JsonDocument.Parse(webJson);
            Guid heldEnrollmentId = Guid.Parse(webDoc.RootElement.GetProperty("id").GetString()!);
            Assert.Equal("held", webDoc.RootElement.GetProperty("status").GetString());

            // Передаємо enrollment_id до черги РПО
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var dpcResp = await dpcClient.PostAsync("/v1/enrollment-requests", new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    enrollment_id = heldEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, dpcResp.StatusCode);

            var dpcJson = await dpcResp.Content.ReadAsStringAsync();
            using var dpcDoc = JsonDocument.Parse(dpcJson);
            createdRequestId = Guid.Parse(dpcDoc.RootElement.GetProperty("id").GetString()!);

            await WaitForTerminalStatusAsync(dpcClient, createdRequestId.Value);

            var pollResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{createdRequestId.Value}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("done", pollDoc.RootElement.GetProperty("status").GetString());

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            // Перевіряємо, що запис enrollment перейшов у стан confirmed
            await using var cmdEnr = new NpgsqlCommand("SELECT status FROM enrollment WHERE id = @id;", conn);
            cmdEnr.Parameters.AddWithValue("id", heldEnrollmentId);
            string enrStatus = (string)(await cmdEnr.ExecuteScalarAsync())!;
            Assert.Equal("confirmed", enrStatus);

            // Перевіряємо запис у decanate_roster
            await using var cmdRoster = new NpgsqlCommand("SELECT assignment_type, enrollment_id FROM decanate_roster WHERE request_id = @id;", conn);
            cmdRoster.Parameters.AddWithValue("id", createdRequestId.Value);
            await using var reader = await cmdRoster.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("joint_web_enrollment", reader.GetString(0));
            Assert.Equal(heldEnrollmentId, reader.GetGuid(1));
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_EnrollmentDeletedBeforeProcessing_RejectedByRequestedEnrollmentId()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-del-before";
        string groupId = "GRP-E2E-DEL-BEFORE";
        string discId = "DISC-E2E-DEL-BEFORE";
        Guid heldEnrollmentId = Guid.NewGuid();
        Guid testRequestId = Guid.NewGuid();

        var processor = _factory.Services.GetRequiredService<EnrollmentRequestProcessor>();
        var requestReachedWorker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProcessingToProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Реєструємо строго ізольований перехоплювач для конкретного testRequestId:
        // Жоден інший запит у системі чи паралельному тесті не буде зупинено або заблоковано.
        using var hookRegistration = processor.RegisterPreProcessingHook(testRequestId, async (item) =>
        {
            requestReachedWorker.TrySetResult(true);
            await allowProcessingToProceed.Task;
        });

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 4, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            await using var conn = await TestEnvironment.OpenConnectionAsync();

            // 1. Створюємо запис enrollment у стані held
            await using (var insEnr = new NpgsqlCommand(@"
                INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                VALUES (@id, @sid, @gid, @did, 'held', 1, NOW(), NOW() + INTERVAL '15 minutes');", conn))
            {
                insEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId);
                insEnr.Parameters.AddWithValue("did", discId);
                await insEnr.ExecuteNonQueryAsync();
            }

            // 2. Створюємо пов'язаний DPC-запит через API
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    request_id = testRequestId,
                    enrollment_id = heldEnrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json");

            var resp = await client.PostAsync("/v1/enrollment-requests", content);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

            // 3. Переконуємося, що запит збережено в черзі, але ще не оброблено (воркер зупинений на точці синхронізації)
            await requestReachedWorker.Task;

            await using (var checkQueued = new NpgsqlCommand("SELECT status FROM enrollment_requests WHERE id = @id;", conn))
            {
                checkQueued.Parameters.AddWithValue("id", testRequestId);
                string currentStatus = (string)(await checkQueued.ExecuteScalarAsync())!;
                Assert.Equal("queued", currentStatus);
            }

            // 4. Видаляємо Web-запис до початку виконання обробки
            await using (var delEnr = new NpgsqlCommand("DELETE FROM enrollment WHERE id = @id;", conn))
            {
                delEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                int deleted = await delEnr.ExecuteNonQueryAsync();
                Assert.Equal(1, deleted);
            }

            // Перевіряємо, що каскадний FK ON DELETE SET NULL обнулив enrollment_id,
            // але requested_enrollment_id зберіг первинний GUID клієнта
            await using (var checkReq = new NpgsqlCommand(@"
                SELECT enrollment_id, requested_enrollment_id
                FROM enrollment_requests
                WHERE id = @reqId;", conn))
            {
                checkReq.Parameters.AddWithValue("reqId", testRequestId);
                await using var reader = await checkReq.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.IsDBNull(0), "enrollment_id мав бути обнулений через ON DELETE SET NULL");
                Assert.Equal(heldEnrollmentId, reader.GetGuid(1));
            }

            // 5. Тільки після цього дозволяємо воркеру обробку запиту
            allowProcessingToProceed.TrySetResult(true);

            // 6. Очікуємо завершення обробки фоновим воркером
            await WaitForTerminalStatusAsync(client, testRequestId);

            // 7. Перевіряємо, що заявка відхилена, а не пішла в автономну обробку
            await using (var finalCheck = new NpgsqlCommand(@"
                SELECT status, rejection_reason
                FROM enrollment_requests
                WHERE id = @reqId;", conn))
            {
                finalCheck.Parameters.AddWithValue("reqId", testRequestId);
                await using var reader = await finalCheck.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("rejected", reader.GetString(0));
                Assert.Contains("не знайдено або було видалено", reader.GetString(1));
            }

            // 8. Перевіряємо, що в decanate_roster нічого не створено
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @id;", conn);
            {
                cmdRoster.Parameters.AddWithValue("id", testRequestId);
                long count = (long)(await cmdRoster.ExecuteScalarAsync())!;
                Assert.Equal(0L, count);
            }
        }
        finally
        {
            // Гарантуємо негайне звільнення фонового воркера навіть при виключеннях або збоях Assert
            allowProcessingToProceed.TrySetResult(true);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);
        }
    }

    [SkippableFact]
    public async Task Enrollment_AlreadyDirectlyConfirmed_SubmittingToRegistrations_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-reg-already-conf";
        string groupId = "GRP-REG-ALREADY-CONF";
        string discId = "DISC-REG-ALREADY-CONF";
        Guid? regRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            client.DefaultRequestHeaders.Remove("Idempotency-Key");
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Перша реєстрація у відомості деканату через чергу РПО (held -> done -> confirmed)
            var firstRegResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/registrations", null);
            Assert.Equal(HttpStatusCode.Accepted, firstRegResp.StatusCode);
            using var firstRegDoc = JsonDocument.Parse(await firstRegResp.Content.ReadAsStringAsync());
            regRequestId = Guid.Parse(firstRegDoc.RootElement.GetProperty("id").GetString()!);

            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
            await WaitForTerminalStatusAsync(dpcClient, regRequestId.Value);

            string? webStatus = null;
            for (int i = 0; i < 40; i++)
            {
                var getResp = await client.GetAsync($"/v1/enrollments/{enrollmentId}");
                if (getResp.StatusCode == HttpStatusCode.OK)
                {
                    using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
                    webStatus = getDoc.RootElement.GetProperty("status").GetString();
                    if (webStatus == "confirmed") break;
                }
                await Task.Delay(50);
            }
            Assert.Equal("confirmed", webStatus);

            // Повторна спроба відправити вже підтверджений запис до черги РПО decanate_roster
            var regResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/registrations", null);
            Assert.Equal(HttpStatusCode.Conflict, regResp.StatusCode);
            var regErrJson = await regResp.Content.ReadAsStringAsync();
            using var regErrDoc = JsonDocument.Parse(regErrJson);
            Assert.Equal("enrollment_not_held", regErrDoc.RootElement.GetProperty("error_code").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, regRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_CancelAttemptAfterDpcCommit_RejectsCancelAndKeepsConfirmedConsistency()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-e2e-cancel-after-dpc";
        string groupId = "GRP-CANCEL-AFTER-DPC";
        string discId = "DISC-CANCEL-AFTER-DPC";
        Guid testRequestId = Guid.NewGuid();

        var processor = _factory.Services.GetRequiredService<EnrollmentRequestProcessor>();
        var dpcCommitReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWebNotifyToProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Перехоплюємо виконання воркера РПО СТРОГО після COMMIT DPC (запис у decanate_roster зафіксовано),
        // але ДО виклику Web-нотифікатора NotifyRosterRecordedAsync.
        using var hookRegistration = processor.RegisterPostCommitBeforeNotificationHook(testRequestId, async (item) =>
        {
            dpcCommitReached.TrySetResult(true);
            await allowWebNotifyToProceed.Task;
        });

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");

            // 1. Web створює held-запис (місце у групі 5 -> 4, student activeCount 0 -> 1)
            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            client.DefaultRequestHeaders.Remove("Idempotency-Key");
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // 2. Ставимо запис у чергу РПО для внесення до відомості decanate_roster
            var clientDpc = _factory.CreateClient();
            clientDpc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var reqContent = new StringContent(
                JsonSerializer.Serialize(new
                {
                    student_id = studentId,
                    group_id = groupId,
                    request_id = testRequestId,
                    enrollment_id = enrollmentId.ToString("D")
                }),
                Encoding.UTF8,
                "application/json");

            var dpcResp = await clientDpc.PostAsync("/v1/enrollment-requests", reqContent);
            Assert.Equal(HttpStatusCode.Accepted, dpcResp.StatusCode);

            // 3. Очікуємо, поки воркер РПО виконає COMMIT у транзакції DPC (студент у відомості decanate_roster, request_id = done)
            await dpcCommitReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Переконуємося, що в БД у decanate_roster запис ВЖЕ зафіксовано
            await using (var connCheck = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", connCheck);
                cmdRoster.Parameters.AddWithValue("eid", enrollmentId);
                long rCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
                Assert.Equal(1L, rCount);
            }

            // 4. ТЕПЕР (до сповіщення Web) надходить студентський запит на скасування POST /cancel:
            // Web повинен виявити наявність запису у decanate_roster, ВІДХИЛИТИ скасування з кодом 409 Conflict,
            // НЕ повертати місце у групу, НЕ зменшувати active_count студента та перевести статус у confirmed.
            var cancelResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, cancelResp.StatusCode);
            var cancelErrJson = await cancelResp.Content.ReadAsStringAsync();
            using var cancelErrDoc = JsonDocument.Parse(cancelErrJson);
            Assert.Equal("enrollment_already_confirmed", cancelErrDoc.RootElement.GetProperty("error_code").GetString());

            // 5. Перевіряємо інваріанти БД одразу після спроби скасування:
            await using (var connState = await TestEnvironment.OpenConnectionAsync())
            {
                // Вільні місця: мають залишитися 4 (місце НЕ повернуто у пул)
                await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", connState);
                cmdGrp.Parameters.AddWithValue("gid", groupId);
                int avail = (int)(await cmdGrp.ExecuteScalarAsync())!;
                Assert.Equal(4, avail);

                // Статистика студента: active_count має залишитися 1 (НЕ зменшено)
                await using var cmdStud = new NpgsqlCommand("SELECT active_count, active_ects FROM student WHERE id = @sid;", connState);
                cmdStud.Parameters.AddWithValue("sid", studentId);
                await using var rdr = await cmdStud.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(1, rdr.GetInt32(0));
                Assert.Equal(3.0m, rdr.GetDecimal(1));
                await rdr.CloseAsync();

                // Статус enrollment: переведено у confirmed (а не cancelled)
                await using var cmdEnr = new NpgsqlCommand("SELECT status FROM enrollment WHERE id = @eid;", connState);
                cmdEnr.Parameters.AddWithValue("eid", enrollmentId);
                string enrStatus = (string)(await cmdEnr.ExecuteScalarAsync())!;
                Assert.Equal("confirmed", enrStatus);
            }

            // 6. Дозволяємо воркеру РПО завершити сповіщення Web
            allowWebNotifyToProceed.TrySetResult(true);

            // Очікуємо термінального стану заявки DPC
            await WaitForTerminalStatusAsync(clientDpc, testRequestId);

            // Перевіряємо остаточний статус заявки
            var pollResp = await clientDpc.GetAsync($"/v1/enrollment-requests/{testRequestId}");
            var pollJson = await pollResp.Content.ReadAsStringAsync();
            using var pollDoc = JsonDocument.Parse(pollJson);
            Assert.Equal("done", pollDoc.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            allowWebNotifyToProceed.TrySetResult(true);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_DelayedWebNotificationAfterExpiresAt_SuccessfullyConfirmsRosterEnrollment()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-delayed-notify-exp";
        string groupId = "GRP-DELAYED-NOTIFY-EXP";
        string discId = "DISC-DELAYED-NOTIFY-EXP";
        Guid heldEnrollmentId = Guid.NewGuid();
        Guid testRequestId = Guid.NewGuid();

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 1, activeEcts: 3.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 4, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 3.0m, dpcSandboxEnabled: true);

            await using var conn = await TestEnvironment.OpenConnectionAsync();

            // 1. Створюємо запис enrollment у стані held, але зі строком expires_at У МИНУЛОМУ (наприклад, -10 хвилин тому)
            DateTimeOffset expiredPast = DateTimeOffset.UtcNow.AddMinutes(-10);
            await using (var insEnr = new NpgsqlCommand(@"
                INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                VALUES (@id, @sid, @gid, @did, 'held', 1, @created, @expires);", conn))
            {
                insEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId);
                insEnr.Parameters.AddWithValue("did", discId);
                insEnr.Parameters.AddWithValue("created", expiredPast.AddMinutes(-15));
                insEnr.Parameters.AddWithValue("expires", expiredPast);
                await insEnr.ExecuteNonQueryAsync();
            }

            // 2. Створюємо заявку enrollment_requests у стані 'done' (DPC транзакція успішно завершена)
            await using (var insReq = new NpgsqlCommand(@"
                INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, enrollment_id)
                VALUES (@rid, @sid, @gid, 'done', NOW(), @eid);", conn))
            {
                insReq.Parameters.AddWithValue("rid", testRequestId);
                insReq.Parameters.AddWithValue("sid", studentId);
                insReq.Parameters.AddWithValue("gid", groupId);
                insReq.Parameters.AddWithValue("eid", heldEnrollmentId);
                await insReq.ExecuteNonQueryAsync();
            }

            // 3. Вносимо запис до decanate_roster (імітація: РПО успішно зафіксував студента у відомості,
            // коли резервування було чинним, але мережеве сповіщення затрималося понад 15 хвилин)
            await using (var insRoster = new NpgsqlCommand(@"
                INSERT INTO decanate_roster (request_id, student_id, group_id, discipline_id, ects, enrollment_id, assignment_type, created_at)
                VALUES (@rid, @sid, @gid, @did, 3.0, @eid, 'joint_web_enrollment', @fin);", conn))
            {
                insRoster.Parameters.AddWithValue("rid", testRequestId);
                insRoster.Parameters.AddWithValue("sid", studentId);
                insRoster.Parameters.AddWithValue("gid", groupId);
                insRoster.Parameters.AddWithValue("did", discId);
                insRoster.Parameters.AddWithValue("eid", heldEnrollmentId);
                insRoster.Parameters.AddWithValue("fin", DateTimeOffset.UtcNow);
                await insRoster.ExecuteNonQueryAsync();
            }

            // 4. Перевіряємо, що фоновий очищувач прострочених записів НЕ експірує цей запис (бо він у відомості)
            var enrollmentService = _factory.Services.GetRequiredService<EnrollmentService.Services.EnrollmentService>();
            var repo = _factory.Services.GetRequiredService<EnrollmentService.Repositories.EnrollmentRepository>();
            int expiredCount = await repo.ExpireStaleHeldEnrollmentsAsync();
            Assert.Equal(0, expiredCount);

            // 5. Викликаємо затримане підтвердження через ConfirmEnrollmentDetailedAsync:
            // Попри expires_at < NOW(), метод ПОВИНЕН підтвердити запис (Success), оскільки факт офіційного
            // внесення до відомості деканату вже зафіксовано в decanate_roster.
            var result = await enrollmentService.ConfirmEnrollmentDetailedAsync(heldEnrollmentId, testRequestId);
            Assert.Equal(RosterConfirmationResult.Success, result);

            // 6. Перевіряємо оновлення в базі: статус став confirmed, version інкрементовано
            await using (var chkCmd = new NpgsqlCommand("SELECT status, version FROM enrollment WHERE id = @eid;", conn))
            {
                chkCmd.Parameters.AddWithValue("eid", heldEnrollmentId);
                await using var rdr = await chkCmd.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal("confirmed", rdr.GetString(0));
                Assert.Equal(2, rdr.GetInt32(1));
            }

            // 7. Ідемпотентний повтор виклику повертає AlreadyConfirmed
            var repeatResult = await enrollmentService.ConfirmEnrollmentDetailedAsync(heldEnrollmentId, testRequestId);
            Assert.Equal(RosterConfirmationResult.AlreadyConfirmed, repeatResult);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_DirectWebConfirmAfterExpiresAt_WithExistingDecanateRoster_ConfirmsWithoutSeatRefund()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-dir-confirm-exp";
        string groupId = "GRP-DIR-CONFIRM-EXP";
        string discId = "DISC-DIR-CONFIRM-EXP";
        Guid heldEnrollmentId = Guid.NewGuid();
        Guid testRequestId = Guid.NewGuid();

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);

        try
        {
            // Створюємо студента (1 активний запис, 3.0 ECTS) та групу (5 місць, 4 вільні, бо 1 місце зайняте цим записом)
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 1, activeEcts: 3.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 4, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 3.0m, dpcSandboxEnabled: true);

            await using var conn = await TestEnvironment.OpenConnectionAsync();

            // 1. Створюємо запис enrollment у стані held, але зі строком expires_at У МИНУЛОМУ (-10 хвилин тому)
            DateTimeOffset expiredPast = DateTimeOffset.UtcNow.AddMinutes(-10);
            await using (var insEnr = new NpgsqlCommand(@"
                INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                VALUES (@id, @sid, @gid, @did, 'held', 1, @created, @expires);", conn))
            {
                insEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId);
                insEnr.Parameters.AddWithValue("did", discId);
                insEnr.Parameters.AddWithValue("created", expiredPast.AddMinutes(-15));
                insEnr.Parameters.AddWithValue("expires", expiredPast);
                await insEnr.ExecuteNonQueryAsync();
            }

            // 2. Створюємо заявку enrollment_requests у стані 'done' (DPC транзакція успішно завершена)
            await using (var insReq = new NpgsqlCommand(@"
                INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, enrollment_id)
                VALUES (@rid, @sid, @gid, 'done', NOW(), @eid);", conn))
            {
                insReq.Parameters.AddWithValue("rid", testRequestId);
                insReq.Parameters.AddWithValue("sid", studentId);
                insReq.Parameters.AddWithValue("gid", groupId);
                insReq.Parameters.AddWithValue("eid", heldEnrollmentId);
                await insReq.ExecuteNonQueryAsync();
            }

            // 3. Вносимо запис до decanate_roster (РПО зафіксував студента у відомості, сповіщення Web затрималося)
            await using (var insRoster = new NpgsqlCommand(@"
                INSERT INTO decanate_roster (request_id, student_id, group_id, discipline_id, ects, enrollment_id, assignment_type, created_at)
                VALUES (@rid, @sid, @gid, @did, 3.0, @eid, 'joint_web_enrollment', @fin);", conn))
            {
                insRoster.Parameters.AddWithValue("rid", testRequestId);
                insRoster.Parameters.AddWithValue("sid", studentId);
                insRoster.Parameters.AddWithValue("gid", groupId);
                insRoster.Parameters.AddWithValue("did", discId);
                insRoster.Parameters.AddWithValue("eid", heldEnrollmentId);
                insRoster.Parameters.AddWithValue("fin", DateTimeOffset.UtcNow);
                await insRoster.ExecuteNonQueryAsync();
            }

            // 4. Студент надсилає прямий HTTP-запит POST /v1/enrollments/{id}/confirm
            var client = await CreateAuthenticatedWebClientAsync(studentId);

            var confirmResp = await client.PostAsync($"/v1/enrollments/{heldEnrollmentId}/confirm", null);
            Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);

            var confirmJson = await confirmResp.Content.ReadAsStringAsync();
            using var confirmDoc = JsonDocument.Parse(confirmJson);
            Assert.Equal("confirmed", confirmDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(heldEnrollmentId.ToString("D"), confirmDoc.RootElement.GetProperty("id").GetString());

            // 5. Перевіряємо інваріанти БД: місце НЕ повернене у групу, ліміти студента не зменшені
            await using (var chkConn = await TestEnvironment.OpenConnectionAsync())
            {
                // Вільні місця: повинні залишитися 4 із 5 (місце закріплене за студентом, НЕ повернуто)
                await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", chkConn);
                cmdGrp.Parameters.AddWithValue("gid", groupId);
                int avail = (int)(await cmdGrp.ExecuteScalarAsync())!;
                Assert.Equal(4, avail);

                // Статистика студента: active_count = 1, active_ects = 3.0
                await using var cmdStud = new NpgsqlCommand("SELECT active_count, active_ects FROM student WHERE id = @sid;", chkConn);
                cmdStud.Parameters.AddWithValue("sid", studentId);
                await using var rdr = await cmdStud.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(1, rdr.GetInt32(0));
                Assert.Equal(3.0m, rdr.GetDecimal(1));
                await rdr.CloseAsync();

                // Статус enrollment: 'confirmed'
                await using var cmdEnr = new NpgsqlCommand("SELECT status, version FROM enrollment WHERE id = @eid;", chkConn);
                cmdEnr.Parameters.AddWithValue("eid", heldEnrollmentId);
                await using var enrRdr = await cmdEnr.ExecuteReaderAsync();
                Assert.True(await enrRdr.ReadAsync());
                Assert.Equal("confirmed", enrRdr.GetString(0));
                Assert.Equal(2, enrRdr.GetInt32(1));
                await enrRdr.CloseAsync();
            }

            // 6. Ідемпотентний повторний виклик POST /confirm також повертає OK зі статусом confirmed
            var secondResp = await client.PostAsync($"/v1/enrollments/{heldEnrollmentId}/confirm", null);
            Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, testRequestId);
        }
    }

    [SkippableFact]
    public async Task JointScenario_PatchGroup_WhenAlreadyInDecanateRosterButStillHeld_Returns409AndSyncsConfirmed()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-patch-roster";
        string groupId1 = "GRP-E2E-PATCH-R1";
        string discId1 = "DISC-E2E-PATCH-R1";
        string groupId2 = "GRP-E2E-PATCH-R2";
        string discId2 = "DISC-E2E-PATCH-R2";
        Guid heldEnrollmentId = Guid.NewGuid();
        Guid testRequestId = Guid.NewGuid();

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 1, activeEcts: 3.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 4, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            await using var conn = await TestEnvironment.OpenConnectionAsync();

            await using (var insEnr = new NpgsqlCommand(@"
                INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                VALUES (@id, @sid, @gid, @did, 'held', 1, NOW(), @expires);", conn))
            {
                insEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId1);
                insEnr.Parameters.AddWithValue("did", discId1);
                insEnr.Parameters.AddWithValue("expires", DateTimeOffset.UtcNow.AddMinutes(15));
                await insEnr.ExecuteNonQueryAsync();
            }

            await using (var insReq = new NpgsqlCommand(@"
                INSERT INTO enrollment_requests (id, student_id, group_id, status, created_at, enrollment_id)
                VALUES (@rid, @sid, @gid, 'done', NOW(), @eid);", conn))
            {
                insReq.Parameters.AddWithValue("rid", testRequestId);
                insReq.Parameters.AddWithValue("sid", studentId);
                insReq.Parameters.AddWithValue("gid", groupId1);
                insReq.Parameters.AddWithValue("eid", heldEnrollmentId);
                await insReq.ExecuteNonQueryAsync();
            }

            await using (var insRoster = new NpgsqlCommand(@"
                INSERT INTO decanate_roster (request_id, student_id, group_id, discipline_id, ects, enrollment_id, assignment_type, created_at)
                VALUES (@rid, @sid, @gid, @did, 3.0, @eid, 'joint_web_enrollment', NOW());", conn))
            {
                insRoster.Parameters.AddWithValue("rid", testRequestId);
                insRoster.Parameters.AddWithValue("sid", studentId);
                insRoster.Parameters.AddWithValue("gid", groupId1);
                insRoster.Parameters.AddWithValue("did", discId1);
                insRoster.Parameters.AddWithValue("eid", heldEnrollmentId);
                await insRoster.ExecuteNonQueryAsync();
            }

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            var patchContent = new StringContent(
                JsonSerializer.Serialize(new { group_id = groupId2 }),
                Encoding.UTF8,
                "application/json");

            var patchResp = await client.PatchAsync($"/v1/enrollments/{heldEnrollmentId}", patchContent);
            Assert.Equal(HttpStatusCode.Conflict, patchResp.StatusCode);

            var patchJson = await patchResp.Content.ReadAsStringAsync();
            using var patchDoc = JsonDocument.Parse(patchJson);
            Assert.Equal("enrollment_already_confirmed", patchDoc.RootElement.GetProperty("error_code").GetString());

            await using var chkConn = await TestEnvironment.OpenConnectionAsync();
            await using (var cmdEnr = new NpgsqlCommand("SELECT group_id, status, version FROM enrollment WHERE id = @eid;", chkConn))
            {
                cmdEnr.Parameters.AddWithValue("eid", heldEnrollmentId);
                await using var rdr = await cmdEnr.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(groupId1, rdr.GetString(0));
                Assert.Equal("confirmed", rdr.GetString(1));
                Assert.Equal(2, rdr.GetInt32(2));
            }

            await using (var cmdGrp1 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", chkConn))
            {
                cmdGrp1.Parameters.AddWithValue("gid", groupId1);
                Assert.Equal(4, (int)(await cmdGrp1.ExecuteScalarAsync())!);
            }

            await using (var cmdGrp2 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", chkConn))
            {
                cmdGrp2.Parameters.AddWithValue("gid", groupId2);
                Assert.Equal(5, (int)(await cmdGrp2.ExecuteScalarAsync())!);
            }

            await using (var cmdRoster = new NpgsqlCommand("SELECT group_id FROM decanate_roster WHERE enrollment_id = @eid;", chkConn))
            {
                cmdRoster.Parameters.AddWithValue("eid", heldEnrollmentId);
                Assert.Equal(groupId1, (string)(await cmdRoster.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1, testRequestId);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        }
    }

    [SkippableFact]
    public async Task JointScenario_PatchGroup_WhenHeldExpiredAndNotInRoster_Returns409AndMarksExpired()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-patch-exp";
        string groupId1 = "GRP-E2E-PATCH-E1";
        string discId1 = "DISC-E2E-PATCH-E1";
        string groupId2 = "GRP-E2E-PATCH-E2";
        string discId2 = "DISC-E2E-PATCH-E2";
        Guid heldEnrollmentId = Guid.NewGuid();

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 1, activeEcts: 3.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 4, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            await using var conn = await TestEnvironment.OpenConnectionAsync();
            DateTimeOffset expiredPast = DateTimeOffset.UtcNow.AddMinutes(-10);
            await using (var insEnr = new NpgsqlCommand(@"
                INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                VALUES (@id, @sid, @gid, @did, 'held', 1, @created, @expires);", conn))
            {
                insEnr.Parameters.AddWithValue("id", heldEnrollmentId);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId1);
                insEnr.Parameters.AddWithValue("did", discId1);
                insEnr.Parameters.AddWithValue("created", expiredPast.AddMinutes(-15));
                insEnr.Parameters.AddWithValue("expires", expiredPast);
                await insEnr.ExecuteNonQueryAsync();
            }

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            var patchContent = new StringContent(
                JsonSerializer.Serialize(new { group_id = groupId2 }),
                Encoding.UTF8,
                "application/json");

            var patchResp = await client.PatchAsync($"/v1/enrollments/{heldEnrollmentId}", patchContent);
            Assert.Equal(HttpStatusCode.Conflict, patchResp.StatusCode);

            var patchJson = await patchResp.Content.ReadAsStringAsync();
            using var patchDoc = JsonDocument.Parse(patchJson);
            Assert.Equal("enrollment_expired", patchDoc.RootElement.GetProperty("error_code").GetString());

            await using var chkConn = await TestEnvironment.OpenConnectionAsync();
            await using (var cmdEnr = new NpgsqlCommand("SELECT group_id, status FROM enrollment WHERE id = @eid;", chkConn))
            {
                cmdEnr.Parameters.AddWithValue("eid", heldEnrollmentId);
                await using var rdr = await cmdEnr.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(groupId1, rdr.GetString(0));
                Assert.Equal("expired", rdr.GetString(1));
            }

            await using (var cmdGrp1 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", chkConn))
            {
                cmdGrp1.Parameters.AddWithValue("gid", groupId1);
                Assert.Equal(5, (int)(await cmdGrp1.ExecuteScalarAsync())!);
            }

            await using (var cmdGrp2 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", chkConn))
            {
                cmdGrp2.Parameters.AddWithValue("gid", groupId2);
                Assert.Equal(5, (int)(await cmdGrp2.ExecuteScalarAsync())!);
            }

            await using (var cmdStud = new NpgsqlCommand("SELECT active_count, active_ects FROM student WHERE id = @sid;", chkConn))
            {
                cmdStud.Parameters.AddWithValue("sid", studentId);
                await using var rdr = await cmdStud.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(0, rdr.GetInt32(0));
                Assert.Equal(0.0m, rdr.GetDecimal(1));
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        }
    }
}
