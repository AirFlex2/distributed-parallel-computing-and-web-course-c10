using EnrollmentService.Repositories;
using Npgsql;

namespace EnrollmentService.Services;

/// <summary>
/// Перевірка інваріантів історії поколінь координатора та місткості груп (РПО ЛР6 О6.3).
/// Підтримує основний контур (production) та ізольовану пісочницю (unsafe_test).
/// </summary>
public sealed class CoordinatorHistoryService
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly CoordinatorRepository _coordRepo;

    public CoordinatorHistoryService(IDbConnectionFactory connectionFactory, CoordinatorRepository coordRepo)
    {
        _connectionFactory = connectionFactory;
        _coordRepo = coordRepo;
    }

    public async Task<object> CheckHistoryInvariantsAsync(
        string scope = "production",
        CancellationToken cancellationToken = default)
    {
        bool checkUnsafe = string.Equals(scope, "unsafe_test", StringComparison.OrdinalIgnoreCase);
        var history = await _coordRepo.GetHistoryAsync(includeIsolatedTest: checkUnsafe, limit: 500, cancellationToken);
        var scopedEvents = checkUnsafe
            ? history.Where(h => h.IsIsolatedTest).ToList()
            : history.Where(h => !h.IsIsolatedTest).ToList();

        var violations = new List<string>();
        long maxRegisteredGen = 0;
        var seenIntents = new HashSet<Guid>();
        int regCount = 0;
        int acceptedCount = 0;
        int rejectedCount = 0;

        foreach (var h in scopedEvents)
        {
            if (h.EventKind == "generation_registered" && h.Accepted)
            {
                regCount++;
                if (h.Generation <= maxRegisteredGen)
                {
                    violations.Add($"seq={h.Seq}: non-monotonic generation registration {h.Generation} <= {maxRegisteredGen}");
                }
                else
                {
                    maxRegisteredGen = h.Generation;
                }
            }
            else if (h.EventKind == "assign_accepted" && h.Accepted)
            {
                acceptedCount++;
                if (maxRegisteredGen > 0 && h.Generation < maxRegisteredGen)
                {
                    violations.Add($"seq={h.Seq}: stale generation {h.Generation} accepted after generation {maxRegisteredGen} (owner={h.Owner})");
                }
                if (h.IntentId.HasValue && !seenIntents.Add(h.IntentId.Value))
                {
                    violations.Add($"seq={h.Seq}: duplicate assignment for intent {h.IntentId.Value}");
                }
            }
            else if (!h.Accepted)
            {
                rejectedCount++;
            }
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        if (!checkUnsafe)
        {
            await using var seatCmd = new NpgsqlCommand(@"
                SELECT COUNT(*)
                FROM discipline_group
                WHERE available < 0 OR available > seats;", conn);
            long badSeats = (long)(await seatCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
            if (badSeats > 0)
            {
                violations.Add($"discipline_group capacity invariant violated on {badSeats} groups");
            }

            await using var dupIntentCmd = new NpgsqlCommand(@"
                SELECT COUNT(*) FROM (
                    SELECT intent_id FROM coordinator_history
                    WHERE is_isolated_test = FALSE AND event_kind = 'assign_accepted' AND accepted = TRUE AND intent_id IS NOT NULL
                    GROUP BY intent_id HAVING COUNT(*) > 1
                ) sub;", conn);
            long dupIntents = (long)(await dupIntentCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
            if (dupIntents > 0)
            {
                violations.Add($"duplicate accepted intent assignments: {dupIntents}");
            }
        }
        else
        {
            await using var unsafeCmd = new NpgsqlCommand(@"
                SELECT group_id, seats, available
                FROM unsafe_fencing_sandbox_groups
                WHERE available < 0 OR available > seats;", conn);
            await using var rd = await unsafeCmd.ExecuteReaderAsync(cancellationToken);
            while (await rd.ReadAsync(cancellationToken))
            {
                violations.Add($"unsafe sandbox group '{rd.GetString(0)}' capacity violated: seats={rd.GetInt32(1)}, available={rd.GetInt32(2)}");
            }
        }

        return new
        {
            ok = violations.Count == 0,
            scope = checkUnsafe ? "unsafe_test" : "production",
            checked_events = scopedEvents.Count,
            registered_generations = regCount,
            accepted_assignments = acceptedCount,
            rejected_operations = rejectedCount,
            highest_generation = maxRegisteredGen,
            violations
        };
    }
}
