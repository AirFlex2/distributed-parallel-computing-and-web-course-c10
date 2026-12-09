using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnrollmentService;

// ============================================================================
// МОДЕЛІ ДЛЯ WEB ЛР5 (О5.1–О5.4) ТА WEB ЛР6 / РПО ЛР5–ЛР6
// Назви полів узгоджено з openapi.example.yaml викладача.
// ============================================================================

public sealed record WsTicketResponseDto(
    [property: JsonPropertyName("ticket")] string Ticket,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt
);

public sealed record NotificationDto(
    [property: JsonPropertyName("position")] long Position,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt
);

public sealed record NotificationFeedResponseDto(
    [property: JsonPropertyName("items")] IReadOnlyList<NotificationDto> Items
);

public sealed record NotificationHeadResponseDto(
    [property: JsonPropertyName("position")] long Position
);

public sealed class CreateSecondChoiceRequestDto
{
    [JsonPropertyName("primary_group_id")]
    public string? PrimaryGroupId { get; set; }

    [JsonPropertyName("second_choice_group_id")]
    public string? SecondChoiceGroupId { get; set; }

    [JsonPropertyName("primary_enrollment_id")]
    public string? PrimaryEnrollmentId { get; set; }
}

public sealed record SecondChoiceIntentResponseDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("request_id")] string RequestId,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("primary_group_id")] string PrimaryGroupId,
    [property: JsonPropertyName("primary_discipline_id")] string PrimaryDisciplineId,
    [property: JsonPropertyName("primary_enrollment_id")] string? PrimaryEnrollmentId,
    [property: JsonPropertyName("primary_failure_code")] string? PrimaryFailureCode,
    [property: JsonPropertyName("second_choice_group_id")] string SecondChoiceGroupId,
    [property: JsonPropertyName("second_discipline_id")] string SecondDisciplineId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("assigned_enrollment_id")] string? AssignedEnrollmentId,
    [property: JsonPropertyName("assigned_by_owner")] string? AssignedByOwner,
    [property: JsonPropertyName("assigned_generation")] long? AssignedGeneration,
    [property: JsonPropertyName("rejection_reason")] string? RejectionReason,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("instance_id")] string InstanceId
);

public sealed record SecondChoiceListResponseDto(
    [property: JsonPropertyName("items")] IReadOnlyList<SecondChoiceIntentResponseDto> Items
);

public sealed record FeatureFlagsDto(
    [property: JsonPropertyName("second_choice_enabled")] bool SecondChoiceEnabled,
    [property: JsonPropertyName("instance_id")] string InstanceId
);
