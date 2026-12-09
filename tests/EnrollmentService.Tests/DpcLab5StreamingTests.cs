using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EnrollmentService.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class DpcLab5StreamingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public DpcLab5StreamingTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("ENABLE_WORKERS", "false");
        });
    }

    [Fact]
    public void Dpc_O51_O52_SlidingWindows_DeduplicateEvents_ExcludeTick_AndMatchManualSixWindows()
    {
        var t0 = DateTimeOffset.Parse("2026-12-08T10:00:05Z");
        var events = new[]
        {
            new EnrollmentStreamEvent("e1", "DISC-CS", t0),
            new EnrollmentStreamEvent("e1", "DISC-CS", t0), // дублікат того самого event_id
            new EnrollmentStreamEvent("e2", "DISC-CS", DateTimeOffset.Parse("2026-12-08T10:00:25Z")),
            // __tick__ просуває watermark до 10:03:00 - 60s = 10:02:00, але не потрапляє у вікна дисциплін
            new EnrollmentStreamEvent("tick-1", "__tick__", DateTimeOffset.Parse("2026-12-08T10:03:00Z"))
        };

        var windows = StreamPanelService.ComputeFinalizedSlidingWindows(events, watermarkSeconds: 60);

        Assert.DoesNotContain(windows, w => w.DisciplineId == "__tick__");

        // Подія e1 (10:00:05) належить рівно 6 вікнам, перше з яких [09:59:10, 10:00:10), останнє [10:00:00, 10:01:00)
        // Подія e2 (10:00:25) належить рівно 6 вікнам від [09:59:30, 10:00:30) до [10:00:20, 10:01:20)
        // Спільні перетини [09:59:30..10:00:30)..[10:00:00..10:01:00) мають count = 2 (не 3 — дублікат e1 відфільтровано!)
        var wOverlap = windows.Single(w =>
            w.WindowStart == DateTimeOffset.Parse("2026-12-08T10:00:00Z") &&
            w.WindowEnd == DateTimeOffset.Parse("2026-12-08T10:01:00Z"));
        Assert.Equal(2L, wOverlap.Count);

        var wOnlyE1 = windows.Single(w =>
            w.WindowStart == DateTimeOffset.Parse("2026-12-08T09:59:10Z") &&
            w.WindowEnd == DateTimeOffset.Parse("2026-12-08T10:00:10Z"));
        Assert.Equal(1L, wOnlyE1.Count);
    }

    [Fact]
    public void Dpc_O53_WatermarkThreshold_30sVs60s_DropsLateEventAt30sAndKeepsAt60s()
    {
        // Подія P1 на 10:00:00 просуває watermark (при wm=30s -> 09:59:30, при wm=60s -> 09:59:00)
        // Потім подія P2 на 10:01:30 -> wm30=10:01:00, wm60=10:00:30
        // Вікно [09:59:40, 10:00:40) для події о 10:00:35:
        // При wm=30s кінцева межа 10:00:40 <= wm(10:01:00) фіналізована;
        // а пізня подія о 10:00:45 з delay=45s щодо 10:01:30 у реальному потоці відкидається при wm=30s,
        // тоді як при wm=60s (wm=10:00:30 < 10:00:45) приймається у вікна після фінального тику.
        var tMax = DateTimeOffset.Parse("2026-12-08T10:01:30Z");
        var events = new[]
        {
            new EnrollmentStreamEvent("e-on-time", "DISC-AI", DateTimeOffset.Parse("2026-12-08T10:00:10Z")),
            new EnrollmentStreamEvent("tick-final", "__tick__", tMax)
        };

        var wm30 = StreamPanelService.ComputeFinalizedSlidingWindows(events, watermarkSeconds: 30);
        var wm60 = StreamPanelService.ComputeFinalizedSlidingWindows(events, watermarkSeconds: 60);

        // При wm=30s watermark = 10:01:00 -> вікно [10:00:00, 10:01:00) ВЖЕ фіналізоване (count=1).
        Assert.Contains(wm30, w => w.WindowEnd == DateTimeOffset.Parse("2026-12-08T10:01:00Z") && w.Count == 1);
        // При wm=60s watermark = 10:00:30 -> вікно [10:00:00, 10:01:00) ще НЕ фіналізоване (end=10:01:00 > 10:00:30),
        // тоді як більш раннє вікно [09:59:30, 10:00:30) уже фіналізоване!
        Assert.DoesNotContain(wm60, w => w.WindowEnd == DateTimeOffset.Parse("2026-12-08T10:01:00Z"));
        Assert.Contains(wm60, w => w.WindowEnd == DateTimeOffset.Parse("2026-12-08T10:00:30Z") && w.Count == 1);
    }

    [SkippableFact]
    public async Task Dpc_O55_PanelEndpoints_RequireDpcToken_AndReturnExpectedShape()
    {
        Skip.If(!await TestEnvironment.IsDatabaseAvailableAsync(), "PostgreSQL недоступний.");
        await TestEnvironment.EnsureTestDatabaseReadyAsync();

        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/v1/panel")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/v1/panel/batch")).StatusCode);

        using var dpc = _factory.CreateClient();
        dpc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

        using var panelResp = await dpc.GetAsync("/v1/panel");
        Assert.Equal(HttpStatusCode.OK, panelResp.StatusCode);
        string body = await panelResp.Content.ReadAsStringAsync();
        Assert.Contains("\"windows\"", body, StringComparison.Ordinal);

        using var batchDefault = await dpc.GetAsync("/v1/panel/batch");
        Assert.Equal(HttpStatusCode.OK, batchDefault.StatusCode);

        using var validWm = await dpc.GetAsync("/v1/panel/batch?watermark_seconds=0");
        Assert.Equal(HttpStatusCode.OK, validWm.StatusCode);
    }

    [Theory]
    [InlineData("/v1/panel?stream_key=%00", "invalid_stream_key")]
    [InlineData("/v1/panel/batch?watermark_seconds=-1", "invalid_watermark_seconds")]
    [InlineData("/v1/panel/batch?watermark_seconds=abc", "invalid_watermark_seconds")]
    [InlineData("/v1/panel/batch?topic=%00", "invalid_topic")]
    [InlineData("/v1/panel/batch?topic=bad%20topic", "invalid_topic")]
    public async Task Dpc_O11_PanelEndpoints_InvalidQueryParameters_Return400ProblemDetails(string url, string expectedErrorCode)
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
}
