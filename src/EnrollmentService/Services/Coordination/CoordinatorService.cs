using System.Text.Json.Serialization;
using EnrollmentService.Domain;

namespace EnrollmentService.Services;

public sealed record CoordinatorRegisterRequestDto(
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("owner")] string? Owner,
    [property: JsonPropertyName("generation")] long Generation
);

public sealed record CoordinatorAssignRequestDto(
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("owner")] string? Owner,
    [property: JsonPropertyName("generation")] long Generation,
    [property: JsonPropertyName("intent_id")] Guid IntentId,
    [property: JsonPropertyName("request_id")] Guid? RequestId = null,
    [property: JsonPropertyName("student_id")] string? StudentId = null,
    [property: JsonPropertyName("target_group_id")] string? TargetGroupId = null
);

public sealed record CoordinatorStatusDto(
    [property: JsonPropertyName("owner")] string? Owner,
    [property: JsonPropertyName("generation")] long? Generation
);

/// <summary>
/// Фасад сервісу координації та захисту ресурсу поколінням (РПО ЛР6 О6.1–О6.3),
/// що делегує роботу сфокусованим сервісам поколінь, призначення, перевірки історії та пісочниці.
/// </summary>
public sealed class CoordinatorService
{
    public const string SandboxRoleName = "assigner-sandbox";
    public const string SandboxRoleKey = "/roles/assigner-sandbox";

    private readonly CoordinatorGenerationService _generationService;
    private readonly SecondChoiceAssignmentService _assignmentService;
    private readonly CoordinatorHistoryService _historyService;
    private readonly FencingExperimentService _sandboxService;

    public CoordinatorService(
        CoordinatorGenerationService generationService,
        SecondChoiceAssignmentService assignmentService,
        CoordinatorHistoryService historyService,
        FencingExperimentService sandboxService)
    {
        _generationService = generationService;
        _assignmentService = assignmentService;
        _historyService = historyService;
        _sandboxService = sandboxService;
    }

    public Task<ServiceResult<CoordinatorStatusDto>> GetCurrentCoordinatorAsync(CancellationToken cancellationToken = default)
        => _generationService.GetCurrentCoordinatorAsync(cancellationToken);

    public Task<ServiceResult<object>> RegisterGenerationAsync(
        CoordinatorRegisterRequestDto req,
        bool verifyEtcd = true,
        CancellationToken cancellationToken = default)
        => _generationService.RegisterGenerationAsync(req, verifyEtcd, cancellationToken);

    public Task<ServiceResult<object>> AssignSecondChoiceAsync(
        CoordinatorAssignRequestDto req,
        CancellationToken cancellationToken = default)
        => _assignmentService.AssignSecondChoiceAsync(req, cancellationToken);

    public Task<object> CheckHistoryInvariantsAsync(
        string scope = "production",
        CancellationToken cancellationToken = default)
        => _historyService.CheckHistoryInvariantsAsync(scope, cancellationToken);

    public Task<object> ResetSandboxAsync(CancellationToken cancellationToken = default)
        => _sandboxService.ResetSandboxAsync(cancellationToken);

    public Task<object> GetSandboxPendingAsync(CancellationToken cancellationToken = default)
        => _sandboxService.GetSandboxPendingAsync(cancellationToken);

    public Task<ServiceResult<object>> AssignSandboxAsync(
        CoordinatorAssignRequestDto req,
        CancellationToken cancellationToken = default)
        => _sandboxService.AssignSandboxAsync(req, cancellationToken);
}
