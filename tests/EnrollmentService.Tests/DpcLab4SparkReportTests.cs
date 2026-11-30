using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace EnrollmentService.Tests;

public sealed class DpcLab4SparkReportTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _baseFactory;

    public DpcLab4SparkReportTests(WebApplicationFactory<Program> factory)
    {
        _baseFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("SPARK_RUNNER_URL", "http://localhost:8095");
            builder.UseSetting("SPARK_DEFAULT_DATASET", "control");
            builder.UseSetting("ENABLE_WORKERS", "false");
        });
    }

    private static async Task<bool> IsSparkAndDbReadyAsync()
    {
        if (!await TestEnvironment.IsDatabaseAvailableAsync())
        {
            return false;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var health = await http.GetAsync("http://localhost:8095/health");
            if (!health.IsSuccessStatusCode) return false;
            using var ctrl = await http.GetAsync("http://localhost:8095/reference?dataset=control");
            return ctrl.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string FindRepoFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"File not found: {Path.Combine(segments)}");
    }

    [SkippableFact]
    public async Task Dpc_O41_ControlManifest_MatchesExpectedSchemaAndHotKeyShare()
    {
        Skip.If(!await IsSparkAndDbReadyAsync(), "Spark runner or control dataset not available.");

        string manifestPath = FindRepoFile("data", "spark", "datasets", "control", "manifest.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        var root = doc.RootElement;

        Assert.Equal("control", root.GetProperty("preset").GetString());
        Assert.Equal(42, root.GetProperty("seed").GetInt32());
        Assert.Equal(20, root.GetProperty("rows").GetInt32());
        Assert.Equal("DISC-001", root.GetProperty("hot_key").GetString());
        Assert.Equal(0.4, root.GetProperty("measured_hot_share").GetDouble(), 3);
        Assert.Equal("DISC-005", root.GetProperty("zero_enrollment_discipline").GetString());
    }

    [SkippableFact]
    public async Task Dpc_O42_O43_O44_SparkReport_BaselineAndSalting_MatchReferenceAcrossInstances()
    {
        Skip.If(!await IsSparkAndDbReadyAsync(), "PostgreSQL or Spark runner (8095) not accessible.");

        using var factoryA = _baseFactory.WithWebHostBuilder(b => b.UseSetting("INSTANCE_ID", "app-a"));
        using var factoryB = _baseFactory.WithWebHostBuilder(b => b.UseSetting("INSTANCE_ID", "app-b"));
        using var anonClient = factoryA.CreateClient();
        using var dpcA = factoryA.CreateClient();
        using var dpcB = factoryB.CreateClient();

        dpcA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        dpcB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);

        // 1. Захист Bearer-токеном РПО
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/v1/reports/main")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PostAsync("/v1/reports/main/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/v1/reports/main/reference?dataset=control")).StatusCode);

        // 2. Еталон без Spark (О4.3)
        using var refResp = await dpcA.GetAsync("/v1/reports/main/reference?dataset=control");
        Assert.Equal(HttpStatusCode.OK, refResp.StatusCode);
        using var refDoc = JsonDocument.Parse(await refResp.Content.ReadAsStringAsync());
        var refRows = refDoc.RootElement.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(7, refRows.Count); // 5 дисциплін + 2 факультети

        foreach (string mode in new[] { "baseline", "salting" })
        {
            using var refreshResp = await dpcA.PostAsync(
                "/v1/reports/main/refresh",
                new StringContent(JsonSerializer.Serialize(new { dataset = "control", mode, partitions = 4, salt_buckets = 4 }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, refreshResp.StatusCode);

            // Конкурентний запуск другого звіту під час виконання має повертати 409 Conflict
            using var conflictResp = await dpcB.PostAsync(
                "/v1/reports/main/refresh",
                new StringContent(JsonSerializer.Serialize(new { dataset = "control", mode = "baseline" }), Encoding.UTF8, "application/json"));
            if (conflictResp.StatusCode != HttpStatusCode.Conflict)
            {
                // Якщо миттєво не повернуло 409 (якщо Spark щойно встиг завершити), допускаємо лише якщо state вже 'done'
                using var chk = JsonDocument.Parse(await (await dpcB.GetAsync("/v1/reports/main")).Content.ReadAsStringAsync());
                Assert.Equal("done", chk.RootElement.GetProperty("job").GetProperty("state").GetString());
            }

            JsonDocument? finalDocA = null;
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                var poll = await dpcA.GetAsync("/v1/reports/main");
                Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
                var doc = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
                string state = doc.RootElement.GetProperty("job").GetProperty("state").GetString()!;
                if (state == "done")
                {
                    finalDocA = doc;
                    break;
                }
                Assert.NotEqual("failed", state);
                doc.Dispose();
            }

            Assert.NotNull(finalDocA);
            using (finalDocA)
            {
                // Перевірка узгодженості між app-a та app-b (через PostgreSQL)
                using var docB = JsonDocument.Parse(await (await dpcB.GetAsync("/v1/reports/main")).Content.ReadAsStringAsync());
                Assert.Equal(
                    finalDocA!.RootElement.GetProperty("job").GetProperty("run_id").GetString(),
                    docB.RootElement.GetProperty("job").GetProperty("run_id").GetString());
                Assert.Equal(7, docB.RootElement.GetProperty("rows").GetArrayLength());

                string planText = finalDocA.RootElement.GetProperty("job").GetProperty("plan").GetString() ?? "";
                Assert.Contains("Exchange", planText);
                Assert.Contains("HashAggregate", planText);

                // Порівняння кожного ключа (level, entity_id) з незалежним еталоном у межах 1e-6
                var sparkRows = finalDocA.RootElement.GetProperty("rows").EnumerateArray().ToList();
                Assert.Equal(refRows.Count, sparkRows.Count);
                foreach (var sr in sparkRows)
                {
                    string level = sr.GetProperty("level").GetString()!;
                    string eid = sr.GetProperty("entity_id").GetString()!;
                    var mr = refRows.Single(r => r.GetProperty("level").GetString() == level && r.GetProperty("entity_id").GetString() == eid);

                    Assert.Equal(mr.GetProperty("enrolled_count").GetInt64(), sr.GetProperty("enrolled_count").GetInt64());
                    Assert.Equal(mr.GetProperty("capacity").GetInt64(), sr.GetProperty("capacity").GetInt64());
                    Assert.True(
                        Math.Abs(mr.GetProperty("occupancy_ratio").GetDouble() - sr.GetProperty("occupancy_ratio").GetDouble()) <= 1e-6,
                        $"Невідповідність occupancy_ratio для {level}:{eid} у режимі {mode}");
                }

                // Граничні випадки: DISC-005 має 0 записів, FAC-FAM = (4+3+0)/(15+30+25) = 0.1
                var zeroRow = sparkRows.Single(r => r.GetProperty("level").GetString() == "discipline" && r.GetProperty("entity_id").GetString() == "DISC-005");
                Assert.Equal(0L, zeroRow.GetProperty("enrolled_count").GetInt64());

                var famRow = sparkRows.Single(r => r.GetProperty("level").GetString() == "faculty" && r.GetProperty("entity_id").GetString() == "FAC-FAM");
                Assert.Equal(7L, famRow.GetProperty("enrolled_count").GetInt64());
                Assert.Equal(70L, famRow.GetProperty("capacity").GetInt64());
                Assert.True(Math.Abs(famRow.GetProperty("occupancy_ratio").GetDouble() - 0.1) <= 1e-6);
            }
        }
    }
}
