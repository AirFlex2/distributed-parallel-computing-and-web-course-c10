using System.Diagnostics;

namespace EnrollmentService.Services;

public sealed class SimulatedRayWorkerCrashException : Exception
{
    public SimulatedRayWorkerCrashException(string message) : base(message) { }
}

// Web О2.3, О4.4 та РПО О3.4: Контрольовані відмови (/faults).
// - after_commit_before_response: після COMMIT створення Web-запису, до HTTP-відповіді.
// - after_effect_before_commit / after_effect_before_ack: після застосування ефекту, до ack задачі.
// - publisher_before_send: у процесі publisher перед відправкою повідомлення до Kafka (О4.4 Web).
// - after_external_before_commit: у процесі worker після відповіді external-sim, до фіксації локальної транзакції (О4.4 Web).
public static class FaultInjector
{
    public const string AfterCommitBeforeResponseFaultName = "after_commit_before_response";
    public const string AfterEffectBeforeAckFaultName = "after_effect_before_ack";
    public const string PublisherBeforeSendFaultName = "publisher_before_send";
    public const string AfterExternalBeforeCommitFaultName = "after_external_before_commit";

    // Тестові перехоплювачі виключно для xUnit-тестів в одному процесі (щоб не вбивати процес тест-раннера).
    public static Action<string, Guid, string, string?>? InProcessTestFaultIntercept { get; set; }
    public static Action<string, Guid, string>? InProcessAfterEffectFaultIntercept { get; set; }
    public static Action<string, Guid, int>? InProcessPublisherFaultIntercept { get; set; }
    public static Action<string, Guid, Guid, string>? InProcessAfterExternalFaultIntercept { get; set; }

    public static void MaybeTriggerAfterCommitBeforeResponse(
        ServiceOptions options,
        Guid enrollmentId,
        string studentId,
        string? idempotencyKey)
    {
        if (!TryClaimFaultFlag(options, AfterCommitBeforeResponseFaultName))
        {
            return;
        }

        StructuredJsonLogger.LogEvent(options.InstanceId, "fault.hit", new Dictionary<string, object?>
        {
            ["place"] = AfterCommitBeforeResponseFaultName,
            ["fault"] = AfterCommitBeforeResponseFaultName,
            ["enrollment_id"] = enrollmentId.ToString("D"),
            ["student_id"] = studentId,
            ["idempotency_key"] = idempotencyKey
        });

        var intercept = InProcessTestFaultIntercept;
        if (intercept != null)
        {
            intercept(options.InstanceId, enrollmentId, studentId, idempotencyKey);
            return;
        }

        Environment.Exit(137);
        Environment.FailFast("Controlled fault: after_commit_before_response");
    }

    public static void MaybeTriggerAfterEffectBeforeAckInProcess(
        ServiceOptions options,
        Guid requestId,
        string studentId)
    {
        if (!TryClaimFaultFlag(options, AfterEffectBeforeAckFaultName))
        {
            return;
        }

        StructuredJsonLogger.LogEvent(options.InstanceId, "fault.hit", new Dictionary<string, object?>
        {
            ["place"] = AfterEffectBeforeAckFaultName,
            ["fault"] = AfterEffectBeforeAckFaultName,
            ["request_id"] = requestId.ToString("D"),
            ["student_id"] = studentId
        });

        var intercept = InProcessAfterEffectFaultIntercept;
        if (intercept != null)
        {
            intercept(options.InstanceId, requestId, studentId);
        }

        throw new SimulatedRayWorkerCrashException(
            $"Simulated Ray worker crash ({AfterEffectBeforeAckFaultName}) after receiver committed effect for request {requestId}.");
    }

    public static void MaybeTriggerPublisherBeforeSend(
        ServiceOptions options,
        Guid eventId,
        int batchCount)
    {
        if (!TryClaimFaultFlag(options, PublisherBeforeSendFaultName))
        {
            return;
        }

        StructuredJsonLogger.LogEvent(options.InstanceId, "fault.hit", new Dictionary<string, object?>
        {
            ["place"] = PublisherBeforeSendFaultName,
            ["fault"] = PublisherBeforeSendFaultName,
            ["event_id"] = eventId.ToString("D"),
            ["batch_count"] = batchCount
        });

        var intercept = InProcessPublisherFaultIntercept;
        if (intercept != null)
        {
            intercept(options.InstanceId, eventId, batchCount);
            return;
        }

        Environment.Exit(137);
        Environment.FailFast("Controlled fault: publisher_before_send");
    }

    public static void MaybeTriggerAfterExternalBeforeCommit(
        ServiceOptions options,
        Guid operationId,
        Guid eventId,
        string externalStatus)
    {
        if (!TryClaimFaultFlag(options, AfterExternalBeforeCommitFaultName))
        {
            return;
        }

        StructuredJsonLogger.LogEvent(options.InstanceId, "fault.hit", new Dictionary<string, object?>
        {
            ["place"] = AfterExternalBeforeCommitFaultName,
            ["fault"] = AfterExternalBeforeCommitFaultName,
            ["operation_id"] = operationId.ToString("D"),
            ["event_id"] = eventId.ToString("D"),
            ["external_status"] = externalStatus
        });

        var intercept = InProcessAfterExternalFaultIntercept;
        if (intercept != null)
        {
            intercept(options.InstanceId, operationId, eventId, externalStatus);
            return;
        }

        Environment.Exit(137);
        Environment.FailFast("Controlled fault: after_external_before_commit");
    }

    private static bool TryClaimFaultFlag(ServiceOptions options, string faultName)
    {
        if (!options.FaultsEnabled)
        {
            return false;
        }

        string dir = string.IsNullOrWhiteSpace(options.FaultsDirectory) ? "/faults" : options.FaultsDirectory;
        string flagPath = Path.Combine(dir, faultName);

        if (!File.Exists(flagPath))
        {
            return false;
        }

        string claimedPath = Path.Combine(dir, $".claimed_{faultName}_{Guid.NewGuid():N}");
        try
        {
            File.Move(flagPath, claimedPath);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            File.Delete(claimedPath);
        }
        catch
        {
        }

        return true;
    }
}
