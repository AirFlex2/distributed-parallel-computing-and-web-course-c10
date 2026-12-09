using EnrollmentService.Domain;
using EnrollmentService.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Фасад Web-контуру запису на дисципліни, що зберігає сумісний публічний API
/// та делегує виконання сфокусованим сервісам створення, модифікації, запитів і звірки з відомістю.
/// </summary>
public sealed class EnrollmentService : IWebEnrollmentConfirmationService
{
    private readonly EnrollmentCreationService _creation;
    private readonly EnrollmentModificationService _modification;
    private readonly EnrollmentQueryService _query;
    private readonly RosterConfirmationService _rosterConfirmation;

    [ActivatorUtilitiesConstructor]
    public EnrollmentService(
        EnrollmentCreationService creation,
        EnrollmentModificationService modification,
        EnrollmentQueryService query,
        RosterConfirmationService rosterConfirmation)
    {
        _creation = creation;
        _modification = modification;
        _query = query;
        _rosterConfirmation = rosterConfirmation;
    }

    public EnrollmentService(
        GroupRepository groupRepo,
        EnrollmentRepository enrollmentRepo,
        DecanateRepository decanateRepo,
        IDbConnectionFactory connectionFactory,
        ServiceOptions options,
        OutboxRepository? outboxRepo = null,
        OperationRepository? operationRepo = null,
        NotificationRepository? notificationRepo = null,
        SecondChoiceRepository? secondChoiceRepo = null)
    {
        _ = decanateRepo;
        var resolvedOutbox = outboxRepo ?? new OutboxRepository();
        var resolvedNotification = notificationRepo ?? new NotificationRepository(connectionFactory, resolvedOutbox);
        var resolvedOperation = operationRepo ?? new OperationRepository(connectionFactory, resolvedNotification);
        var resolvedSecondChoice = secondChoiceRepo ?? new SecondChoiceRepository(connectionFactory);

        _creation = new EnrollmentCreationService(
            groupRepo, enrollmentRepo, connectionFactory, options, resolvedOutbox, resolvedNotification, resolvedSecondChoice);
        _modification = new EnrollmentModificationService(
            groupRepo, enrollmentRepo, connectionFactory, options, resolvedOutbox, resolvedOperation);
        _query = new EnrollmentQueryService(groupRepo, enrollmentRepo);
        _rosterConfirmation = new RosterConfirmationService(
            enrollmentRepo, connectionFactory, options, resolvedOutbox, resolvedNotification, resolvedSecondChoice);
    }

    public Task<ServiceResult<WebEnrollmentResponseDto>> CreateEnrollmentAsync(
        string studentId,
        CreateWebEnrollmentDto dto,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
        => _creation.CreateEnrollmentAsync(studentId, dto, idempotencyKey, cancellationToken);

    public Task<ServiceResult<WebEnrollmentResponseDto>> ConfirmEnrollmentAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
        => _modification.ConfirmEnrollmentAsync(studentId, enrollmentId, cancellationToken);

    public Task<ServiceResult<WebEnrollmentResponseDto>> CancelEnrollmentAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
        => _modification.CancelEnrollmentAsync(studentId, enrollmentId, cancellationToken);

    public Task<ServiceResult<WebEnrollmentListResponseDto>> GetStudentEnrollmentsAsync(
        string studentId,
        int limit,
        string? cursorRaw,
        CancellationToken cancellationToken = default)
        => _query.GetStudentEnrollmentsAsync(studentId, limit, cursorRaw, cancellationToken);

    public Task<ServiceResult<WebEnrollmentResponseDto>> GetEnrollmentByIdAsync(
        string studentId,
        Guid enrollmentId,
        CancellationToken cancellationToken = default)
        => _query.GetEnrollmentByIdAsync(studentId, enrollmentId, cancellationToken);

    public Task<ServiceResult<WebEnrollmentResponseDto>> PatchEnrollmentGroupAsync(
        string studentId,
        Guid enrollmentId,
        PatchWebEnrollmentDto dto,
        string? ifMatchHeader = null,
        CancellationToken cancellationToken = default)
        => _modification.PatchEnrollmentGroupAsync(studentId, enrollmentId, dto, ifMatchHeader, cancellationToken);

    public Task<RosterConfirmationResult> ConfirmEnrollmentDetailedAsync(
        Guid enrollmentId,
        Guid requestId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
        => _rosterConfirmation.ConfirmEnrollmentDetailedAsync(enrollmentId, requestId, conn, tx, cancellationToken);

    public Task<RosterConfirmationResult> ConfirmEnrollmentDetailedAsync(
        Guid enrollmentId,
        Guid requestId,
        CancellationToken cancellationToken = default)
        => _rosterConfirmation.ConfirmEnrollmentDetailedAsync(enrollmentId, requestId, cancellationToken);

    public Task<bool> ConfirmEnrollmentFromRosterAsync(
        Guid enrollmentId,
        Guid requestId,
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken cancellationToken = default)
        => _rosterConfirmation.ConfirmEnrollmentFromRosterAsync(enrollmentId, requestId, conn, tx, cancellationToken);

    public Task<bool> ConfirmEnrollmentFromRosterAsync(
        Guid enrollmentId,
        Guid requestId,
        CancellationToken cancellationToken = default)
        => _rosterConfirmation.ConfirmEnrollmentFromRosterAsync(enrollmentId, requestId, cancellationToken);

    public Task<int> ReconcilePendingRosterConfirmationsAsync(CancellationToken cancellationToken = default)
        => _rosterConfirmation.ReconcilePendingRosterConfirmationsAsync(cancellationToken);

    public Task<ServiceResult<WebDisciplineListResponseDto>> GetDisciplinesAsync(
        int limit,
        string? cursorRaw,
        bool includeTest,
        CancellationToken cancellationToken = default)
        => _query.GetDisciplinesAsync(limit, cursorRaw, includeTest, cancellationToken);

    public Task<int> CleanupExpiredIdempotencyKeysAsync(
        int? batchSize = null,
        CancellationToken cancellationToken = default)
        => _modification.CleanupExpiredIdempotencyKeysAsync(batchSize, cancellationToken);
}
