using Helpdesk.Shared.Enums;

namespace Helpdesk.Shared.DTOs.SupportNotifications;

public class SupportNotificationRecipientDto
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? SupportGroupId { get; set; }
    public string? SupportGroupName { get; set; }
}

public class SupportNotificationRecipientPreviewDto
{
    public string CustomerOrganizationId { get; set; } = string.Empty;
    public SupportNotificationEventType EventType { get; set; }
    public SupportNotificationChannel Channel { get; set; }
    public List<SupportNotificationRecipientDto> Recipients { get; set; } = new();
    public string? SupportGroupId { get; set; }
    public TicketType? TicketType { get; set; }
    public string? ReasonCode { get; set; }
    public string[] ConfigurationIssues { get; set; } = [];
    public List<SupportNotificationExclusionDto> Exclusions { get; set; } = [];
}

public sealed record SupportNotificationExclusionDto(string UserId, string? UserName, string ReasonCode);

public sealed record GroupAssignmentAttemptDto(string TransitionId, string CustomerOrganizationId, string TicketId,
    string? TrackingId, TicketType TicketType, string? SupportGroupId, string? SupportGroupName, DateTime OccurredUtc,
    string? ProcessingState, int ProcessingAttempts, string? ReasonCode, SupportGroupEmailOutcome Outcome, string? Summary,
    GroupAssignmentRecipientOutcomeDto[] Recipients);

public sealed record GroupAssignmentRecipientOutcomeDto(
    string Email, SupportNotificationDeliveryStatus Status, DateTimeOffset? AttemptedUtc, string? ReasonCode);
