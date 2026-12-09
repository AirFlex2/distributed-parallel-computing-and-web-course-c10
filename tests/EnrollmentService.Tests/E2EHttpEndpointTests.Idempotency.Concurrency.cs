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
    public async Task DpcQueue_ConcurrentRequestsWithSameKey_ProduceSingleRecordAndConsistentResponse()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-conc-idem";
        string groupId = "GRP-E2E-CIDEM-G1";
        string discId = "DISC-E2E-CIDEM-1";
        string idempotencyKey = $"idem-concurrent-{Guid.NewGuid():N}";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1));

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            var tasks = Enumerable.Range(0, 5).Select(async _ =>
            {
                var content = new StringContent(
                    JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                    Encoding.UTF8,
                    "application/json");
                content.Headers.Add("Idempotency-Key", idempotencyKey);
                return await client.PostAsync("/v1/enrollment-requests", content);
            }).ToList();

            var responses = await Task.WhenAll(tasks);
            var responseIds = new List<string>();

            foreach (var resp in responses)
            {
                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                responseIds.Add(doc.RootElement.GetProperty("id").GetString()!);
            }

            // Усі 5 конкурентних запитів повинні повернути ідентичний ID заявки
            string firstId = responseIds[0];
            createdRequestId = Guid.Parse(firstId);
            Assert.All(responseIds, id => Assert.Equal(firstId, id));

            // Дочікуємося завершення обробки заявки воркером
            await WaitForTerminalStatusAsync(client, createdRequestId.Value);

            // У базі повинен бути строго один запис enrollment_requests
            await using var conn = await TestEnvironment.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand("SELECT COUNT(*)::INT FROM enrollment_requests WHERE idempotency_key = @key;", conn);
            cmd.Parameters.AddWithValue("key", idempotencyKey);
            int count = (int)(await cmd.ExecuteScalarAsync())!;
            Assert.Equal(1, count);

            // Перевіряємо предметний ефект: рівно один запис у decanate_roster та рівно одне списане місце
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
    public async Task Web_O22_PostEnrollment_ConcurrentReplay_CreatesOnlyOneRecord()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-idem-conc";
        string groupId = "GRP-E2E-IDEM-CONC";
        string discId = "DISC-E2E-IDEM-CONC";
        string idempotencyKey = $"test-idem-conc-{Guid.NewGuid():N}";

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
                ects: 4.0m);

            var client1 = await CreateAuthenticatedWebClientAsync(studentId);
            client1.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);

            var client2 = await CreateAuthenticatedWebClientAsync(studentId);
            client2.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);

            var task1 = client1.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            var task2 = client2.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));

            var responses = await Task.WhenAll(task1, task2);

            Assert.Equal(HttpStatusCode.Created, responses[0].StatusCode);
            Assert.Equal(HttpStatusCode.Created, responses[1].StatusCode);

            var json1 = await responses[0].Content.ReadAsStringAsync();
            var json2 = await responses[1].Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            using var doc2 = JsonDocument.Parse(json2);

            string id1 = doc1.RootElement.GetProperty("id").GetString()!;
            string id2 = doc2.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(id1, id2);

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
    public async Task Web_O22_IdempotencyKey_ConcurrentDifferentPayload_OneSucceedsOneReturns422()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-idem-race";
        string groupId1 = "GRP-IDEM-RACE-1";
        string discId1 = "DISC-IDEM-RACE-1";
        string groupId2 = "GRP-IDEM-RACE-2";
        string discId2 = "DISC-IDEM-RACE-2";
        string idempotencyKey = $"race-ik-{Guid.NewGuid():N}";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client1 = await CreateAuthenticatedWebClientAsync(studentId);
            client1.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);

            var client2 = await CreateAuthenticatedWebClientAsync(studentId);
            client2.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);

            var task1 = client1.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId1}\"}}", Encoding.UTF8, "application/json"));
            var task2 = client2.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId2}\"}}", Encoding.UTF8, "application/json"));

            var responses = await Task.WhenAll(task1, task2);
            var statusCodes = responses.Select(r => r.StatusCode).ToList();

            Assert.Contains(HttpStatusCode.Created, statusCodes);
            Assert.Contains(HttpStatusCode.UnprocessableEntity, statusCodes);

            var failedResp = responses.First(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
            var failedJson = await failedResp.Content.ReadAsStringAsync();
            using var failedDoc = JsonDocument.Parse(failedJson);
            Assert.Equal("idempotency_key_payload_mismatch", failedDoc.RootElement.GetProperty("error_code").GetString());

            // Перевіряємо, що в базі створено рівно один запис
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM enrollment WHERE student_id = @sid;", conn);
                cmd.Parameters.AddWithValue("sid", studentId);
                long count = (long)(await cmd.ExecuteScalarAsync())!;
                Assert.Equal(1L, count);

                // Перевіряємо залишок місць: сума списаних місць у двох групах має дорівнювати рівно 1
                await using var cmdSeats1 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", conn);
                cmdSeats1.Parameters.AddWithValue("gid", groupId1);
                int a1 = (int)(await cmdSeats1.ExecuteScalarAsync())!;

                await using var cmdSeats2 = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", conn);
                cmdSeats2.Parameters.AddWithValue("gid", groupId2);
                int a2 = (int)(await cmdSeats2.ExecuteScalarAsync())!;

                Assert.Equal(9, a1 + a2); // 5 + 5 - 1 = 9
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId1, discId1);
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId2, discId2);
        }
    }

    [SkippableFact]
    public async Task Registrations_Idempotency_ConcurrentTwoRequests_OneEnqueuedOneReturnsExistingAccepted()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-reg-concurrent";
        string groupId = "GRP-REG-CONCUR";
        string discId = "DISC-REG-CONCUR";
        string ik = $"ik-concur-{Guid.NewGuid():N}";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Два одночасні запити з однаковим Idempotency-Key
            using var clientA = await CreateAuthenticatedWebClientAsync(studentId);
            using var reqA = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            reqA.Headers.Add("Idempotency-Key", ik);

            using var clientB = await CreateAuthenticatedWebClientAsync(studentId);
            using var reqB = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            reqB.Headers.Add("Idempotency-Key", ik);

            var taskA = clientA.SendAsync(reqA);
            var taskB = clientB.SendAsync(reqB);

            var responses = await Task.WhenAll(taskA, taskB);
            Assert.Equal(HttpStatusCode.Accepted, responses[0].StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, responses[1].StatusCode);

            var jsonA = await responses[0].Content.ReadAsStringAsync();
            var jsonB = await responses[1].Content.ReadAsStringAsync();
            using var docA = JsonDocument.Parse(jsonA);
            using var docB = JsonDocument.Parse(jsonB);

            Guid reqIdA = Guid.Parse(docA.RootElement.GetProperty("id").GetString()!);
            Guid reqIdB = Guid.Parse(docB.RootElement.GetProperty("id").GetString()!);

            Assert.Equal(reqIdA, reqIdB);
            Assert.Equal(responses[0].Headers.Location, responses[1].Headers.Location);

            // Очікуємо завершення обробки воркером РПО
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            bool isDone = false;
            for (int i = 0; i < 40 && !isDone; i++)
            {
                await Task.Delay(100);
                var getResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{reqIdA}");
                if (getResp.StatusCode == HttpStatusCode.OK)
                {
                    var getJson = await getResp.Content.ReadAsStringAsync();
                    using var getDoc = JsonDocument.Parse(getJson);
                    if (getDoc.RootElement.GetProperty("status").GetString() == "done")
                    {
                        isDone = true;
                    }
                }
            }
            Assert.True(isDone, "Конкурентна заявка мала успішно перейти у статус done");

            // Перевіряємо, що в БД створено РІВНО ОДНУ заявку з цим Idempotency-Key
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdReqCount = new NpgsqlCommand("SELECT COUNT(*) FROM enrollment_requests WHERE idempotency_key = @ik;", conn);
                cmdReqCount.Parameters.AddWithValue("ik", ik);
                long reqCount = (long)(await cmdReqCount.ExecuteScalarAsync())!;
                Assert.Equal(1L, reqCount);

                // Перевіряємо, що у decanate_roster створено РІВНО ОДИН запис для цього Web-запису
                await using var cmdRosterCount = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", conn);
                cmdRosterCount.Parameters.AddWithValue("eid", enrollmentId);
                long rosterCount = (long)(await cmdRosterCount.ExecuteScalarAsync())!;
                Assert.Equal(1L, rosterCount);

                // Перевіряємо, що Web-запис підтверджено (confirmed) і його версія збільшилась рівно 1 раз (1 -> 2)
                await using var cmdEnr = new NpgsqlCommand("SELECT status, version FROM enrollment WHERE id = @eid;", conn);
                cmdEnr.Parameters.AddWithValue("eid", enrollmentId);
                await using var readerEnr = await cmdEnr.ExecuteReaderAsync();
                Assert.True(await readerEnr.ReadAsync());
                Assert.Equal("confirmed", readerEnr.GetString(0));
                Assert.Equal(2, readerEnr.GetInt32(1));
                await readerEnr.CloseAsync();

                // Перевіряємо, що предметний ефект списання місця в групі виконано РІВНО один раз:
                // seats = 5, початковий available = 5, після створення запису held стало 4, при внесенні в roster повторного списання немає (залишається 4)
                await using var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", conn);
                cmdGrp.Parameters.AddWithValue("gid", groupId);
                int available = (int)(await cmdGrp.ExecuteScalarAsync())!;
                Assert.Equal(4, available);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task Registrations_Idempotency_ConcurrentTwoDifferentStudents_OneAcceptedOneConflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string student1 = "stud-cross-ik-1";
        string student2 = "stud-cross-ik-2";
        string groupId1 = "GRP-CROSS-IK-1";
        string groupId2 = "GRP-CROSS-IK-2";
        string discId1 = "DISC-CROSS-IK-1";
        string discId2 = "DISC-CROSS-IK-2";
        string sharedIk = $"ik-cross-{Guid.NewGuid():N}";

        await TestEnvironment.CleanupTestDataAsync(student1, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(student2, groupId2, discId2);

        try
        {
            await EnsureTestStudentAsync(student1, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestStudentAsync(student2, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            // Створюємо enrollment для студента 1
            var client1 = await CreateAuthenticatedWebClientAsync(student1);
            client1.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");
            var postResp1 = await client1.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId1}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp1.StatusCode);
            var json1 = await postResp1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            Guid enrollmentId1 = Guid.Parse(doc1.RootElement.GetProperty("id").GetString()!);

            // Створюємо enrollment для студента 2
            var client2 = await CreateAuthenticatedWebClientAsync(student2);
            client2.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");
            var postResp2 = await client2.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId2}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp2.StatusCode);
            var json2 = await postResp2.Content.ReadAsStringAsync();
            using var doc2 = JsonDocument.Parse(json2);
            Guid enrollmentId2 = Guid.Parse(doc2.RootElement.GetProperty("id").GetString()!);

            // Одночасно відправляємо POST /v1/enrollments/{id}/registrations зі спільним Idempotency-Key для двох різних студентів
            using var regClient1 = await CreateAuthenticatedWebClientAsync(student1);
            using var regReq1 = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId1}/registrations");
            regReq1.Headers.Add("Idempotency-Key", sharedIk);

            using var regClient2 = await CreateAuthenticatedWebClientAsync(student2);
            using var regReq2 = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId2}/registrations");
            regReq2.Headers.Add("Idempotency-Key", sharedIk);

            var task1 = regClient1.SendAsync(regReq1);
            var task2 = regClient2.SendAsync(regReq2);

            var responses = await Task.WhenAll(task1, task2);
            var statuses = responses.Select(r => r.StatusCode).ToList();

            // Завдяки глобальному унікальному індексу idx_enrollment_requests_idempotency_global:
            // Рівно один студент отримує 202 Accepted, а другий — 409 Conflict (idempotency_conflict)
            Assert.Contains(HttpStatusCode.Accepted, statuses);
            Assert.Contains(HttpStatusCode.Conflict, statuses);

            var conflictResp = responses.First(r => r.StatusCode == HttpStatusCode.Conflict);
            var conflictJson = await conflictResp.Content.ReadAsStringAsync();
            using var conflictDoc = JsonDocument.Parse(conflictJson);
            Assert.Equal("idempotency_conflict", conflictDoc.RootElement.GetProperty("error_code").GetString());

            var acceptedResp = responses.First(r => r.StatusCode == HttpStatusCode.Accepted);
            var acceptedJson = await acceptedResp.Content.ReadAsStringAsync();
            using var acceptedDoc = JsonDocument.Parse(acceptedJson);
            Guid acceptedReqId = Guid.Parse(acceptedDoc.RootElement.GetProperty("id").GetString()!);
            string acceptedStudent = acceptedDoc.RootElement.GetProperty("student_id").GetString()!;

            // Очікуємо завершення обробки прийнятої заявки
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            bool isDone = false;
            for (int i = 0; i < 40 && !isDone; i++)
            {
                await Task.Delay(100);
                var getResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{acceptedReqId}");
                if (getResp.StatusCode == HttpStatusCode.OK)
                {
                    var getJson = await getResp.Content.ReadAsStringAsync();
                    using var getDoc = JsonDocument.Parse(getJson);
                    if (getDoc.RootElement.GetProperty("status").GetString() == "done")
                    {
                        isDone = true;
                    }
                }
            }
            Assert.True(isDone, "Прийнята заявка мала успішно перейти у статус done");

            // Перевіряємо базу даних
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                // 1. Рівно ОДНА заявка в enrollment_requests з цим ключем
                await using var cmdCount = new NpgsqlCommand("SELECT COUNT(*) FROM enrollment_requests WHERE idempotency_key = @ik;", conn);
                cmdCount.Parameters.AddWithValue("ik", sharedIk);
                long reqCount = (long)(await cmdCount.ExecuteScalarAsync())!;
                Assert.Equal(1L, reqCount);

                // 2. Власник заявки відповідає прийнятому студенту
                await using var cmdOwner = new NpgsqlCommand("SELECT student_id FROM enrollment_requests WHERE idempotency_key = @ik;", conn);
                cmdOwner.Parameters.AddWithValue("ik", sharedIk);
                string ownerInDb = (string)(await cmdOwner.ExecuteScalarAsync())!;
                Assert.Equal(acceptedStudent, ownerInDb);

                // 3. У decanate_roster створено рівно один запис для цієї заявки
                await using var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE request_id = @rid;", conn);
                cmdRoster.Parameters.AddWithValue("rid", acceptedReqId);
                long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
                Assert.Equal(1L, rosterCount);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(student1, groupId1, discId1);
            await TestEnvironment.CleanupTestDataAsync(student2, groupId2, discId2);
        }
    }
}
