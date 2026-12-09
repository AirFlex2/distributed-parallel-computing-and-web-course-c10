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

    [SkippableTheory]
    [InlineData("queued")]
    [InlineData("processing")]
    [InlineData("done")]
    [InlineData("rejected")]
    [InlineData("failed")]
    public async Task PostEnrollmentRequests_IdempotentReplay_AcrossAllFiveStates_Returns202(string expectedStatus)
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        var client = _factory.CreateClient();
        string studentId = "student-idemp-all-states";
        string groupId = "DISC-DPC-01";
        string discId = "DISC-DPC-01";
        Guid requestId = Guid.NewGuid();
        string ik = $"ik-all-states-{expectedStatus}-{Guid.NewGuid():N}";

        try
        {
            await EnsureTestStudentAsync(studentId);
            await EnsureTestGroupAsync(groupId, discId, seats: 10, available: 10, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand(@"
                    INSERT INTO enrollment_requests (
                        id, student_id, group_id, status, created_at, idempotency_key, request_payload_hash
                    ) VALUES (
                        @id, @studentId, @groupId, @status, NOW(), @ik, @hash
                    );", conn);
                cmd.Parameters.AddWithValue("id", requestId);
                cmd.Parameters.AddWithValue("studentId", studentId);
                cmd.Parameters.AddWithValue("groupId", groupId);
                cmd.Parameters.AddWithValue("status", expectedStatus);
                cmd.Parameters.AddWithValue("ik", ik);
                cmd.Parameters.AddWithValue("hash", $"{studentId}:{groupId}");
                await cmd.ExecuteNonQueryAsync();
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
            req.Headers.Add("Idempotency-Key", ik);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { student_id = studentId, group_id = groupId }),
                Encoding.UTF8,
                "application/json");

            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            Assert.Equal($"/v1/enrollment-requests/{requestId}", resp.Headers.Location?.ToString());

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(requestId.ToString(), root.GetProperty("id").GetString());
            string returnedStatus = root.GetProperty("status").GetString()!;
            if (expectedStatus == "queued")
            {
                Assert.True(returnedStatus is "queued" or "processing");
            }
            else
            {
                Assert.Equal(expectedStatus, returnedStatus);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, requestId);
        }
    }

    [SkippableFact]
    public async Task Registrations_Idempotency_RepeatBeforeProcessing_ReturnsSameAccepted()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-reg-idem-early";
        string groupId = "GRP-REG-IDEM-EARLY";
        string discId = "DISC-REG-IDEM-EARLY";
        string ik = $"ik-early-{Guid.NewGuid():N}";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);

        var options = _factory.Services.GetRequiredService<ServiceOptions>();
        bool originalAllowOverrides = options.AllowTestOverrides;
        options.AllowTestOverrides = true;

        var processor = _factory.Services.GetRequiredService<EnrollmentRequestProcessor>();
        var requestRepo = _factory.Services.GetRequiredService<EnrollmentRequestRepository>();
        var hookEnteredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        processor.TestPreProcessingHookAsync = async item =>
        {
            if (item.StudentId == studentId)
            {
                hookEnteredTcs.TrySetResult(true);
                await pauseTcs.Task;
            }
        };

        Guid? reqId1 = null;
        using var client = _factory.CreateClient();

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            await LoginWebAsync(client, studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Перший виклик з Idempotency-Key
            using var req1 = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            req1.Headers.Add("Idempotency-Key", ik);
            var resp1 = await client.SendAsync(req1);
            Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
            var json1 = await resp1.Content.ReadAsStringAsync();
            using var doc1 = JsonDocument.Parse(json1);
            reqId1 = Guid.Parse(doc1.RootElement.GetProperty("id").GetString()!);
            string loc1 = resp1.Headers.Location?.ToString() ?? "";

            // Очікуємо, що воркер гарантовано підхопив заявку і зупинився в TestPreProcessingHookAsync:
            await hookEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(hookEnteredTcs.Task.IsCompletedSuccessfully, "Воркер мав обов'язково зайти в TestPreProcessingHookAsync і призупинити обробку");

            // Гарантуємо, що воркер ще не встиг завершити обробку заявки:
            var reqRecord = await requestRepo.GetStatusByIdAsync(reqId1.Value);
            Assert.NotNull(reqRecord);
            Assert.NotEqual("done", reqRecord.Status);

            // Повторний виклик з тим самим Idempotency-Key ДО завершення обробки
            using var req2 = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            req2.Headers.Add("Idempotency-Key", ik);
            var resp2 = await client.SendAsync(req2);
            Assert.Equal(HttpStatusCode.Accepted, resp2.StatusCode);
            var json2 = await resp2.Content.ReadAsStringAsync();
            using var doc2 = JsonDocument.Parse(json2);
            Guid reqId2 = Guid.Parse(doc2.RootElement.GetProperty("id").GetString()!);
            string loc2 = resp2.Headers.Location?.ToString() ?? "";

            Assert.Equal(reqId1.Value, reqId2);
            Assert.Equal(loc1, loc2);
        }
        finally
        {
            pauseTcs.TrySetResult(true);
            processor.TestPreProcessingHookAsync = null;
            options.AllowTestOverrides = originalAllowOverrides;

            // Якщо заявку було створено, очікуємо її переходу в термінальний стан (done, rejected або failed).
            // У разі таймауту виключення не приглушується: помилка фіксується явно, а CleanupTestDataAsync
            // НЕ викликається, щоб запобігти гонитві з воркером та зберегти дані для діагностики.
            if (reqId1.HasValue)
            {
                await WaitForTerminalStatusAsync(client, reqId1.Value);
            }

            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task Registrations_Idempotency_RepeatAfterDone_ReturnsSameAccepted()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "stud-reg-idem-done";
        string groupId = "GRP-REG-IDEM-DONE";
        string discId = "DISC-REG-IDEM-DONE";
        string ik = $"ik-done-{Guid.NewGuid():N}";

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

            using var regReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            regReq.Headers.Add("Idempotency-Key", ik);
            var regResp = await client.SendAsync(regReq);
            Assert.Equal(HttpStatusCode.Accepted, regResp.StatusCode);
            var regJson = await regResp.Content.ReadAsStringAsync();
            using var regDoc = JsonDocument.Parse(regJson);
            Guid reqId = Guid.Parse(regDoc.RootElement.GetProperty("id").GetString()!);

            // Очікуємо переходу у done
            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            bool isDone = false;
            for (int i = 0; i < 40 && !isDone; i++)
            {
                await Task.Delay(100);
                var getResp = await dpcClient.GetAsync($"/v1/enrollment-requests/{reqId}");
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
            Assert.True(isDone, "Заявка мала дійти до статусу done");

            // Повторний запит з тим самим Idempotency-Key ПІСЛЯ done
            using var repeatReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId}/registrations");
            repeatReq.Headers.Add("Idempotency-Key", ik);
            var repeatResp = await client.SendAsync(repeatReq);

            Assert.Equal(HttpStatusCode.Accepted, repeatResp.StatusCode);
            var repeatJson = await repeatResp.Content.ReadAsStringAsync();
            using var repeatDoc = JsonDocument.Parse(repeatJson);
            Guid repeatReqId = Guid.Parse(repeatDoc.RootElement.GetProperty("id").GetString()!);
            Assert.Equal(reqId, repeatReqId);
            Assert.Equal($"/v1/enrollment-requests/{reqId}", repeatResp.Headers.Location?.ToString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task Registrations_Idempotency_SameKeyDifferentParameters_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId1 = "stud-reg-diff-1";
        string studentId2 = "stud-reg-diff-2";
        string groupId1 = "GRP-REG-DIFF-1";
        string groupId2 = "GRP-REG-DIFF-2";
        string discId1 = "DISC-REG-DIFF-1";
        string discId2 = "DISC-REG-DIFF-2";
        string ik = $"ik-diff-{Guid.NewGuid():N}";

        await TestEnvironment.CleanupTestDataAsync(studentId1, groupId1, discId1);
        await TestEnvironment.CleanupTestDataAsync(studentId2, groupId2, discId2);

        try
        {
            await EnsureTestStudentAsync(studentId1, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestStudentAsync(studentId2, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId1, discId1, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);
            await EnsureTestGroupAsync(groupId2, discId2, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), dpcSandboxEnabled: true);

            var client1 = await CreateAuthenticatedWebClientAsync(studentId1);
            client1.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-1-{Guid.NewGuid():N}");

            var pResp1 = await client1.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId1}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, pResp1.StatusCode);
            var pJson1 = await pResp1.Content.ReadAsStringAsync();
            using var pDoc1 = JsonDocument.Parse(pJson1);
            Guid enrollmentId1 = Guid.Parse(pDoc1.RootElement.GetProperty("id").GetString()!);

            // Перший виклик з ik для studentId1 та enrollmentId1
            using var reg1 = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId1}/registrations");
            reg1.Headers.Add("Idempotency-Key", ik);
            var rResp1 = await client1.SendAsync(reg1);
            Assert.Equal(HttpStatusCode.Accepted, rResp1.StatusCode);

            // Спроба використати той самий ik іншим студентом
            var client2 = await CreateAuthenticatedWebClientAsync(studentId2);
            client2.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-web-2-{Guid.NewGuid():N}");

            var pResp2 = await client2.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId2}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, pResp2.StatusCode);
            var pJson2 = await pResp2.Content.ReadAsStringAsync();
            using var pDoc2 = JsonDocument.Parse(pJson2);
            Guid enrollmentId2 = Guid.Parse(pDoc2.RootElement.GetProperty("id").GetString()!);

            using var regDiffStud = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{enrollmentId2}/registrations");
            regDiffStud.Headers.Add("Idempotency-Key", ik);
            var rRespDiffStud = await client2.SendAsync(regDiffStud);
            Assert.Equal(HttpStatusCode.Conflict, rRespDiffStud.StatusCode);
            var errJson = await rRespDiffStud.Content.ReadAsStringAsync();
            using var errDoc = JsonDocument.Parse(errJson);
            Assert.Equal("idempotency_conflict", errDoc.RootElement.GetProperty("error_code").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId1, groupId1, discId1);
            await TestEnvironment.CleanupTestDataAsync(studentId2, groupId2, discId2);
        }
    }

    [SkippableFact]
    public async Task DpcEndpoint_IdempotencyKey_SameStudentAndGroup_DifferentEnrollmentId_Returns409Conflict_AndLegacyHashCompatible()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = $"stud-idem-enr-diff-{Guid.NewGuid():N}"[..28];
        string groupId = $"GRP-IDEM-ENR-DIFF-{Guid.NewGuid():N}"[..28];
        string discId = $"DISC-IDEM-ENR-DIFF-{Guid.NewGuid():N}"[..28];
        string idemKey = $"ik-enr-diff-{Guid.NewGuid():N}";
        Guid enrollmentIdA = Guid.NewGuid();
        Guid enrollmentIdB = Guid.NewGuid();
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 1, activeEcts: 3.0m);
            await EnsureTestGroupAsync(
                groupId,
                discId,
                seats: 10,
                available: 9,
                opensAt: DateTimeOffset.UtcNow.AddDays(-1),
                closesAt: DateTimeOffset.UtcNow.AddDays(1),
                ects: 3.0m,
                dpcSandboxEnabled: true);

            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var insEnr = new NpgsqlCommand(@"
                    INSERT INTO enrollment (id, student_id, group_id, discipline_id, status, version, created_at, expires_at)
                    VALUES (@id, @sid, @gid, @did, 'held', 1, NOW(), NOW() + INTERVAL '15 minutes');", conn);
                insEnr.Parameters.AddWithValue("id", enrollmentIdA);
                insEnr.Parameters.AddWithValue("sid", studentId);
                insEnr.Parameters.AddWithValue("gid", groupId);
                insEnr.Parameters.AddWithValue("did", discId);
                await insEnr.ExecuteNonQueryAsync();
            }

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

            // 1. Перший запит із ключем idemKey, studentId, groupId та enrollment_id = A -> 202 Accepted
            using (var req1 = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                req1.Headers.Add("Idempotency-Key", idemKey);
                req1.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId,
                        enrollment_id = enrollmentIdA
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var resp1 = await client.SendAsync(req1);
                Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
                using var doc1 = JsonDocument.Parse(await resp1.Content.ReadAsStringAsync());
                createdRequestId = Guid.Parse(doc1.RootElement.GetProperty("id").GetString()!);
            }

            // 2. Повтор із тими самими studentId, groupId та тим самим enrollment_id = A -> 202 Accepted (той самий ID заявки)
            using (var reqSame = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                reqSame.Headers.Add("Idempotency-Key", idemKey);
                reqSame.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId,
                        enrollment_id = enrollmentIdA
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var respSame = await client.SendAsync(reqSame);
                Assert.Equal(HttpStatusCode.Accepted, respSame.StatusCode);
                using var docSame = JsonDocument.Parse(await respSame.Content.ReadAsStringAsync());
                Assert.Equal(createdRequestId.Value, Guid.Parse(docSame.RootElement.GetProperty("id").GetString()!));
            }

            // 3. Повтор із тим самим ключем, тим самим студентом і групою, але ІНШИМ enrollment_id = B -> 409 Conflict (idempotency_conflict)
            using (var reqDiffEnr = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                reqDiffEnr.Headers.Add("Idempotency-Key", idemKey);
                reqDiffEnr.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId,
                        enrollment_id = enrollmentIdB
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var respDiffEnr = await client.SendAsync(reqDiffEnr);
                Assert.Equal(HttpStatusCode.Conflict, respDiffEnr.StatusCode);
                using var docDiff = JsonDocument.Parse(await respDiffEnr.Content.ReadAsStringAsync());
                Assert.Equal("idempotency_conflict", docDiff.RootElement.GetProperty("error_code").GetString());
            }

            // 4. Повтор із тим самим ключем, студентом і групою, але БЕЗ enrollment_id (null) -> 409 Conflict (idempotency_conflict)
            using (var reqNullEnr = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                reqNullEnr.Headers.Add("Idempotency-Key", idemKey);
                reqNullEnr.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var respNullEnr = await client.SendAsync(reqNullEnr);
                Assert.Equal(HttpStatusCode.Conflict, respNullEnr.StatusCode);
                using var docNull = JsonDocument.Parse(await respNullEnr.Content.ReadAsStringAsync());
                Assert.Equal("idempotency_conflict", docNull.RootElement.GetProperty("error_code").GetString());
            }

            // 5. Перевірка зворотної сумісності зі збереженими записами старого формату відбитка "{studentId}:{groupId}"
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var updHash = new NpgsqlCommand(
                    "UPDATE enrollment_requests SET request_payload_hash = @legacyHash WHERE id = @rid;", conn);
                updHash.Parameters.AddWithValue("legacyHash", $"{studentId}:{groupId}");
                updHash.Parameters.AddWithValue("rid", createdRequestId.Value);
                await updHash.ExecuteNonQueryAsync();
            }

            // Збіг за збереженим enrollment_id = A повертає 202 Accepted навіть при старому форматі request_payload_hash
            using (var reqLegacyMatch = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                reqLegacyMatch.Headers.Add("Idempotency-Key", idemKey);
                reqLegacyMatch.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId,
                        enrollment_id = enrollmentIdA
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var respLegacyMatch = await client.SendAsync(reqLegacyMatch);
                Assert.Equal(HttpStatusCode.Accepted, respLegacyMatch.StatusCode);
            }

            // Відмінний enrollment_id = B при старому форматі request_payload_hash все одно повертає 409 Conflict
            using (var reqLegacyMismatch = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests"))
            {
                reqLegacyMismatch.Headers.Add("Idempotency-Key", idemKey);
                reqLegacyMismatch.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        student_id = studentId,
                        group_id = groupId,
                        enrollment_id = enrollmentIdB
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var respLegacyMismatch = await client.SendAsync(reqLegacyMismatch);
                Assert.Equal(HttpStatusCode.Conflict, respLegacyMismatch.StatusCode);
            }

            if (createdRequestId.HasValue)
            {
                await WaitForTerminalStatusAsync(client, createdRequestId.Value);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }
}
