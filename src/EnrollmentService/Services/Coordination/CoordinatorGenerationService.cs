using System.Text;
using System.Text.Json;
using EnrollmentService.Domain;
using EnrollmentService.Repositories;

namespace EnrollmentService.Services;

/// <summary>
/// Читання поточного власника ролі з etcd та транзакційна реєстрація покоління на ресурсі (РПО ЛР6 О6.1–О6.2).
/// </summary>
public sealed class CoordinatorGenerationService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly CoordinatorRepository _coordRepo;
    private readonly ServiceOptions _options;

    public CoordinatorGenerationService(
        IDbConnectionFactory connectionFactory,
        IHttpClientFactory httpClientFactory,
        CoordinatorRepository coordRepo,
        ServiceOptions options)
    {
        _connectionFactory = connectionFactory;
        _httpClientFactory = httpClientFactory;
        _coordRepo = coordRepo;
        _options = options;
    }

    public async Task<ServiceResult<CoordinatorStatusDto>> GetCurrentCoordinatorAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var etcdOwner = await ReadEtcdOwnerAsync(null, cancellationToken);
            if (etcdOwner == null)
            {
                return ServiceResult<CoordinatorStatusDto>.Ok(new CoordinatorStatusDto(null, null));
            }
            return ServiceResult<CoordinatorStatusDto>.Ok(new CoordinatorStatusDto(etcdOwner.Value.Owner, etcdOwner.Value.Generation));
        }
        catch (Exception ex)
        {
            StructuredJsonLogger.LogEvent(_options.InstanceId, "etcd_unavailable", new Dictionary<string, object?>
            {
                ["error"] = ex.Message
            });
            return ServiceResult<CoordinatorStatusDto>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "etcd_unavailable",
                "Служба координації etcd недоступна",
                $"Не вдалося отримати власника ролі з etcd ({_options.EtcdUrl}): {ex.Message}");
        }
    }

    public async Task<ServiceResult<object>> RegisterGenerationAsync(
        CoordinatorRegisterRequestDto req,
        bool verifyEtcd = true,
        CancellationToken cancellationToken = default)
    {
        string role = string.IsNullOrWhiteSpace(req.Role) ? _options.CoordinatorRoleName : req.Role.Trim();
        string owner = req.Owner?.Trim() ?? string.Empty;
        bool isSandboxRole = string.Equals(role, CoordinatorService.SandboxRoleName, StringComparison.Ordinal);

        if (isSandboxRole && !_options.AllowTestOverrides)
        {
            return ServiceResult<object>.Failure(
                StatusCodes.Status403Forbidden,
                "test_override_disabled",
                "Ізольована роль пісочниці дозволена лише при ALLOW_TEST_OVERRIDES=true",
                "Увімкніть ALLOW_TEST_OVERRIDES=true для проведення досліду в ізольованій пісочниці.");
        }

        if (string.IsNullOrWhiteSpace(owner) || req.Generation <= 0)
        {
            return ServiceResult<object>.Failure(
                StatusCodes.Status422UnprocessableEntity,
                "invalid_coordinator_registration",
                "Некоректні параметри реєстрації покоління",
                "Потрібні непорожнє поле 'owner' та додатне 'generation'.");
        }

        if (verifyEtcd)
        {
            try
            {
                string targetKey = isSandboxRole ? CoordinatorService.SandboxRoleKey : _options.CoordinatorRoleKey;
                var currentEtcd = await ReadEtcdOwnerAsync(targetKey, cancellationToken);
                if (currentEtcd == null ||
                    !string.Equals(currentEtcd.Value.Owner, owner, StringComparison.Ordinal) ||
                    currentEtcd.Value.Generation != req.Generation)
                {
                    await _coordRepo.RecordHistoryStandaloneAsync(
                        "generation_rejected", role, owner, req.Generation, currentEtcd?.Generation,
                        _options.FencingEnabled, null, null, null, null, null, false,
                        "etcd_lease_mismatch_or_expired", isSandboxRole, cancellationToken);

                    return ServiceResult<object>.Failure(
                        StatusCodes.Status409Conflict,
                        "etcd_generation_mismatch",
                        "Покоління не підтверджене поточною орендою etcd",
                        $"У etcd не підтверджено володіння '{owner}' з generation={req.Generation}.");
                }
            }
            catch (Exception ex)
            {
                return ServiceResult<object>.Failure(
                    StatusCodes.Status503ServiceUnavailable,
                    "etcd_unavailable",
                    "Служба координації etcd недоступна",
                    ex.Message);
            }
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            var current = await _coordRepo.GetStateForUpdateAsync(role, conn, tx, cancellationToken);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

            if (current != null &&
                (req.Generation < current.Generation ||
                 (req.Generation == current.Generation && !string.Equals(req.Owner, current.Owner, StringComparison.Ordinal))))
            {
                await _coordRepo.InsertHistoryAsync(
                    "generation_rejected", role, owner, req.Generation, current.Generation,
                    _options.FencingEnabled, null, null, null, null, null, false,
                    "stale_generation_registration", isSandboxRole, nowUtc, conn, tx, cancellationToken);
                await tx.CommitAsync(cancellationToken);

                return ServiceResult<object>.Failure(
                    StatusCodes.Status409Conflict,
                    "stale_generation",
                    "Спроба зареєструвати застаріле покоління",
                    $"Зареєстроване покоління {current.Generation} ({current.Owner}) перевищує або суперечить {req.Generation} ({owner}).");
            }

            await _coordRepo.UpsertStateAsync(role, owner, req.Generation, nowUtc, conn, tx, cancellationToken);
            await _coordRepo.InsertHistoryAsync(
                "generation_registered", role, owner, req.Generation, req.Generation,
                _options.FencingEnabled, null, null, null, null, null, true,
                null, isSandboxRole, nowUtc, conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return ServiceResult<object>.Ok(new
            {
                registered = true,
                role,
                owner,
                generation = req.Generation
            });
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<(string Owner, long Generation)?> ReadEtcdOwnerAsync(
        string? roleKeyOverride,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("etcd");
        client.Timeout = TimeSpan.FromSeconds(3);
        string targetKey = string.IsNullOrWhiteSpace(roleKeyOverride) ? _options.CoordinatorRoleKey : roleKeyOverride;
        string b64Key = Convert.ToBase64String(Encoding.UTF8.GetBytes(targetKey));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_options.EtcdUrl}/v3/kv/range")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { key = b64Key }), Encoding.UTF8, "application/json")
        };
        using var resp = await client.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        string raw = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("kvs", out var kvsEl) || kvsEl.GetArrayLength() == 0)
        {
            return null;
        }

        var kv = kvsEl[0];
        string ownerB64 = kv.TryGetProperty("value", out var vEl) ? (vEl.GetString() ?? string.Empty) : string.Empty;
        string owner = Encoding.UTF8.GetString(Convert.FromBase64String(ownerB64));
        long gen = kv.GetProperty("create_revision").ValueKind == JsonValueKind.String
            ? long.Parse(kv.GetProperty("create_revision").GetString()!)
            : kv.GetProperty("create_revision").GetInt64();
        return (owner, gen);
    }
}
