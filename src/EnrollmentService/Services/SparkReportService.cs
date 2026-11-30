using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

/// <summary>
/// Сервіс оркестрації пакетних звітів Apache Spark (РПО ЛР4 О4.2–О4.5).
/// Зберігає узгоджений стан і результати у PostgreSQL між примірниками API app-a та app-b.
/// </summary>
public sealed class SparkReportService
{
    private static readonly Regex SafeNameRegex = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    private readonly SparkReportRepository _repo;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceOptions _options;

    public SparkReportService(
        SparkReportRepository repo,
        IHttpClientFactory httpClientFactory,
        ServiceOptions options)
    {
        _repo = repo;
        _httpClientFactory = httpClientFactory;
        _options = options;
    }

    public async Task<ServiceResult<SparkReportJobDto>> RefreshReportAsync(
        SparkReportRefreshRequestDto? req,
        CancellationToken cancellationToken = default)
    {
        string dataset = string.IsNullOrWhiteSpace(req?.Dataset) ? _options.SparkDefaultDataset : req!.Dataset!.Trim();
        string mode = string.IsNullOrWhiteSpace(req?.Mode) ? "baseline" : req!.Mode!.Trim().ToLowerInvariant();
        int partitions = req?.Partitions ?? _options.SparkDefaultPartitions;
        int saltBuckets = req?.SaltBuckets ?? 8;

        if (!SafeNameRegex.IsMatch(dataset))
        {
            return ServiceResult<SparkReportJobDto>.Failure(
                StatusCodes.Status400BadRequest,
                "invalid_dataset",
                "Некоректна назва набору даних",
                "Параметр dataset може містити лише латинські літери, цифри та символи _ . -.");
        }

        if (mode is not ("baseline" or "salting"))
        {
            return ServiceResult<SparkReportJobDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_report_mode",
                "Некоректний режим Spark-звіту",
                "Допустимі режими звіту: 'baseline' або 'salting'.");
        }

