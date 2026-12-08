using System.Text.Json.Serialization;

namespace EnrollmentService;

public sealed class CreateEnrollmentRequestDto
{
    [JsonPropertyName("student_id")]
    public string? StudentId { get; set; }

    [JsonPropertyName("group_id")]
    public string? GroupId { get; set; }

    [JsonPropertyName("request_id")]
    public Guid? RequestId { get; set; }

    [JsonPropertyName("enrollment_id")]
    public Guid? EnrollmentId { get; set; }
}

public sealed record EnrollmentAcceptedResponseDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("group_id")] string GroupId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt
)
{
    [JsonPropertyName("state")]
    public string State => Status;
}

public sealed record EnrollmentStatusResponseDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("group_id")] string GroupId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("rejection_reason")] string? RejectionReason,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("started_at")] DateTimeOffset? StartedAt,
    [property: JsonPropertyName("finished_at")] DateTimeOffset? FinishedAt,
    [property: JsonPropertyName("first_read_at")] DateTimeOffset? FirstReadAt,
    [property: JsonPropertyName("queue_wait_ms")] double? QueueWaitMs,
    [property: JsonPropertyName("processing_time_ms")] double? ProcessingTimeMs,
    [property: JsonPropertyName("delivery_wait_ms")] double? DeliveryWaitMs,
    [property: JsonPropertyName("assigned_group_id")] string? AssignedGroupId = null,
    [property: JsonPropertyName("recorded_in_roster")] bool RecordedInRoster = false
)
{
    [JsonPropertyName("state")]
    public string State => Status;

    [JsonPropertyName("reason")]
    public string? Reason => RejectionReason;
}

public sealed record GroupSeatsResponseDto(
    [property: JsonPropertyName("group_id")] string GroupId,
    [property: JsonPropertyName("discipline_title")] string DisciplineTitle,
    [property: JsonPropertyName("seats")] int Seats,
    [property: JsonPropertyName("taken")] int Taken,
    [property: JsonPropertyName("free_seats")] int FreeSeats,
    [property: JsonPropertyName("invariant_holds")] bool InvariantHolds,
    [property: JsonPropertyName("roster_count")] int RosterCount = 0
)
{
    [JsonPropertyName("capacity")]
    public int Capacity => Seats;

    [JsonPropertyName("used")]
    public int Used => Taken;
}

public sealed record DecanateRosterEntryDto(
    [property: JsonPropertyName("request_id")] Guid RequestId,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("group_id")] string GroupId,
    [property: JsonPropertyName("discipline_id")] string DisciplineId,
    [property: JsonPropertyName("discipline_title")] string DisciplineTitle,
    [property: JsonPropertyName("ects")] decimal Ects,
    [property: JsonPropertyName("enrollment_id")] string? EnrollmentId,
    [property: JsonPropertyName("assignment_type")] string AssignmentType,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt
);

public sealed class QueuedRequestItem
{
    public required Guid Id { get; init; }
    public required string StudentId { get; init; }
    public required string GroupId { get; init; }
    public Guid? EnrollmentId { get; init; }
    public Guid? RequestedEnrollmentId { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? RequestPayloadHash { get; init; }
    public long EnqueueTimestamp;
    public long StartProcessingTimestamp;
    public long FinishProcessingTimestamp;
    public long FirstReadTimestamp;
    public int DeliverySampleRecorded;
    public bool IsRecoveredFromDb { get; init; }
    public double RecoveredQueueWaitMs;
}

// РПО ЛР2 (О2.1–О2.4): Запит і відповідь чисельного інтегрування функції інтенсивності потоку заявок C10 POST /v1/compute
public sealed class ComputeRequestDto
{
    [JsonPropertyName("a")]
    public double? A { get; set; }

    [JsonPropertyName("b")]
    public double? B { get; set; }

    [JsonPropertyName("n")]
    public long? N { get; set; }

