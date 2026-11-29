using System.Security.Claims;
using Helpdesk.Application.Services.SupportNotifications;
using Helpdesk.Infrastructure.Email;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.DTOs.SupportNotifications;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.API.Endpoints.SupportNotifications;

internal static class GroupAssignmentDiagnostics
{
    public static async Task<IResult> PreviewAsync(HttpContext context, string organizationId, string? supportGroupId,
        TicketType? ticketType, string? ticketId, CancellationToken ct)
    {
        var services = context.RequestServices;
        var access = await services.GetRequiredService<ICurrentUserAccessService>().ResolveAsync(context.User, ct);
        if (!access.IsHelpdeskAdmin) return Results.Forbid();
        var db = services.GetRequiredService<HelpdeskDbContext>();
        Ticket? ticket;
        if (ticketId is not null)
        {
            ticket = await db.Tickets.AsNoTracking().SingleOrDefaultAsync(row => row.Id == ticketId && row.OrganizationId == organizationId, ct);
            if (ticket is not (Incident or Request or Change) || !TicketAccessPolicy.CanReadStaffContent(access, ticket))
                return Results.NotFound();
            if ((supportGroupId is not null && supportGroupId != ticket.AssignedSupportGroupId) ||
                (ticketType is not null && ticketType != TicketAccessPolicy.Module(ticket)))
                return Results.BadRequest("Choose the ticket's current support group and module.");
        }
        else
        {
            ticket = ticketType switch
            {
                TicketType.Incident => new Incident(),
                TicketType.Request => new Request(),
                TicketType.Change => new Change(),
                _ => null
            };
            if (ticket is not null)
            {
                ticket.OrganizationId = organizationId;
                ticket.AssignedSupportGroupId = supportGroupId;
            }
        }

        var preview = new SupportNotificationRecipientPreviewDto
        {
            CustomerOrganizationId = organizationId, EventType = SupportNotificationEventType.TicketAssignedToSupportGroup,
            Channel = SupportNotificationChannel.Email, SupportGroupId = ticket?.AssignedSupportGroupId ?? supportGroupId,
            TicketType = ticket is null ? ticketType : TicketAccessPolicy.Module(ticket)
        };
        if (ticket is null || (ticketId is null && string.IsNullOrWhiteSpace(supportGroupId)))
        {
            preview.ReasonCode = "SelectGroupAndModule";
            return Results.Ok(preview);
        }

        var resolution = await services.GetRequiredService<QueueNotificationEligibility>().ResolveAsync(ticket, ct);
        preview.Recipients = resolution.Recipients.Select(ToDto).ToList();
        preview.Exclusions = resolution.Exclusions.Select(item => new SupportNotificationExclusionDto(
            item.UserId, item.UserName, item.ReasonCode)).ToList();
        preview.ReasonCode = resolution.ReasonCode;
        var configurationIssues = new List<string>();
        if (!await db.EmailTemplates.AnyAsync(template => template.Name == SupportNotificationService.TicketAssignedToSupportGroupTemplate, ct))
            configurationIssues.Add("MissingAssignmentTemplate");
        var sender = await services.GetRequiredService<MailboxSenderResolver>().ResolveAsync(ticketId, organizationId, ct);
        if (sender.ErrorCode is { } error) configurationIssues.Add(error);
        preview.ConfigurationIssues = configurationIssues.ToArray();
        return Results.Ok(preview);
    }

    public static async Task<IResult> RecentAsync(HelpdeskDbContext db, ClaimsPrincipal actor, ICurrentUserAccessService accessService,
        string? customerOrganizationId, string? supportGroupId, int? take, CancellationToken ct)
    {
        var access = await accessService.ResolveAsync(actor, ct);
        if (!access.IsHelpdeskAdmin) return Results.Forbid();
        var query = from transition in db.TicketQueueTransitions.AsNoTracking()
                    join ticket in db.Tickets.AsNoTracking() on transition.TicketId equals ticket.Id
                    where ticket.OrganizationId == transition.OrganizationId &&
                        (customerOrganizationId == null || transition.OrganizationId == customerOrganizationId) &&
                        (supportGroupId == null || transition.AssignedSupportGroupId == supportGroupId)
                    orderby transition.OccurredUtc descending, transition.Id descending
                    select new { Transition = transition, ticket.TrackingId };
        var attempts = await query.Take(Math.Clamp(take ?? 25, 1, 50)).ToArrayAsync(ct);
        var transitionIds = attempts.Select(row => row.Transition.Id).ToArray();
        var groupIds = attempts.Select(row => row.Transition.AssignedSupportGroupId).OfType<string>().Distinct().ToArray();
        var effectKeys = transitionIds.Select(id => $"queue-assignment:{id}").ToArray();
        var effects = await db.Set<MailboxOutboxEffect>().AsNoTracking()
            .Where(row => row.Kind == MailboxEffectKind.SupportGroupAssignment && effectKeys.Contains(row.EffectKey))
            .ToDictionaryAsync(row => row.EffectKey, ct);
        var summaries = await db.TicketTimelineEvents.AsNoTracking().Where(row => row.QueueTransitionId != null &&
                transitionIds.Contains(row.QueueTransitionId) && row.EventType == TimelineEventType.SupportGroupAssignmentEmail)
            .ToDictionaryAsync(row => row.QueueTransitionId!, ct);
        var groups = await db.SupportGroups.AsNoTracking().Where(group => groupIds.Contains(group.Id))
            .ToDictionaryAsync(group => group.Id, group => group.Name, ct);
        var deliveries = (await db.SupportNotificationDeliveries.AsNoTracking().Where(delivery => delivery.QueueTransitionId != null &&
            transitionIds.Contains(delivery.QueueTransitionId)).OrderBy(delivery => delivery.Id).ToListAsync(ct))
            .ToLookup(delivery => delivery.QueueTransitionId!);

        return Results.Ok(attempts.Select(item =>
        {
            var transition = item.Transition;
            var effect = effects.GetValueOrDefault($"queue-assignment:{transition.Id}");
            var summary = summaries.GetValueOrDefault(transition.Id);
            var destination = transition.AssignedSupportGroupId is { } groupId ? groups.GetValueOrDefault(groupId) : "Main Queue";
            return new GroupAssignmentAttemptDto(transition.Id, transition.OrganizationId, transition.TicketId,
                item.TrackingId, transition.TicketType, transition.AssignedSupportGroupId, destination, transition.OccurredUtc,
                effect?.State.ToString(), effect?.Attempts ?? 0, transition.NotificationResolutionCode ?? effect?.LastErrorCode,
                summary?.GroupEmailOutcome ?? SupportGroupEmailOutcome.Pending, summary?.MessageText,
                deliveries[transition.Id].Select(delivery => new GroupAssignmentRecipientOutcomeDto(delivery.RecipientEmail,
                    delivery.Status, delivery.AttemptedUtc, SafeCode(delivery.FailureReason))).ToArray());
        }).ToArray());
    }

    public static SupportNotificationRecipientDto ToDto(SupportNotificationRecipient recipient) => new()
    {
        UserId = recipient.UserId, UserName = recipient.UserName, Email = recipient.Email,
        SupportGroupId = recipient.SupportGroupId, SupportGroupName = recipient.SupportGroupName
    };

    private static string? SafeCode(string? reason) => reason is null or "" ? null
        : reason.Length <= 64 && reason.All(char.IsAsciiLetterOrDigit) ? reason : "DeliveryDetailsUnavailable";
}