        if (partitions < 1 || partitions > 256 || saltBuckets < 2 || saltBuckets > 64)
        {
            return ServiceResult<SparkReportJobDto>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_spark_parameters",
                "Некоректні параметри розбиття Spark",
                "Допустимі діапазони: partitions 1..256, salt_buckets 2..64.");
        }

        // Синхронізуємо активний запуск, якщо він уже є в БД
        var active = await _repo.GetRunningRunAsync(cancellationToken);
        if (active != null)
        {
            var synced = await SyncRunFromRunnerAsync(active, cancellationToken);
            if (string.Equals(synced.State, "running", StringComparison.Ordinal))
            {
                return ServiceResult<SparkReportJobDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "report_already_running",
                    "Пакетний звіт Spark уже виконується",
                    $"Запуск '{synced.RunId}' (mode={synced.Mode}, dataset={synced.Dataset}) наразі виконується.");
            }
        }

        string runId = $"rpt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..24];
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        var client = _httpClientFactory.CreateClient("spark-runner");
        client.Timeout = TimeSpan.FromSeconds(15);

        // Перевіряємо наявність набору даних через runner /reference або напряму через аргументи
        var jobPayload = new
        {
            script = "report.py",
            args = new[]
            {
                "--facts", $"/data/datasets/{dataset}/enrollments_history",
                "--dim", $"/data/datasets/{dataset}/disciplines",
                "--out", "/data/reports/{run}",
                "--mode", mode,
                "--partitions", partitions.ToString(),
                "--salt-buckets", saltBuckets.ToString()
            }
        };

        try
        {
            using var resp = await client.PostAsync(
                $"{_options.SparkRunnerUrl}/jobs",
                new StringContent(JsonSerializer.Serialize(jobPayload), Encoding.UTF8, "application/json"),
                cancellationToken);

            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                return ServiceResult<SparkReportJobDto>.Failure(
                    StatusCodes.Status409Conflict,
                    "report_already_running",
                    "Spark-задача вже виконується",
                    body);
            }

            if (resp.StatusCode == HttpStatusCode.BadRequest)
            {
                return ServiceResult<SparkReportJobDto>.Failure(
                    StatusCodes.Status400BadRequest,
                    "invalid_spark_job",
                    "Помилка запуску Spark-задачі",
                    body);
            }

            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(body);
            string sparkJobId = doc.RootElement.GetProperty("run").GetString() ?? runId;

            await _repo.InsertRunningRunAsync(
                runId,
                sparkJobId,
                dataset,
                mode,
                partitions,
                saltBuckets,
                startedAt,
                cancellationToken);

            return ServiceResult<SparkReportJobDto>.Ok(new SparkReportJobDto(
                runId,
                sparkJobId,
                dataset,
                mode,
                partitions,
                saltBuckets,
                "running",
                startedAt,
                null,
                null,
                null,
                null,
                null));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ServiceResult<SparkReportJobDto>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "spark_runner_unavailable",
                "Сервіс запуску Spark тимчасово недоступний",
                ex.Message);
        }
    }

    public async Task<ServiceResult<SparkReportResponseDto>> GetMainReportAsync(
        CancellationToken cancellationToken = default)
    {
        var latest = await _repo.GetLatestRunAsync(cancellationToken);
        if (latest == null)
        {
            return ServiceResult<SparkReportResponseDto>.Failure(
                StatusCodes.Status404NotFound,
                "report_not_found",
                "Звіт ще не формувався",
                "Викличте POST /v1/reports/main/refresh для запуску пакетного звіту Spark.");
        }

        if (string.Equals(latest.State, "running", StringComparison.Ordinal))
        {
            latest = await SyncRunFromRunnerAsync(latest, cancellationToken);
        }

        JsonElement? stageMetricsEl = null;
        if (!string.IsNullOrWhiteSpace(latest.StageMetricsJson))
        {
            using var docMetrics = JsonDocument.Parse(latest.StageMetricsJson);
            stageMetricsEl = docMetrics.RootElement.Clone();
        }

        var jobDto = new SparkReportJobDto(
            latest.RunId,
            latest.SparkJobId,
            latest.Dataset,
            latest.Mode,
            latest.Partitions,
            latest.SaltBuckets,
            latest.State,
            latest.StartedAt,
            latest.FinishedAt,
            latest.DurationMs,
            latest.ErrorMessage,
            latest.PlanText,
            stageMetricsEl);

        // Гарантія О4.2: не повертаємо застарілий результат як результат нового незавершеного або проваленого запуску
        if (!string.Equals(latest.State, "done", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(latest.ResultJson))
        {
            return ServiceResult<SparkReportResponseDto>.Ok(new SparkReportResponseDto(
                jobDto,
                Array.Empty<SparkReportRowDto>(),
                Array.Empty<JsonElement>(),
                Array.Empty<JsonElement>()));
        }

        using var docResult = JsonDocument.Parse(latest.ResultJson);
        var root = docResult.RootElement;
        var rows = JsonSerializer.Deserialize<List<SparkReportRowDto>>(root.GetProperty("rows").GetRawText()) ?? new List<SparkReportRowDto>();
        var byDisc = root.GetProperty("by_discipline").EnumerateArray().Select(e => e.Clone()).ToList();
        var byFac = root.GetProperty("by_faculty").EnumerateArray().Select(e => e.Clone()).ToList();

        return ServiceResult<SparkReportResponseDto>.Ok(new SparkReportResponseDto(
            jobDto,
            rows,
            byDisc,
            byFac));
    }

    public async Task<ServiceResult<JsonElement>> GetReferenceReportAsync(
        string? datasetOverride,
        CancellationToken cancellationToken = default)
    {
        string dataset;
        if (!string.IsNullOrWhiteSpace(datasetOverride))
        {
            dataset = datasetOverride.Trim();
            if (!SafeNameRegex.IsMatch(dataset))
            {
                return ServiceResult<JsonElement>.Failure(
                    StatusCodes.Status400BadRequest,
                    "invalid_dataset",
                    "Некоректна назва набору даних",
                    "Параметр dataset може містити лише латинські літери, цифри та символи _ . -.");
            }
        }
        else
        {
            var latest = await _repo.GetLatestRunAsync(cancellationToken);
            dataset = latest?.Dataset ?? _options.SparkDefaultDataset;
        }

        var client = _httpClientFactory.CreateClient("spark-runner");
        client.Timeout = TimeSpan.FromSeconds(30);

        try
        {
            using var resp = await client.GetAsync(
                $"{_options.SparkRunnerUrl}/reference?dataset={Uri.EscapeDataString(dataset)}",
                cancellationToken);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return ServiceResult<JsonElement>.Failure(
                    StatusCodes.Status404NotFound,
                    "dataset_not_found",
                    "Набір даних Parquet не знайдено",
                    $"Набір даних '{dataset}' відсутній у /data/datasets.");
            }

            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(body);
            return ServiceResult<JsonElement>.Ok(doc.RootElement.Clone());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ServiceResult<JsonElement>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "reference_unavailable",
                "Не вдалося обчислити незалежний еталон звіту",
                ex.Message);
        }
    }

    private async Task<SparkReportRunRecord> SyncRunFromRunnerAsync(
        SparkReportRunRecord record,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.SparkJobId))
        {
            return record;
        }

        var client = _httpClientFactory.CreateClient("spark-runner");
        client.Timeout = TimeSpan.FromSeconds(10);

        try
        {
            using var resp = await client.GetAsync(
                $"{_options.SparkRunnerUrl}/jobs/{Uri.EscapeDataString(record.SparkJobId)}",
                cancellationToken);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                string err = "Стан Spark-запуску втрачено після перезапуску runner.";
                await _repo.UpdateRunCompletionAsync(
                    record.RunId, "failed", DateTimeOffset.UtcNow, null, err, null, null, null, cancellationToken);
                return record with { State = "failed", FinishedAt = DateTimeOffset.UtcNow, ErrorMessage = err };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return record;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string runnerState = root.GetProperty("state").GetString() ?? "running";

            if (string.Equals(runnerState, "running", StringComparison.Ordinal))
            {
                return record;
            }

            DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
            if (string.Equals(runnerState, "done", StringComparison.Ordinal) &&
                root.TryGetProperty("summary", out var summaryEl))
            {
                double? durationMs = summaryEl.TryGetProperty("duration_ms", out var durEl)
                    ? durEl.GetDouble()
                    : (root.TryGetProperty("seconds", out var secEl) ? secEl.GetDouble() * 1000.0 : null);
                string? planText = summaryEl.TryGetProperty("plan", out var planEl) ? planEl.GetString() : null;
                string? stageMetricsJson = summaryEl.TryGetProperty("stage_metrics", out var metricsEl) ? metricsEl.GetRawText() : null;

                string resultJson = JsonSerializer.Serialize(new
                {
                    rows = summaryEl.GetProperty("rows"),
                    by_discipline = summaryEl.GetProperty("by_discipline"),
                    by_faculty = summaryEl.GetProperty("by_faculty")
                });

                await _repo.UpdateRunCompletionAsync(
                    record.RunId,
                    "done",
                    finishedAt,
                    durationMs,
                    null,
                    planText,
                    stageMetricsJson,
                    resultJson,
                    cancellationToken);

                return record with
                {
                    State = "done",
                    FinishedAt = finishedAt,
                    DurationMs = durationMs,
                    ErrorMessage = null,
                    PlanText = planText,
                    StageMetricsJson = stageMetricsJson,
                    ResultJson = resultJson
                };
            }

            string failReason = "Spark job failed";
            if (root.TryGetProperty("log", out var logEl) && logEl.ValueKind == JsonValueKind.Array && logEl.GetArrayLength() > 0)
            {
                var tailLines = logEl.EnumerateArray().TakeLast(8).Select(x => x.GetString() ?? "");
                failReason = string.Join("\n", tailLines);
            }

            await _repo.UpdateRunCompletionAsync(
                record.RunId, "failed", finishedAt, null, failReason, null, null, null, cancellationToken);

            return record with { State = "failed", FinishedAt = finishedAt, ErrorMessage = failReason };
        }
        catch
        {
            return record;
        }
    }
}