    [JsonPropertyName("workers")]
    public int? Workers { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("order")]
    public string? Order { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("kernel")]
    public string? Kernel { get; set; }

    [JsonPropertyName("model_a")]
    public double? ModelA { get; set; }

    [JsonPropertyName("model_b")]
    public double? ModelB { get; set; }

    [JsonPropertyName("model_tau")]
    public double? ModelTau { get; set; }

    [JsonPropertyName("model_t")]
    public double? ModelT { get; set; }
}

public sealed record ComputeResultDetailsDto(
    [property: JsonPropertyName("value")] double Value,
    [property: JsonPropertyName("reference")] double Reference,
    [property: JsonPropertyName("abs_error")] double AbsError,
    [property: JsonPropertyName("error")] double Error,
    [property: JsonPropertyName("rel_error")] double RelError,
    [property: JsonPropertyName("wall_s")] double WallS,
    [property: JsonPropertyName("duration_ms")] double DurationMs,
    [property: JsonPropertyName("workers")] int Workers,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("n")] long N,
    [property: JsonPropertyName("order")] string Order,
    [property: JsonPropertyName("mode")] string Mode
);

public sealed record ComputeResponseDto(
    [property: JsonPropertyName("value")] double Value,
    [property: JsonPropertyName("reference")] double Reference,
    [property: JsonPropertyName("abs_error")] double AbsError,
    [property: JsonPropertyName("error")] double Error,
    [property: JsonPropertyName("rel_error")] double RelError,
    [property: JsonPropertyName("wall_s")] double WallS,
    [property: JsonPropertyName("duration_ms")] double DurationMs,
    [property: JsonPropertyName("workers")] int Workers,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("n")] long N,
    [property: JsonPropertyName("order")] string Order,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("a")] double A,
    [property: JsonPropertyName("b")] double B,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("instance_id")] string InstanceId,
    [property: JsonPropertyName("result")] ComputeResultDetailsDto Result
);

// РПО ЛР4 (О4.2–О4.5): Пакетний звіт Apache Spark про заповненість дисциплін та факультетів
public sealed class SparkReportRefreshRequestDto
{
    [JsonPropertyName("dataset")]
    public string? Dataset { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("partitions")]
    public int? Partitions { get; set; }

    [JsonPropertyName("salt_buckets")]
    public int? SaltBuckets { get; set; }
}

public sealed record SparkReportRowDto(
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("entity_id")] string EntityId,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("faculty_id")] string FacultyId,
    [property: JsonPropertyName("faculty_name")] string FacultyName,
    [property: JsonPropertyName("enrolled_count")] long EnrolledCount,
    [property: JsonPropertyName("capacity")] long Capacity,
    [property: JsonPropertyName("available_seats")] long AvailableSeats,
    [property: JsonPropertyName("occupancy_ratio")] double OccupancyRatio,
    [property: JsonPropertyName("occupancy_percent")] double OccupancyPercent
);

public sealed record SparkReportJobDto(
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("spark_job_id")] string? SparkJobId,
    [property: JsonPropertyName("dataset")] string Dataset,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("partitions")] int Partitions,
    [property: JsonPropertyName("salt_buckets")] int SaltBuckets,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("finished_at")] DateTimeOffset? FinishedAt,
    [property: JsonPropertyName("duration_ms")] double? DurationMs,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("plan")] string? Plan,
    [property: JsonPropertyName("stage_metrics")] System.Text.Json.JsonElement? StageMetrics
);

public sealed record SparkReportResponseDto(
    [property: JsonPropertyName("job")] SparkReportJobDto Job,
    [property: JsonPropertyName("rows")] IReadOnlyList<SparkReportRowDto> Rows,
    [property: JsonPropertyName("by_discipline")] IReadOnlyList<System.Text.Json.JsonElement> ByDiscipline,
    [property: JsonPropertyName("by_faculty")] IReadOnlyList<System.Text.Json.JsonElement> ByFaculty
);
