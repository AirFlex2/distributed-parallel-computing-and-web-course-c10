using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnrollmentService;
using EnrollmentService.Http;
using EnrollmentService.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

/// <summary>
/// Регресійні тести за результатами автоматизованого звіту викладача (lab-report.pdf):
/// - Web О1.3 / О1.4: [] -> 422, NUL -> 422, cancel body validation, broken JSON -> 400;
/// - Web О3.2: ідентичний 404 для чужого і неіснуючого (не-UUID) об'єкта, staff-action DISC-STAFF-CLOSE;
/// - Web О3.3: CORS OPTIONS для http://localhost:8081 та http://localhost:3000;
/// - РПО О1.1 / О1.5 / О3.2: публічний /metrics, семантика rejected (429) vs domain_rejected,
///   нормальний запит без request_id, відхилення request_id=null та ?request_id=;
/// - Сумісність змінних середовища (API_TOKEN, CLIENT_ORIGIN, RESOURCE_MODE, EXECUTION, RECEIVER_DELAY_MS).
/// </summary>
public sealed class TeacherReportRegressionUnitTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"string\"")]
    [InlineData("true")]
    public async Task HttpPayloadHelper_ValidNonObjectJson_Returns422InvalidJsonType(string rawJson)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(rawJson));
        ctx.Items["RequestId"] = "req-non-object";

        var opts = new ServiceOptions { InstanceId = "app-test" };
        var (dto, problem) = await HttpPayloadHelper.ReadAndValidateAsync<CreateWebEnrollmentDto>(ctx, opts);

        Assert.Null(dto);
        Assert.NotNull(problem);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(problem);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);

        var val = Assert.IsAssignableFrom<IValueHttpResult>(problem);
        var pd = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ProblemDetails>(val.Value);
        Assert.Equal("invalid_json_type", pd.Extensions["error_code"]?.ToString());
    }

    [Fact]
    public async Task HttpPayloadHelper_NulCharInJson_Returns422InvalidCharacter()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"group_id\":\"DISC\\u0000WEB\"}"));
        ctx.Items["RequestId"] = "req-nul";

        var opts = new ServiceOptions { InstanceId = "app-test" };
        var (dto, problem) = await HttpPayloadHelper.ReadAndValidateAsync<CreateWebEnrollmentDto>(ctx, opts);

        Assert.Null(dto);
        Assert.NotNull(problem);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(problem);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);

        var val = Assert.IsAssignableFrom<IValueHttpResult>(problem);
        var pd = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ProblemDetails>(val.Value);
        Assert.Equal("invalid_character", pd.Extensions["error_code"]?.ToString());
    }

    [Theory]
    [InlineData("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\",\"request_id\":null}", "invalid_field_type")]
    [InlineData("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\",\"request_id\":\"not-a-uuid\"}", "invalid_field_type")]
    [InlineData("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\",\"unexpected\":1}", "unknown_field")]
    public async Task HttpPayloadHelper_DpcInvalidSchema_Returns422(string payload, string expectedErrorCode)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        ctx.Items["RequestId"] = "req-dpc-neg";

        var opts = new ServiceOptions { InstanceId = "app-test" };
        var (dto, problem) = await HttpPayloadHelper.ReadAndValidateAsync<CreateEnrollmentRequestDto>(ctx, opts);

        Assert.Null(dto);
        Assert.NotNull(problem);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(problem);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);

        var val = Assert.IsAssignableFrom<IValueHttpResult>(problem);
        var pd = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ProblemDetails>(val.Value);
        Assert.Equal(expectedErrorCode, pd.Extensions["error_code"]?.ToString());
    }

    [Fact]
    public async Task HttpPayloadHelper_DpcNormalWithoutRequestId_ReturnsValidDto()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\"}"));
        ctx.Items["RequestId"] = "req-dpc-ok";

        var opts = new ServiceOptions { InstanceId = "app-test" };
        var (dto, problem) = await HttpPayloadHelper.ReadAndValidateAsync<CreateEnrollmentRequestDto>(ctx, opts);

        Assert.Null(problem);
        Assert.NotNull(dto);
        Assert.Equal("student-1", dto!.StudentId);
        Assert.Equal("DISC-DPC-01", dto.GroupId);
        Assert.Null(dto.RequestId);
    }

    [Theory]
    [InlineData("[]", 422, "invalid_json_type")]
    [InlineData("{\"reason\":123}", 422, "invalid_field_type")]
    [InlineData("{\"extra\":\"nope\"}", 422, "unknown_field")]
    [InlineData("{broken", 400, "invalid_json_syntax")]
    public async Task HttpPayloadHelper_OptionalCancelObject_RejectsInvalidPayloads(string payload, int expectedStatus, string expectedErrorCode)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        ctx.Items["RequestId"] = "req-cancel-neg";

        var opts = new ServiceOptions { InstanceId = "app-test" };
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reason" };
        var (_, problem, _) = await HttpPayloadHelper.ReadAndValidateOptionalObjectAsync<CancelWebEnrollmentDto>(ctx, opts, allowed, allowed);

        Assert.NotNull(problem);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(problem);
        Assert.Equal(expectedStatus, status.StatusCode);

        var val = Assert.IsAssignableFrom<IValueHttpResult>(problem);
        var pd = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ProblemDetails>(val.Value);
        Assert.Equal(expectedErrorCode, pd.Extensions["error_code"]?.ToString());
    }

    [Fact]
    public void MetricsCollector_RejectedFieldTracks429AndDomainRejectedSeparately()
    {
        var opts = new ServiceOptions { QueueCapacity = 10, Workers = 2, InFlightLimit = 2 };
        var collector = new MetricsCollector();

        collector.RecordRejected429();
        collector.RecordRejected429();
        collector.RecordRejected429();

        var item = new QueuedRequestItem
        {
            Id = Guid.NewGuid(),
            StudentId = "student-1",
            GroupId = "DISC-DPC-01",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        collector.RecordAccepted(item, currentQueueLength: 1);
        collector.RecordWorkerStarted(item, currentQueueLength: 0);
        collector.MarkProcessingFinished(item);
        collector.RecordWorkerFinished(item, "rejected", currentQueueLength: 0);

        string json = JsonSerializer.Serialize(collector.BuildMetricsSnapshot(0, opts, false));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(3, root.GetProperty("rejected").GetInt64());
        Assert.Equal(1, root.GetProperty("domain_rejected").GetInt64());
        Assert.Equal(3, root.GetProperty("counters").GetProperty("total_429_too_many_requests").GetInt64());
        Assert.Equal(1, root.GetProperty("counters").GetProperty("total_rejected").GetInt64());
    }

    [Fact]
    public void ServiceOptions_SupportsTeacherCompatibleEnvVarsAndSafeDefaults()
    {
        var emptyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var defaults = ServiceOptions.FromConfiguration(emptyConfig);
        Assert.False(defaults.AllowTestOverrides);
        Assert.False(defaults.UnsafeMode);
        Assert.Equal("locked", defaults.ResourceMode);
        Assert.Equal(0, defaults.ReceiverDelayMs);
        Assert.Contains("http://localhost:8081", defaults.AllowedOrigins);
        Assert.Contains("http://localhost:8083", defaults.AllowedOrigins);
        Assert.Contains("http://localhost:3000", defaults.AllowedOrigins);

        var safeOverrideConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["API_TOKEN"] = "teacher-token-xyz",
                ["CLIENT_ORIGIN"] = "http://localhost:8099",
                ["RECEIVER_DELAY_MS"] = "750",
                ["EXECUTION"] = "local",
                ["RESOURCE_MODE"] = "unprotected",
                ["ALLOW_TEST_OVERRIDES"] = "false"
            })
            .Build();

        var safeOverride = ServiceOptions.FromConfiguration(safeOverrideConfig);
        Assert.Equal("teacher-token-xyz", safeOverride.ApiAuthToken);
        Assert.Contains("http://localhost:8099", safeOverride.AllowedOrigins);
        Assert.Equal(750, safeOverride.ReceiverDelayMs);
        Assert.Equal("local", safeOverride.DpcExecutionBackend);
        Assert.False(safeOverride.UnsafeMode);

        var unsafeAllowedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RESOURCE_MODE"] = "unprotected",
                ["UNSAFE_MODE"] = "false",
                ["ALLOW_TEST_OVERRIDES"] = "true"
            })
            .Build();

        var unsafeAllowed = ServiceOptions.FromConfiguration(unsafeAllowedConfig);
        Assert.True(unsafeAllowed.UnsafeMode);
        Assert.Equal("unprotected", unsafeAllowed.ResourceMode);
    }

    [Theory]
    [InlineData("queued", null)]
    [InlineData("processing", null)]
    [InlineData("done", null)]
    [InlineData("rejected", "У групі DISC-DPC-01 немає вільних місць.")]
    [InlineData("failed", "Внутрішня помилка виконання.")]
    public void DpcDtos_SerializeStateAndReasonEqualToStatusAndRejectionReason(string expectedState, string? expectedReason)
    {
        var now = DateTimeOffset.Parse("2026-12-08T18:00:00Z");
        var id = Guid.NewGuid();

        var accepted = new EnrollmentAcceptedResponseDto(id, "student-1", "DISC-DPC-01", expectedState, now);
        string acceptedJson = JsonSerializer.Serialize(accepted);
        using (var accDoc = JsonDocument.Parse(acceptedJson))
        {
            Assert.Equal(expectedState, accDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(expectedState, accDoc.RootElement.GetProperty("state").GetString());
        }

        var acceptedRoundTrip = JsonSerializer.Deserialize<EnrollmentAcceptedResponseDto>(acceptedJson);
        Assert.NotNull(acceptedRoundTrip);
        Assert.Equal(expectedState, acceptedRoundTrip!.Status);
        Assert.Equal(expectedState, acceptedRoundTrip.State);

        var statusDto = new EnrollmentStatusResponseDto(
            id,
            "student-1",
            "DISC-DPC-01",
            expectedState,
            expectedReason,
            now,
            now,
            expectedState is "done" or "rejected" or "failed" ? now : null,
            null,
            1.5,
            250.0,
            null,
            expectedState == "done" ? "DISC-DPC-01" : null,
            expectedState == "done");

        string statusJson = JsonSerializer.Serialize(statusDto);
        using (var stDoc = JsonDocument.Parse(statusJson))
        {
            Assert.Equal(expectedState, stDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(expectedState, stDoc.RootElement.GetProperty("state").GetString());

            var rejProp = stDoc.RootElement.GetProperty("rejection_reason");
            var reasonProp = stDoc.RootElement.GetProperty("reason");
            if (expectedReason == null)
            {
                Assert.Equal(JsonValueKind.Null, rejProp.ValueKind);
                Assert.Equal(JsonValueKind.Null, reasonProp.ValueKind);
            }
            else
            {
                Assert.Equal(expectedReason, rejProp.GetString());
                Assert.Equal(expectedReason, reasonProp.GetString());
            }
        }

        var statusRoundTrip = JsonSerializer.Deserialize<EnrollmentStatusResponseDto>(statusJson);
        Assert.NotNull(statusRoundTrip);
        Assert.Equal(expectedState, statusRoundTrip!.Status);
        Assert.Equal(expectedState, statusRoundTrip.State);
        Assert.Equal(expectedReason, statusRoundTrip.RejectionReason);
        Assert.Equal(expectedReason, statusRoundTrip.Reason);
    }
}

public sealed partial class E2EHttpEndpointTests
{
    [SkippableFact]
    public async Task Regression_LabReport_WebValidation_404Parity_Cors_PublicMetrics_AndStaffClose()
    {
        Skip.If(!await IsDatabaseAvailableAsync(), "PostgreSQL is not accessible. Integration test skipped.");

        // 1. GET /metrics без Authorization -> 200 OK із queue_length, in_flight, rejected
        using var anonClient = _factory.CreateClient();
        var metricsResp = await anonClient.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
        using (var mDoc = JsonDocument.Parse(await metricsResp.Content.ReadAsStringAsync()))
        {
            Assert.True(mDoc.RootElement.TryGetProperty("queue_length", out _));
            Assert.True(mDoc.RootElement.TryGetProperty("in_flight", out _));
            Assert.True(mDoc.RootElement.TryGetProperty("rejected", out _));
            Assert.True(mDoc.RootElement.TryGetProperty("domain_rejected", out _));
        }

        // 2. Web О1.3 / О1.4: [] -> 422, NUL -> 422 (без 500!), cancel із [] -> 422
        using var student1Client = await CreateAuthenticatedWebClientAsync("student-1");
        using var arrReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
        arrReq.Headers.Add("Idempotency-Key", $"reg-arr-{Guid.NewGuid():N}");
        arrReq.Content = new StringContent("[]", Encoding.UTF8, "application/json");
        var arrResp = await student1Client.SendAsync(arrReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, arrResp.StatusCode);

        using var nulReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollments");
        nulReq.Headers.Add("Idempotency-Key", $"reg-nul-{Guid.NewGuid():N}");
        nulReq.Content = new StringContent("{\"group_id\":\"DISC\\u0000WEB\"}", Encoding.UTF8, "application/json");
        var nulResp = await student1Client.SendAsync(nulReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nulResp.StatusCode);

        using var badCancelReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/enrollments/{Guid.NewGuid():D}/cancel")
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        };
        var badCancelResp = await student1Client.SendAsync(badCancelReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badCancelResp.StatusCode);

        // 3. Web О3.2: неіснуючий не-UUID і чужий UUID повертають ідентичний 404 enrollment_not_found
        var missingNonUuidResp = await student1Client.GetAsync("/v1/enrollments/nonexistent-id-123");
        var missingUuidResp = await student1Client.GetAsync($"/v1/enrollments/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, missingNonUuidResp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingUuidResp.StatusCode);
        using (var d1 = JsonDocument.Parse(await missingNonUuidResp.Content.ReadAsStringAsync()))
        using (var d2 = JsonDocument.Parse(await missingUuidResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("https://urn.c10.edu.ua/problems/enrollment_not_found", d1.RootElement.GetProperty("type").GetString());
            Assert.Equal(d1.RootElement.GetProperty("type").GetString(), d2.RootElement.GetProperty("type").GetString());
        }

        // 4. Web О3.2: staff-action на виділеній групі DISC-STAFF-CLOSE (student -> 403, staff -> 200)
        var closeByStudent = await student1Client.PostAsync("/v1/groups/DISC-STAFF-CLOSE/close", null);
        Assert.Equal(HttpStatusCode.Forbidden, closeByStudent.StatusCode);

        using var staffClient = await CreateAuthenticatedWebClientAsync("staff-1");
        try
        {
            using var badCloseBody = new StringContent("[]", Encoding.UTF8, "application/json");
            var closeBadBody = await staffClient.PostAsync("/v1/groups/DISC-STAFF-CLOSE/close", badCloseBody);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, closeBadBody.StatusCode);

            var closeByStaff = await staffClient.PostAsync("/v1/groups/DISC-STAFF-CLOSE/close", null);
            Assert.Equal(HttpStatusCode.OK, closeByStaff.StatusCode);
            using var closeDoc = JsonDocument.Parse(await closeByStaff.Content.ReadAsStringAsync());
            Assert.True(closeDoc.RootElement.GetProperty("closed").GetBoolean());
        }
        finally
        {
            await using var conn = new NpgsqlConnection(TestEnvironment.ConnectionString);
            await conn.OpenAsync();
            await using var restoreCmd = new NpgsqlCommand("UPDATE discipline_group SET closed = FALSE WHERE id = 'DISC-STAFF-CLOSE';", conn);
            await restoreCmd.ExecuteNonQueryAsync();
        }

        // 5. Web О3.3: CORS preflight OPTIONS для http://localhost:8081 та http://localhost:3000
        foreach (string allowedOrigin in new[] { "http://localhost:8081", "http://localhost:3000" })
        {
            using var optReq = new HttpRequestMessage(HttpMethod.Options, "/v1/enrollments");
            optReq.Headers.Add("Origin", allowedOrigin);
            optReq.Headers.Add("Access-Control-Request-Method", "POST");
            optReq.Headers.Add("Access-Control-Request-Headers", "Authorization,Content-Type,Idempotency-Key");
            var optResp = await anonClient.SendAsync(optReq);
            Assert.Equal(HttpStatusCode.NoContent, optResp.StatusCode);
            Assert.True(optResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var acao));
            Assert.Equal(allowedOrigin, acao.Single());
        }

        using var evilOptReq = new HttpRequestMessage(HttpMethod.Options, "/v1/enrollments");
        evilOptReq.Headers.Add("Origin", "http://evil-origin.example");
        evilOptReq.Headers.Add("Access-Control-Request-Method", "POST");
        var evilOptResp = await anonClient.SendAsync(evilOptReq);
        Assert.False(evilOptResp.Headers.Contains("Access-Control-Allow-Origin"));

        // 6. РПО О1.1: GET /v1/decanate-roster?request_id= -> 400 та GET /v1/enrollment-requests/bad -> 400
        using var dpcClient = _factory.CreateClient();
        dpcClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await dpcClient.GetAsync("/v1/decanate-roster?request_id=")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await dpcClient.GetAsync("/v1/decanate-roster?unknown=1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await dpcClient.GetAsync("/v1/enrollment-requests/not-a-uuid")).StatusCode);

        // 7. РПО О1.1 / О3.3 / О3.4: POST /v1/enrollment-requests та GET Location повертають state == status та reason == rejection_reason
        string idemKey = $"reg-state-{Guid.NewGuid():N}";
        using var dpcPostReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests")
        {
            Content = new StringContent("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\"}", Encoding.UTF8, "application/json")
        };
        dpcPostReq.Headers.Add("Idempotency-Key", idemKey);
        var dpcPostResp = await dpcClient.SendAsync(dpcPostReq);
        Assert.Equal(HttpStatusCode.Accepted, dpcPostResp.StatusCode);
        Assert.NotNull(dpcPostResp.Headers.Location);

        using (var postDoc = JsonDocument.Parse(await dpcPostResp.Content.ReadAsStringAsync()))
        {
            string? postStatus = postDoc.RootElement.GetProperty("status").GetString();
            string? postState = postDoc.RootElement.GetProperty("state").GetString();
            Assert.Equal("queued", postStatus);
            Assert.Equal(postStatus, postState);
        }

        // Ідемпотентний повтор теж повинен містити state == status
        using var dpcRepeatReq = new HttpRequestMessage(HttpMethod.Post, "/v1/enrollment-requests")
        {
            Content = new StringContent("{\"student_id\":\"student-1\",\"group_id\":\"DISC-DPC-01\"}", Encoding.UTF8, "application/json")
        };
        dpcRepeatReq.Headers.Add("Idempotency-Key", idemKey);
        var dpcRepeatResp = await dpcClient.SendAsync(dpcRepeatReq);
        Assert.Equal(HttpStatusCode.Accepted, dpcRepeatResp.StatusCode);
        using (var repeatDoc = JsonDocument.Parse(await dpcRepeatResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(repeatDoc.RootElement.GetProperty("status").GetString(), repeatDoc.RootElement.GetProperty("state").GetString());
        }

        string? terminalState = null;
        for (int attempt = 0; attempt < 80; attempt++)
        {
            var getResp = await dpcClient.GetAsync(dpcPostResp.Headers.Location);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
            string? st = getDoc.RootElement.GetProperty("status").GetString();
            string? state = getDoc.RootElement.GetProperty("state").GetString();
            Assert.Equal(st, state);
            Assert.True(getDoc.RootElement.TryGetProperty("reason", out var reasonProp));
            Assert.True(getDoc.RootElement.TryGetProperty("rejection_reason", out var rejProp));
            Assert.Equal(rejProp.ValueKind, reasonProp.ValueKind);
            if (rejProp.ValueKind == JsonValueKind.String)
            {
                Assert.Equal(rejProp.GetString(), reasonProp.GetString());
            }

            if (state is "done" or "rejected" or "failed")
            {
                terminalState = state;
                break;
            }
            await Task.Delay(50);
        }

        Assert.NotNull(terminalState);
        Assert.NotEqual("failed", terminalState);
    }
}
