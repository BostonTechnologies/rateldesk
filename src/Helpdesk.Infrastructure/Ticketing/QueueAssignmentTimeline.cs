using System.Text.Json;
using Helpdesk.Application.Timeline;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Persistence.Entities;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Ticketing;

internal static class QueueAssignmentTimeline
{
    public static async Task StageAsync(HelpdeskDbContext db, string ticketId, TicketQueueTransition? transition,
        string? previousAssignee, string? assignee, string actorId, DateTime occurredUtc, CancellationToken ct)
    {
        var userIds = new[] { actorId, previousAssignee, assignee };
        var names = await db.Users.AsNoTracking().Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.Name, ct);
        string StaffName(string? id) => id is null ? "Unassigned" : names.GetValueOrDefault(id, id);
        var individualChange = previousAssignee == assignee ? null
            : $"Assigned technician changed from {StaffName(previousAssignee)} to {StaffName(assignee)}.";
        var message = individualChange;
        if (transition is not null)
        {
            var groupIds = new[] { transition.PreviousSupportGroupId, transition.AssignedSupportGroupId };
            var groups = await db.SupportGroups.AsNoTracking().Where(group => groupIds.Contains(group.Id))
                .ToDictionaryAsync(group => group.Id, group => group.Name, ct);
            string GroupName(string? id) => id is null ? "Main Queue" : groups.GetValueOrDefault(id, "Unavailable support group");
            message = $"Support group changed from {GroupName(transition.PreviousSupportGroupId)} to {GroupName(transition.AssignedSupportGroupId)}.";
            if (individualChange is not null) message += $" {individualChange}";
            if (transition.Reason is { Length: > 0 } reason) message += $" Reason: {reason}";
        }

        var assignment = new TicketTimelineEvent
        {
            TicketId = ticketId, QueueTransitionId = transition?.Id, CreatedUtc = occurredUtc,
            EventType = transition is null ? TimelineEventType.TechnicianAssignment : TimelineEventType.SupportGroupAssignment,
            CreatedByUserId = actorId, CreatedByUserName = StaffName(actorId), MessageText = message
        };
        db.TicketTimelineEvents.Add(assignment);
        Publish(db, assignment, $"assignment-history:{assignment.Id}", occurredUtc);
        if (transition is null) return;

        var summary = new TicketTimelineEvent
        {
            TicketId = ticketId, QueueTransitionId = transition.Id, CreatedUtc = occurredUtc,
            EventType = TimelineEventType.SupportGroupAssignmentEmail, CreatedByUserId = "system", CreatedByUserName = "System"
        };
        SetSummary(summary, transition.NotificationResolutionCode, []);
        db.TicketTimelineEvents.Add(summary);
        Publish(db, summary, $"assignment-email:{transition.Id}:staged", occurredUtc);
    }

    // Serialize concurrent recipient completions at the summary row. Read the committed recipient
    // results after taking the lock, including this transaction's own updated delivery.
    public static async Task RefreshAsync(HelpdeskDbContext db, string transitionId, string publicationKey,
        DateTimeOffset now, CancellationToken ct)
    {
        var summaryQuery = db.TicketTimelineEvents.Where(row => row.QueueTransitionId == transitionId &&
            row.EventType == TimelineEventType.SupportGroupAssignmentEmail);
        if (await summaryQuery.ExecuteUpdateAsync(update => update.SetProperty(row => row.MessageText, row => row.MessageText), ct) == 0)
            return;
        var summary = await summaryQuery.AsTracking().SingleAsync(ct);
        var resolution = await db.TicketQueueTransitions.AsNoTracking().Where(row => row.Id == transitionId)
            .Select(row => row.NotificationResolutionCode).SingleAsync(ct);
        var deliveries = await db.SupportNotificationDeliveries.AsNoTracking().Where(row => row.QueueTransitionId == transitionId)
            .Select(row => new QueueRecipientOutcome(row.Status, row.FailureReason)).ToListAsync(ct);
        SetSummary(summary, resolution, deliveries);
        var previousUpdate = summary.LastRetryUtc ?? summary.CreatedUtc;
        summary.LastRetryUtc = now > previousUpdate ? now : previousUpdate.AddMilliseconds(1);
        Publish(db, summary, publicationKey, now);
    }

    private static void SetSummary(TicketTimelineEvent summary, string? resolution, IReadOnlyList<QueueRecipientOutcome> recipients)
    {
        var outcome = QueueAssignmentOutcome.From(resolution, recipients);
        summary.GroupEmailOutcome = outcome.Status;
        summary.MessageText = outcome.Message;
    }

    private static void Publish(HelpdeskDbContext db, TicketTimelineEvent item, string key, DateTimeOffset now) =>
        db.Set<MailboxOutboxEffect>().Add(new MailboxOutboxEffect
        {
            Kind = MailboxEffectKind.Timeline, EffectKey = key, Payload = JsonSerializer.Serialize(TicketTimelineProjection.ToDto(item)),
            AvailableUnixMilliseconds = now.ToUnixTimeMilliseconds()
        });
}

