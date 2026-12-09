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
