using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnrollmentService;
using EnrollmentService.Metrics;
using EnrollmentService.Queues;
using EnrollmentService.Repositories;
using EnrollmentService.Services;
using EnrollmentService.Services.Processing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EnrollmentService.Tests;

public sealed partial class E2EHttpEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public E2EHttpEndpointTests(WebApplicationFactory<Program> factory)
    {
        // Налаштовуємо тестовий веб-сервер на використання виділеної тестової конфігурації БД та токена
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_CONNECTION_STRING", TestEnvironment.ConnectionString);
            builder.UseSetting("API_AUTH_TOKEN", TestEnvironment.ApiAuthToken);
            builder.UseSetting("REGISTRATION_EXECUTION_MODE", "dpc_queue");
        });
    }

    private static Task<bool> IsDatabaseAvailableAsync() => TestEnvironment.IsDatabaseAvailableAsync();

    private static async Task EnsureTestStudentAsync(string studentId, int maxDisciplines = 5, int activeCount = 0, decimal activeEcts = 0.0m)
    {
        await using var conn = await TestEnvironment.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
            VALUES (@id, @email, @name, @maxDisc, @activeCount, @activeEcts)
            ON CONFLICT (id) DO UPDATE SET max_disciplines = @maxDisc, active_count = @activeCount, active_ects = @activeEcts;", conn);
        cmd.Parameters.AddWithValue("id", studentId);
        cmd.Parameters.AddWithValue("email", $"{studentId}@test.local");
        cmd.Parameters.AddWithValue("name", $"E2E Test Student {studentId}");
        cmd.Parameters.AddWithValue("maxDisc", maxDisciplines);
        cmd.Parameters.AddWithValue("activeCount", activeCount);
        cmd.Parameters.AddWithValue("activeEcts", activeEcts);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task EnsureTestGroupAsync(
        string groupId,
        string disciplineId,
        int seats,
        int available,
        DateTimeOffset opensAt,
        DateTimeOffset closesAt,
        decimal ects = 3.0m,
        bool dpcSandboxEnabled = true)
    {
        await using var conn = await TestEnvironment.OpenConnectionAsync();

        await using var cmdDisc = new NpgsqlCommand(@"
            INSERT INTO discipline (id, code, title, ects, is_test_only)
            VALUES (@discId, 'CODE-' || @discId, 'Test Discipline ' || @discId, @ects, TRUE)
            ON CONFLICT (id) DO UPDATE SET ects = @ects;", conn);
        cmdDisc.Parameters.AddWithValue("discId", disciplineId);
        cmdDisc.Parameters.AddWithValue("ects", ects);
        await cmdDisc.ExecuteNonQueryAsync();

        await using var cmdGroup = new NpgsqlCommand(@"
            INSERT INTO discipline_group (id, discipline_id, group_code, seats, available, opens_at, closes_at, university_tz, closed, dpc_sandbox_enabled)
            VALUES (@groupId, @discId, 'GRP-' || @groupId, @seats, @available, @opensAt, @closesAt, 'Europe/Kyiv', FALSE, @dpcSandboxEnabled)
            ON CONFLICT (id) DO UPDATE SET seats = @seats, available = @available, opens_at = @opensAt, closes_at = @closesAt, closed = FALSE, dpc_sandbox_enabled = @dpcSandboxEnabled;", conn);
        cmdGroup.Parameters.AddWithValue("groupId", groupId);
        cmdGroup.Parameters.AddWithValue("discId", disciplineId);
        cmdGroup.Parameters.AddWithValue("seats", seats);
        cmdGroup.Parameters.AddWithValue("available", available);
        cmdGroup.Parameters.AddWithValue("opensAt", opensAt);
        cmdGroup.Parameters.AddWithValue("closesAt", closesAt);
        cmdGroup.Parameters.AddWithValue("dpcSandboxEnabled", dpcSandboxEnabled);
        await cmdGroup.ExecuteNonQueryAsync();
    }

    private static bool IsStaffLogin(string login)
        => string.Equals(login, "staff-1", StringComparison.Ordinal)
           || string.Equals(login, "deanery", StringComparison.Ordinal);

    private static string ResolveDefaultPassword(string login)
        => IsStaffLogin(login) ? "StaffPass2026!" : "StudentPass2026!";

    private static async Task EnsureTestStudentIfMissingAsync(string studentId)
    {
        await using var conn = await TestEnvironment.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
            VALUES (@id, @email, @name, 5, 0, 0.0)
            ON CONFLICT (id) DO NOTHING;", conn);
        cmd.Parameters.AddWithValue("id", studentId);
        cmd.Parameters.AddWithValue("email", $"{studentId}@test.local");
        cmd.Parameters.AddWithValue("name", $"E2E Test Student {studentId}");
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> LoginWebAsync(
        HttpClient client,
        string login,
        string? password = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            login,
            password = password ?? ResolveDefaultPassword(login)
        });
        var response = await client.PostAsync(
            "/v1/auth/login",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var token = doc.RootElement.GetProperty("access_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token!;
    }

    private async Task<HttpClient> CreateAuthenticatedWebClientAsync(
        string login,
        string? password = null,
        WebApplicationFactory<Program>? customFactory = null)
    {
        var client = (customFactory ?? _factory).CreateClient();
        if (!IsStaffLogin(login))
        {
            await EnsureTestStudentIfMissingAsync(login);
        }

        await LoginWebAsync(client, login, password);
        return client;
    }

    private async Task<string> IssueFastWebTokenAsync(
        string userId,
        string role = "user",
        string? studentId = null,
        WebApplicationFactory<Program>? customFactory = null)
    {
        var targetFactory = customFactory ?? _factory;
        using var scope = targetFactory.Services.CreateScope();

        if (string.Equals(role, "user", StringComparison.Ordinal))
        {
            await EnsureTestStudentIfMissingAsync(studentId ?? userId);
        }

        var authRepo = scope.ServiceProvider.GetRequiredService<AuthRepository>();
        var rawToken = WebAuthService.GenerateOpaqueToken();
        var tokenHash = WebAuthService.HashToken(rawToken);
        await authRepo.CreateTokenAsync(
            tokenHash,
            userId,
            userId,
            role,
            string.Equals(role, "user", StringComparison.Ordinal) ? (studentId ?? userId) : null,
            DateTimeOffset.UtcNow.AddHours(2));

        return rawToken;
    }

    private static async Task WaitForTerminalStatusAsync(
        HttpClient client,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        if (client.DefaultRequestHeaders.Authorization == null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestEnvironment.ApiAuthToken);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

        while (true)
        {
            var response = await client.GetAsync($"/v1/enrollment-requests/{requestId}", linked.Token);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(linked.Token);
            using var doc = JsonDocument.Parse(json);
            string status = doc.RootElement.GetProperty("status").GetString()!;

            if (status is "done" or "rejected" or "failed")
            {
                return;
            }

            await Task.Delay(50, linked.Token);
        }
    }

    private static string FindMigrationFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "migrations", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        var curDir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (curDir != null)
        {
            var candidate = Path.Combine(curDir.FullName, "migrations", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            curDir = curDir.Parent;
        }

        throw new FileNotFoundException($"Файл міграції '{fileName}' не знайдено.");
    }

    private static Exception CombineExceptions(Exception? first, Exception second)
    {
        if (first == null)
        {
            return second;
        }

        if (first is AggregateException agg)
        {
            var list = new List<Exception>(agg.InnerExceptions) { second };
            return new AggregateException(list);
        }

        return new AggregateException(first, second);
    }
}