internal sealed record QueueRecipientOutcome(SupportNotificationDeliveryStatus Status, string? ReasonCode);

internal sealed record QueueAssignmentOutcome(SupportGroupEmailOutcome Status, string Message)
{
    public static QueueAssignmentOutcome From(string? resolution, IReadOnlyList<QueueRecipientOutcome> recipients)
    {
        if (recipients.Count == 0)
            return resolution switch
            {
                "MainQueue" => new(SupportGroupEmailOutcome.Suppressed, "No group email for Main Queue."),
                "DestinationUnavailable" or "InvalidCoverage" => new(SupportGroupEmailOutcome.Suppressed, "Skipped because the destination route is unavailable."),
                "StaleAssignment" => new(SupportGroupEmailOutcome.Suppressed, "Skipped because the ticket was moved again."),
                "ConfigurationChanged" => new(SupportGroupEmailOutcome.Suppressed, "Skipped because notification settings changed after this assignment."),
                "GroupDisabled" or "GroupNotificationsDisabled" or "RuleDisabled" => new(SupportGroupEmailOutcome.Disabled, "Skipped because group assignment email is disabled."),
                "MissingRule" => new(SupportGroupEmailOutcome.Disabled, "No group assignment email rule is configured."),
                "NoEligibleRecipients" => new(SupportGroupEmailOutcome.NoEligibleRecipients, "No eligible recipients."),
                "AssignmentProcessingFailed" => new(SupportGroupEmailOutcome.Failed, "Assignment notification processing failed."),
                "Historical" => new(SupportGroupEmailOutcome.Historical, "No delivery outcome was recorded for this historical assignment."),
                _ => new(SupportGroupEmailOutcome.Pending, "Waiting for assignment notification processing.")
            };

        var accepted = recipients.Count(row => row.Status == SupportNotificationDeliveryStatus.Sent);
        var pending = recipients.Count(row => row.Status == SupportNotificationDeliveryStatus.Pending);
        var suppressed = recipients.Count(row => row.Status == SupportNotificationDeliveryStatus.Skipped);
        var count = recipients.Count;
        if (pending > 0) return new(SupportGroupEmailOutcome.Pending, $"Queued for {pending} of {count} recipients. Provider accepted {accepted} so far.");
        if (accepted == count) return new(SupportGroupEmailOutcome.Accepted, $"Accepted by mail provider for {accepted} of {count} eligible recipients.");
        if (recipients.Any(row => row.ReasonCode is "SubmissionOutcomeUnknown" or "DispatchOutcomeUnknown" or "SmtpPartialRecipientAcceptance"))
            return new(SupportGroupEmailOutcome.NeedsReview, $"Submission outcome needs review. Provider accepted {accepted} of {count} recipients.");
        if (accepted > 0) return new(SupportGroupEmailOutcome.Partial, $"Partially accepted by mail provider for {accepted} of {count} recipients.");
        if (suppressed == count) return new(SupportGroupEmailOutcome.Suppressed, $"Email suppressed for {suppressed} recipients. Check recipient eligibility and mailbox loop protection.");
        if (recipients.Any(row => row.ReasonCode == "MissingAssignmentTemplate"))
            return new(SupportGroupEmailOutcome.Failed, "Email failed because the group assignment template is missing.");
        return new(SupportGroupEmailOutcome.Failed, $"No recipients were accepted by the mail provider. Review the {count} delivery outcomes.");
    }
}
