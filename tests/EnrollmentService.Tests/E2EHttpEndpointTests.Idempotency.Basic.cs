using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnrollmentService;
using EnrollmentService.Queues;
using EnrollmentService.Repositories;
using EnrollmentService.Services.Processing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed partial class E2EHttpEndpointTests
{
    [SkippableFact]
    public async Task DpcQueue_IdempotentReplay_WhenQueueIsFull_Returns202WithSameId()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-idem-full";
        string groupId = "GRP-E2E-IDEM-G1";
        string discId = "DISC-E2E-IDEM-1";
        string idempotencyKey = $"idem-full-queue-{Guid.NewGuid():N}";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            // 1. Надсилаємо початковий запит із ключем ідемпотентності
            var postContent = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                Encoding.UTF8,
                "application/json");
            postContent.Headers.Add("Idempotency-Key", idempotencyKey);

            var resp1 = await client.PostAsync("/v1/enrollment-requests", postContent);
            Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
            var json1 = await resp1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            string id1 = doc1.RootElement.GetProperty("id").GetString()!;
            createdRequestId = Guid.Parse(id1);

            // 2. Штучно заповнюємо чергу слотів до ліміту
            var queue = _factory.Services.GetRequiredService<IBoundedRequestQueue>();
            int reservedSlots = 0;
            while (queue.TryReserveSlot())
            {
                reservedSlots++;
            }

            try
            {
                // Переконуємося, що черга дійсно заповнена: новий невідомий запит отримує 429 з Retry-After: 1
                var newContent = new StringContent(
                    JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                    Encoding.UTF8,
                    "application/json");
                newContent.Headers.Add("Idempotency-Key", $"new-key-{Guid.NewGuid():N}");
                var resp429 = await client.PostAsync("/v1/enrollment-requests", newContent);
                Assert.Equal(HttpStatusCode.TooManyRequests, resp429.StatusCode);
                Assert.True(resp429.Headers.Contains("Retry-After"));

                // 3. ПОВТОР запиту з тим самим Idempotency-Key при заповненій черзі повертає 202 Accepted з тим самим ID!
                var retryContent = new StringContent(
                    JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                    Encoding.UTF8,
                    "application/json");
                retryContent.Headers.Add("Idempotency-Key", idempotencyKey);

                var retryResp = await client.PostAsync("/v1/enrollment-requests", retryContent);
                Assert.Equal(HttpStatusCode.Accepted, retryResp.StatusCode);
                var retryJson = await retryResp.Content.ReadAsStringAsync();
                using var retryDoc = JsonDocument.Parse(retryJson);
                string retryId = retryDoc.RootElement.GetProperty("id").GetString()!;
                Assert.Equal(id1, retryId);
            }
            finally
            {
                // Звільняємо штучно зарезервовані слоти, щоб воркер міг продовжити роботу
                for (int i = 0; i < reservedSlots; i++)
                {
                    queue.ReleaseSlot();
                }
            }

            // Дочікуємося завершення обробки заявки воркером
            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            // Перевіряємо предметний ефект: рівно один запис у відомості, списано рівно одне місце
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*)::INT FROM decanate_roster WHERE request_id = @reqId;", conn);
            cmdRoster.Parameters.AddWithValue("reqId", createdRequestId.Value);
            int rosterCount = (int)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(1, rosterCount);

            await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grpId;", conn);
            cmdGrp.Parameters.AddWithValue("grpId", groupId);
            int availableSeats = (int)(await cmdGrp.ExecuteScalarAsync())!;
            Assert.Equal(9, availableSeats);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task DpcQueue_IdempotentReplay_WithDifferentStudentId_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId1 = "student-e2e-diff-s1";
        string studentId2 = "student-e2e-diff-s2";
        string groupId = "GRP-E2E-DIFF-G1";
        string discId = "DISC-E2E-DIFF-1";
        string idempotencyKey = $"idem-diff-student-{Guid.NewGuid():N}";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId1, groupId, discId);
        await TestEnvironment.CleanupTestDataAsync(studentId2, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId1, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestStudentAsync(studentId2, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            // 1. Перший запит зі studentId1
            var postContent = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId1, group_id = groupId }),
                Encoding.UTF8,
                "application/json");
            postContent.Headers.Add("Idempotency-Key", idempotencyKey);

            var resp1 = await client.PostAsync("/v1/enrollment-requests", postContent);
            Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
            var json1 = await resp1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            createdRequestId = Guid.Parse(doc1.RootElement.GetProperty("id").GetString()!);

            // 2. Повторний запит із тим же ключем, але іншим studentId2 -> 409 Conflict (idempotency_conflict)
            var conflictContent = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId2, group_id = groupId }),
                Encoding.UTF8,
                "application/json");
            conflictContent.Headers.Add("Idempotency-Key", idempotencyKey);

            var conflictResp = await client.PostAsync("/v1/enrollment-requests", conflictContent);
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            var conflictJson = await conflictResp.Content.ReadAsStringAsync();
            using var conflictDoc = JsonDocument.Parse(conflictJson);
            Assert.Equal(409, conflictDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Contains("idempotency_conflict", conflictDoc.RootElement.GetProperty("type").GetString()!);

            // 3. Дочікуємося завершення першої заявки
            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            // 4. Перевіряємо предметний ефект: тільки studentId1 у відомості, списано 1 місце
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT student_id FROM decanate_roster WHERE request_id = @reqId;", conn);
            cmdRoster.Parameters.AddWithValue("reqId", createdRequestId.Value);
            string? enrolledStudent = (string?)(await cmdRoster.ExecuteScalarAsync());
            Assert.Equal(studentId1, enrolledStudent);

            await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grpId;", conn);
            cmdGrp.Parameters.AddWithValue("grpId", groupId);
            int availableSeats = (int)(await cmdGrp.ExecuteScalarAsync())!;
            Assert.Equal(9, availableSeats);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId1, groupId, discId, createdRequestId);
            await TestEnvironment.CleanupTestDataAsync(studentId2, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task DpcQueue_IdempotentReplay_WithDifferentGroupId_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-diff-grp";
        string groupId1 = "GRP-E2E-DGRP-G1";
        string groupId2 = "GRP-E2E-DGRP-G2";
        string discId = "DISC-E2E-DGRP-1";
        string idempotencyKey = $"idem-diff-group-{Guid.NewGuid():N}";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId1, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));
            await EnsureTestGroupAsync(groupId2, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            // 1. Перший запит із groupId1
            var postContent = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId1 }),
                Encoding.UTF8,
                "application/json");
            postContent.Headers.Add("Idempotency-Key", idempotencyKey);

            var resp1 = await client.PostAsync("/v1/enrollment-requests", postContent);
            Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
            var json1 = await resp1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            createdRequestId = Guid.Parse(doc1.RootElement.GetProperty("id").GetString()!);

            // 2. Повторний запит із тим же ключем, але іншим groupId2 -> 409 Conflict (idempotency_conflict)
            var conflictContent = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId2 }),
                Encoding.UTF8,
                "application/json");
            conflictContent.Headers.Add("Idempotency-Key", idempotencyKey);

            var conflictResp = await client.PostAsync("/v1/enrollment-requests", conflictContent);
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            var conflictJson = await conflictResp.Content.ReadAsStringAsync();
            using var conflictDoc = JsonDocument.Parse(conflictJson);
            Assert.Equal(409, conflictDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Contains("idempotency_conflict", conflictDoc.RootElement.GetProperty("type").GetString()!);

            // 3. Дочікуємося завершення першої заявки
            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            // 4. Перевіряємо предметний ефект: тільки groupId1 у відомості
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdRoster = new NpgsqlCommand("SELECT group_id FROM decanate_roster WHERE request_id = @reqId;", conn);
            cmdRoster.Parameters.AddWithValue("reqId", createdRequestId.Value);
            string? enrolledGroup = (string?)(await cmdRoster.ExecuteScalarAsync());
            Assert.Equal(groupId1, enrolledGroup);

            await using var cmdGrp1 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grpId;", conn);
            cmdGrp1.Parameters.AddWithValue("grpId", groupId1);
            int available1 = (int)(await cmdGrp1.ExecuteScalarAsync())!;
            Assert.Equal(9, available1);

            await using var cmdGrp2 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grpId;", conn);
            cmdGrp2.Parameters.AddWithValue("grpId", groupId2);
            int available2 = (int)(await cmdGrp2.ExecuteScalarAsync())!;
            Assert.Equal(10, available2);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId, createdRequestId);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId);
        }
    }

    [SkippableFact]
    public async Task DpcQueue_IdempotentReplay_GuaranteesSingleDatabaseRecord()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-single-rec";
        string groupId = "GRP-E2E-SREC-G1";
        string discId = "DISC-E2E-SREC-1";
        string idempotencyKey = $"idem-single-rec-{Guid.NewGuid():N}";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            for (int i = 0; i < 3; i++)
            {
                var content = new StringContent(
                    JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                    Encoding.UTF8,
                    "application/json");
                content.Headers.Add("Idempotency-Key", idempotencyKey);

                var resp = await client.PostAsync("/v1/enrollment-requests", content);
                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                string reqIdStr = doc.RootElement.GetProperty("id").GetString()!;
                if (createdRequestId == null)
                {
                    createdRequestId = Guid.Parse(reqIdStr);
                }
                else
                {
                    Assert.Equal(createdRequestId.Value.ToString("D"), reqIdStr);
                }
            }

            // Дочікуємося завершення обробки заявки воркером
            await WaitForTerminalStatusAsync(client, createdRequestId!.Value);

            // Перевіряємо базу даних: рівно один запис для даного ключа ідемпотентності
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand("SELECT COUNT(*)::INT FROM enrollment_requests WHERE idempotency_key = @key;", conn);
            cmd.Parameters.AddWithValue("key", idempotencyKey);
            int count = (int)(await cmd.ExecuteScalarAsync())!;
            Assert.Equal(1, count);

            // Перевіряємо предметний ефект: рівно один запис у відомості та одне списання місця
            await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*)::INT FROM decanate_roster WHERE request_id = @reqId;", conn);
            cmdRoster.Parameters.AddWithValue("reqId", createdRequestId.Value);
            int rosterCount = (int)(await cmdRoster.ExecuteScalarAsync())!;
            Assert.Equal(1, rosterCount);

            await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @grpId;", conn);
            cmdGrp.Parameters.AddWithValue("grpId", groupId);
            int availableSeats = (int)(await cmdGrp.ExecuteScalarAsync())!;
            Assert.Equal(9, availableSeats);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task Web_O22_IdempotencyKey_SamePayload_ReturnsSavedResultAndDoesNotDeductSeats()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-idem-1";
        string groupId = "GRP-E2E-IDEM-G1";
        string discId = "DISC-E2E-IDEM-1";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(
                groupId,
                discId,
                seats: 5,
                available: 5,
                opensAt: DateTimeOffset.UtcNow.AddDays(-1),
                closesAt: DateTimeOffset.UtcNow.AddDays(1),
                ects: 5.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", "test-idem-web-01");

            var content1 = new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json");
            var response1 = await client.PostAsync("/v1/enrollments", content1);

            Assert.Equal(HttpStatusCode.Created, response1.StatusCode);
            var loc1 = response1.Headers.Location?.ToString();
            Assert.NotNull(loc1);
            var json1 = await response1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            var root1 = doc1.RootElement;
            string id1 = root1.GetProperty("id").GetString()!;

            // Повторний запит із тим самим Idempotency-Key та тим самим тілом
            var content2 = new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json");
            var response2 = await client.PostAsync("/v1/enrollments", content2);

            Assert.Equal(HttpStatusCode.Created, response2.StatusCode);
            var loc2 = response2.Headers.Location?.ToString();
            Assert.Equal(loc1, loc2);
            var json2 = await response2.Content.ReadAsStringAsync();
            using var doc2 = JsonDocument.Parse(json2);
            var root2 = doc2.RootElement;
            string id2 = root2.GetProperty("id").GetString()!;
            Assert.Equal(id1, id2);

            // Перевіряємо стан БД: списано рівно одне місце (available = 4, записів = 1)
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
            cmdGrp.Parameters.AddWithValue("id", groupId);
            int available = (int)(await cmdGrp.ExecuteScalarAsync())!;
            Assert.Equal(4, available);

            await using var cmdCnt = new NpgsqlCommand("SELECT COUNT(*) FROM enrollment WHERE student_id = @sid;", conn);
            cmdCnt.Parameters.AddWithValue("sid", studentId);
            long cnt = (long)(await cmdCnt.ExecuteScalarAsync())!;
            Assert.Equal(1L, cnt);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task Web_O22_IdempotencyKey_DifferentPayload_Returns422UnprocessableContent()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-idem-2";
        string groupId1 = "GRP-E2E-IDEM-G2A";
        string groupId2 = "GRP-E2E-IDEM-G2B";
        string discId1 = "DISC-E2E-IDEM-2A";
        string discId2 = "DISC-E2E-IDEM-2B";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(
                groupId1,
                discId1,
                seats: 5,
                available: 5,
                opensAt: DateTimeOffset.UtcNow.AddDays(-1),
                closesAt: DateTimeOffset.UtcNow.AddDays(1),
                ects: 4.0m);

            await EnsureTestGroupAsync(
                groupId2,
                discId2,
                seats: 5,
                available: 5,
                opensAt: DateTimeOffset.UtcNow.AddDays(-1),
                closesAt: DateTimeOffset.UtcNow.AddDays(1),
                ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", "test-conflict-idem-key");

            // Перший запит
            var content1 = new StringContent($"{{\"group_id\": \"{groupId1}\"}}", Encoding.UTF8, "application/json");
            var response1 = await client.PostAsync("/v1/enrollments", content1);
            Assert.Equal(HttpStatusCode.Created, response1.StatusCode);

            // Другий запит із тим самим ключем, але іншою групою -> 422 Unprocessable Content
            var content2 = new StringContent($"{{\"group_id\": \"{groupId2}\"}}", Encoding.UTF8, "application/json");
            var response2 = await client.PostAsync("/v1/enrollments", content2);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response2.StatusCode);

            var json2 = await response2.Content.ReadAsStringAsync();
            using var doc2 = JsonDocument.Parse(json2);
            var root2 = doc2.RootElement;
            Assert.Equal(422, root2.GetProperty("status").GetInt32());
            Assert.Equal("idempotency_key_payload_mismatch", root2.GetProperty("error_code").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        }
    }

    [SkippableFact]
    public async Task PostEnrollment_MissingIdempotencyKey_Returns400BadRequest()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        var client = await CreateAuthenticatedWebClientAsync("student-1");

        var content = new StringContent("{\"group_id\": \"DISC-WEB-01\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/v1/enrollments", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(400, root.GetProperty("status").GetInt32());
        Assert.Contains("missing_idempotency_key", root.GetProperty("type").GetString());
    }

    [SkippableFact]
    public async Task PostEnrollment_EmptyOrWhitespaceIdempotencyKey_Returns400BadRequest()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        var client = await CreateAuthenticatedWebClientAsync("student-1");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "   ");

        var content = new StringContent("{\"group_id\": \"DISC-WEB-01\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/v1/enrollments", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.Contains("missing_idempotency_key", doc.RootElement.GetProperty("type").GetString());
    }

    [SkippableFact]
    public async Task PostEnrollment_TooLongIdempotencyKey_Returns400BadRequest()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        var client = await CreateAuthenticatedWebClientAsync("student-1");
        client.DefaultRequestHeaders.Add("Idempotency-Key", new string('x', 129));

        var content = new StringContent("{\"group_id\": \"DISC-WEB-01\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/v1/enrollments", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.Contains("invalid_idempotency_key", doc.RootElement.GetProperty("type").GetString());
    }
}
