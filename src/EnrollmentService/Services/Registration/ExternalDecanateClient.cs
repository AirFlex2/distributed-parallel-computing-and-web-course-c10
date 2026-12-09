using System.Net;
using System.Text;
using System.Text.Json;

namespace EnrollmentService.Services;

public sealed record ExternalSimulatorResult(string Status, string? EffectId, string? Reason);

/// <summary>
/// Клієнт виклику зовнішньої системи деканату (external-sim) з ідемпотентністю за operation_id
/// та повторними спробами при 503/Retry-After і транспортних помилках (Web ЛР4 О4.3–О4.4).
/// </summary>
public sealed class ExternalDecanateClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceOptions _options;

    public ExternalDecanateClient(IHttpClientFactory httpClientFactory, ServiceOptions options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
    }

    public async Task<ExternalSimulatorResult> CallWithRetryAsync(
        Guid operationId,
        Guid enrollmentId,
        string studentId,
        string groupId,
        string disciplineId,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("external-sim");
        client.Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, _options.ExternalSimTimeoutMs));
        string url = $"{_options.ExternalSimUrl}/registrations";

        int attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            attempt++;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("Idempotency-Key", operationId.ToString("D"));
                req.Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        operation_id = operationId.ToString("D"),
                        enrollment_id = enrollmentId.ToString("D"),
                        student_id = studentId,
                        group_id = groupId,
                        discipline_id = disciplineId
                    }),
                    Encoding.UTF8,
                    "application/json");

                using var resp = await client.SendAsync(req, cancellationToken);
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable || (int)resp.StatusCode >= 500)
                {
                    int waitSeconds = 1;
                    if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalSeconds >= 1)
                    {
                        waitSeconds = (int)Math.Ceiling(Math.Min(10.0, delta.TotalSeconds));
                    }

                    StructuredJsonLogger.LogEvent(_options.InstanceId, "external_sim_temporary_unavailable", new Dictionary<string, object?>
                    {
                        ["operation_id"] = operationId.ToString("D"),
                        ["attempt"] = attempt,
                        ["status_code"] = (int)resp.StatusCode,
                        ["retry_after_s"] = waitSeconds
                    });

                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                string json = await resp.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                string simStatus = doc.RootElement.GetProperty("status").GetString() ?? "rejected";
                string? effectId = doc.RootElement.TryGetProperty("effect_id", out var effEl) ? effEl.GetString() : null;
                string? reason = doc.RootElement.TryGetProperty("reason", out var reasonEl) ? reasonEl.GetString() : null;

                return new ExternalSimulatorResult(simStatus, effectId, reason);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                int backoffMs = Math.Min(3000, 500 * attempt);
                StructuredJsonLogger.LogEvent(_options.InstanceId, "external_sim_transport_retry", new Dictionary<string, object?>
                {
                    ["operation_id"] = operationId.ToString("D"),
                    ["attempt"] = attempt,
                    ["backoff_ms"] = backoffMs,
                    ["error"] = ex.Message
                });

                await Task.Delay(backoffMs, cancellationToken);
            }
        }

        throw new OperationCanceledException(cancellationToken);
    }
}
