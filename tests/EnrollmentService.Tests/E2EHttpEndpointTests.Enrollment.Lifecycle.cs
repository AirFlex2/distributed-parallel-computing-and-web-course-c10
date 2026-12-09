using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed partial class E2EHttpEndpointTests
{

    [SkippableFact]
    public async Task PostEnrollment_ValidBooking_Returns201CreatedWithLocationHeader()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-e2e-valid-test";
        string groupId = "GRP-E2E-VALID-G1";
        string discId = "DISC-E2E-VALID";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(
                groupId,
                discId,
                seats: 10,
                available: 10,
                opensAt: DateTimeOffset.UtcNow.AddDays(-1),
                closesAt: DateTimeOffset.UtcNow.AddDays(1),
                ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", "test-idem-ects");

            var content = new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/v1/enrollments", content);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.NotNull(response.Headers.Location);

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string enrollmentId = root.GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(enrollmentId));
            Assert.Equal($"/v1/enrollments/{enrollmentId}", response.Headers.Location.ToString());
            Assert.Equal("held", root.GetProperty("status").GetString());
            Assert.Equal(studentId, root.GetProperty("student_id").GetString());
            Assert.Equal(groupId, root.GetProperty("group_id").GetString());

            // Перевіряємо GET /v1/enrollments/{id}
            var getResponse = await client.GetAsync($"/v1/enrollments/{enrollmentId}");
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task CancelEnrollment_Held_Success_Returns200AndFreesSeats()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-cancel-held";
        string groupId = "GRP-CANCEL-HELD";
        string discId = "DISC-CANCEL-HELD";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"cancel-held-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Перевіряємо списання місця у Web
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdSeats = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
                cmdSeats.Parameters.AddWithValue("id", groupId);
                int avail = (int)(await cmdSeats.ExecuteScalarAsync())!;
                Assert.Equal(4, avail);
            }

            // Скасування запису held
            var cancelResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
            var cancelJson = await cancelResp.Content.ReadAsStringAsync();
            using var cancelDoc = JsonDocument.Parse(cancelJson);
            Assert.Equal("cancelled", cancelDoc.RootElement.GetProperty("status").GetString());

            // Місце повернуто у групу, лічильники студента зменшено
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdSeats = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
                cmdSeats.Parameters.AddWithValue("id", groupId);
                int avail = (int)(await cmdSeats.ExecuteScalarAsync())!;
                Assert.Equal(5, avail);

                await using var cmdStud = new NpgsqlCommand("SELECT active_count, active_ects FROM student WHERE id = @id;", conn);
                cmdStud.Parameters.AddWithValue("id", studentId);
                await using var rdr = await cmdStud.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(0, rdr.GetInt32(0));
                Assert.Equal(0.0m, rdr.GetDecimal(1));
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task ConfirmEnrollment_WithoutDecanateRoster_Returns409AndDoesNotChangeStatusOrCounters()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-conf-noroster";
        string groupId = "GRP-CONF-NOROSTER";
        string discId = "DISC-CONF-NOROSTER";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.5m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"conf-noroster-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);
            Assert.Equal("held", postDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, postDoc.RootElement.GetProperty("version").GetInt32());

            // Спроба викликати /confirm без попереднього запису в decanate_roster має повертати 409 roster_registration_required
            var confResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/confirm", null);
            Assert.Equal(HttpStatusCode.Conflict, confResp.StatusCode);
            var confJson = await confResp.Content.ReadAsStringAsync();
            using var confDoc = JsonDocument.Parse(confJson);
            Assert.Equal("roster_registration_required", confDoc.RootElement.GetProperty("error_code").GetString());

            // Перевіряємо в БД, що статус (held), версія (1), вільні місця групи (4) та ліміти студента (1, 4.5) не змінилися
            await using var conn = await TestEnvironment.OpenConnectionAsync();

            await using (var cmdEnr = new NpgsqlCommand("SELECT status, version FROM enrollment WHERE id = @id;", conn))
            {
                cmdEnr.Parameters.AddWithValue("id", enrollmentId);
                await using var reader = await cmdEnr.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("held", reader.GetString(0));
                Assert.Equal(1, reader.GetInt32(1));
            }

            await using (var cmdGrp = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @gid;", conn))
            {
                cmdGrp.Parameters.AddWithValue("gid", groupId);
                int available = (int)(await cmdGrp.ExecuteScalarAsync())!;
                Assert.Equal(4, available);
            }

            await using (var cmdStu = new NpgsqlCommand("SELECT active_count, active_ects FROM student WHERE id = @sid;", conn))
            {
                cmdStu.Parameters.AddWithValue("sid", studentId);
                await using var reader = await cmdStu.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(4.5m, reader.GetDecimal(1));
            }

            await using (var cmdRoster = new NpgsqlCommand("SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = @eid;", conn))
            {
                cmdRoster.Parameters.AddWithValue("eid", enrollmentId);
                long rosterCount = (long)(await cmdRoster.ExecuteScalarAsync())!;
                Assert.Equal(0L, rosterCount);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task CancelEnrollment_Confirmed_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-cancel-conf";
        string groupId = "GRP-CANCEL-CONF";
        string discId = "DISC-CANCEL-CONF";
        Guid? createdRequestId = null;

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"cancel-conf-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Реєструємо у відомості через чергу РПО (POST /registrations -> done -> confirmed)
            var regResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/registrations", null);
            Assert.Equal(HttpStatusCode.Accepted, regResp.StatusCode);
            using var regDoc = JsonDocument.Parse(await regResp.Content.ReadAsStringAsync());
            createdRequestId = Guid.Parse(regDoc.RootElement.GetProperty("id").GetString()!);

            var dpcClient = _factory.CreateClient();
            dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
            await WaitForTerminalStatusAsync(dpcClient, createdRequestId.Value);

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

            // Спроба скасувати підтверджений запис -> 409 Conflict
            var cancelResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, cancelResp.StatusCode);

            var cancelJson = await cancelResp.Content.ReadAsStringAsync();
            using var cancelDoc = JsonDocument.Parse(cancelJson);
            Assert.Equal("enrollment_already_confirmed", cancelDoc.RootElement.GetProperty("error_code").GetString());

            // Перевіряємо, що запис залишився confirmed
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand("SELECT status FROM enrollment WHERE id = @id;", conn);
                cmd.Parameters.AddWithValue("id", enrollmentId);
                string status = (string)(await cmd.ExecuteScalarAsync())!;
                Assert.Equal("confirmed", status);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId, createdRequestId);
        }
    }

    [SkippableFact]
    public async Task CancelEnrollment_Expired_Returns409Conflict()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-cancel-exp";
        string groupId = "GRP-CANCEL-EXP";
        string discId = "DISC-CANCEL-EXP";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"cancel-exp-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Симулюємо сплив часу резервування (expires_at у минулому, з дотриманням expires_at > created_at)
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand("UPDATE enrollment SET created_at = NOW() - INTERVAL '20 minutes', expires_at = NOW() - INTERVAL '5 minutes' WHERE id = @id;", conn);
                cmd.Parameters.AddWithValue("id", enrollmentId);
                await cmd.ExecuteNonQueryAsync();
            }

            // Спроба скасувати прострочений запис -> 409 Conflict
            var cancelResp = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, cancelResp.StatusCode);

            var cancelJson = await cancelResp.Content.ReadAsStringAsync();
            using var cancelDoc = JsonDocument.Parse(cancelJson);
            Assert.Equal("enrollment_expired", cancelDoc.RootElement.GetProperty("error_code").GetString());
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task CancelEnrollment_Cancelled_Returns200Ok_DoesNotFreeSeatsTwice()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-cancel-idem";
        string groupId = "GRP-CANCEL-IDEM";
        string discId = "DISC-CANCEL-IDEM";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"cancel-idem-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);

            // Перше скасування -> 200 OK
            var cancelResp1 = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, cancelResp1.StatusCode);

            // Повторне скасування (ідемпотентне за Д2.5) -> 200 OK
            var cancelResp2 = await client.PostAsync($"/v1/enrollments/{enrollmentId}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, cancelResp2.StatusCode);

            // Перевіряємо, що місце не звільнено вдруге (available має дорівнювати 5, а не 6)
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmdSeats = new NpgsqlCommand("SELECT available FROM discipline_group WHERE id = @id;", conn);
                cmdSeats.Parameters.AddWithValue("id", groupId);
                int avail = (int)(await cmdSeats.ExecuteScalarAsync())!;
                Assert.Equal(5, avail);
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }

    [SkippableFact]
    public async Task GetEnrollment_RepeatedCalls_DoNotMutateStateOrVersion()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        string studentId = "student-get-safe";
        string groupId = "GRP-GET-SAFE";
        string discId = "DISC-GET-SAFE";

        await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);

        try
        {
            await EnsureTestStudentAsync(studentId, maxDisciplines: 5, activeCount: 0, activeEcts: 0.0m);
            await EnsureTestGroupAsync(groupId, discId, seats: 5, available: 5, opensAt: DateTimeOffset.UtcNow.AddDays(-1), closesAt: DateTimeOffset.UtcNow.AddDays(1), ects: 4.0m);

            var client = await CreateAuthenticatedWebClientAsync(studentId);
            client.DefaultRequestHeaders.Add("Idempotency-Key", $"ik-get-safe-{Guid.NewGuid():N}");

            var postResp = await client.PostAsync("/v1/enrollments", new StringContent($"{{\"group_id\": \"{groupId}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var postJson = await postResp.Content.ReadAsStringAsync();
            using var postDoc = JsonDocument.Parse(postJson);
            Guid enrollmentId = Guid.Parse(postDoc.RootElement.GetProperty("id").GetString()!);
            int initialVersion = postDoc.RootElement.GetProperty("version").GetInt32();
            string initialStatus = postDoc.RootElement.GetProperty("status").GetString()!;

            Assert.Equal("held", initialStatus);
            Assert.Equal(1, initialVersion);

            // Виконуємо 5 послідовних GET-запитів
            for (int i = 0; i < 5; i++)
            {
                var getResp = await client.GetAsync($"/v1/enrollments/{enrollmentId}");
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                var getJson = await getResp.Content.ReadAsStringAsync();
                using var getDoc = JsonDocument.Parse(getJson);
                Assert.Equal("held", getDoc.RootElement.GetProperty("status").GetString());
                Assert.Equal(initialVersion, getDoc.RootElement.GetProperty("version").GetInt32());
            }

            // Перевіряємо в БД, що стан і версія не змінилися (RFC 9110 Safe Method)
            await using (var conn = await TestEnvironment.OpenConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand("SELECT status, version FROM enrollment WHERE id = @id;", conn);
                cmd.Parameters.AddWithValue("id", enrollmentId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("held", reader.GetString(0));
                Assert.Equal(initialVersion, reader.GetInt32(1));
            }
        }
        finally
        {
            await TestEnvironment.CleanupTestDataAsync(studentId, groupId, discId);
        }
    }
}
