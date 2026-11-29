using Helpdesk.Application.Services.Email;
using Helpdesk.Application.Services.SupportNotifications;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Ticketing;

public sealed class TicketQueueNotificationProcessor(HelpdeskDbContext db, ICurrentUserAccessService accessService,
    ISupportNotificationService notifications, QueueNotificationEligibility eligibility)
{
    public async Task DispatchAssignmentAsync(string transitionId, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct) : null;
        var transition = await db.TicketQueueTransitions.AsTracking().SingleOrDefaultAsync(row => row.Id == transitionId, ct);
        if (transition is null || transition.NotificationResolutionCode is not null) return;

        var ticket = await LoadTicketAsync(transition.TicketId, ct);
        if (ticket is null || !await QueueNotificationEligibility.IsCurrentAsync(db, ticket, transition, ct))
        {
            transition.NotificationResolutionCode = "StaleAssignment";
        }
        else
        {
            var result = await eligibility.ResolveAsync(ticket, ct, assignmentUtc: transition.OccurredUtc);
            if (result.Recipients.Count > 0)
                await notifications.NotifyTicketAssignedToSupportGroupAsync(ticket, transition.Id, result.Recipients, ct);
            transition.NotificationResolutionCode = result.ReasonCode ?? "Queued";
        }

        await db.SaveChangesAsync(ct);
        await QueueAssignmentTimeline.RefreshAsync(db, transitionId, $"assignment-email:{transitionId}:resolved", DateTimeOffset.UtcNow, ct);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    public async Task<IngressEmailEffect?> AuthorizeDeliveryAsync(IngressEmailEffect email, CancellationToken ct)
    {
        if (email.TicketId == null) return email;
        var ticket = await LoadTicketAsync(email.TicketId, ct);
        var supportDelivery = email.SupportDeliveryId == null ? null : await db.SupportNotificationDeliveries.AsNoTracking()
            .SingleOrDefaultAsync(delivery => delivery.Id == email.SupportDeliveryId, ct);
        if (email.SupportDeliveryId != null && supportDelivery == null) return null;
        if (ticket == null) return supportDelivery?.QueueTransitionId == null ? email : null;
        if (ticket is RequestTask task)
        {
            ticket = await LoadTicketAsync(task.RequestId, ct);
            if (ticket is not Request || ticket.OrganizationId != task.OrganizationId) return null;
        }
        if (supportDelivery?.EventType == SupportNotificationEventType.TicketAssignedToSupportGroup)
            return email.Recipients is [var recipient] && email.Cc is null or [] && email.Bcc is [] &&
                string.Equals(recipient, supportDelivery.RecipientEmail, StringComparison.OrdinalIgnoreCase) &&
                await eligibility.CanDeliverAsync(ticket, supportDelivery, ct) ? email : null;
        if (supportDelivery?.EventType == SupportNotificationEventType.TicketAssigned &&
            ticket.AssignedSupportGroupId != null && ticket.AssignedToId != supportDelivery.RecipientUserId)
            return null;
        if (supportDelivery?.EventType == SupportNotificationEventType.TicketCreatedUnassigned &&
            ticket.AssignedSupportGroupId != null)
            return null;

        return await FilterRecipientsAsync(ticket, email, supportDelivery != null, ct);
    }

    private async Task<IngressEmailEffect?> FilterRecipientsAsync(
        Ticket ticket, IngressEmailEffect email, bool supportNotification, CancellationToken ct)
    {
        var addresses = email.Recipients.Concat(email.Cc ?? []).Concat(email.Bcc)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim().ToLowerInvariant()).Distinct().ToArray();
        var workforce = await db.Users.AsNoTracking().Where(user => addresses.Contains(user.Email.ToLower()))
            .Select(user => new { user.Id, user.Email, user.IsDeleted }).ToArrayAsync(ct);
        if (workforce.Length == 0) return email;

        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in workforce)
        {
            // Requester email is independently authorized by the current customer
            // registration. Support notification recipients always require workforce access.
            if (!supportNotification && ticket.CustomerId != null && await db.Customers.AnyAsync(customer =>
                customer.Id == ticket.CustomerId && customer.OrganizationId == ticket.OrganizationId && customer.IsEnabled &&
                customer.Email.ToLower() == person.Email.ToLower(), ct))
                continue;

            var access = person.IsDeleted ? null : await AssigneeQueries.ResolveAccountAccessAsync(db, accessService, person.Id, ct);
            var restricted = access?.HasRestrictedWorkforceAccess == true ||
                await db.TicketWorkforceRestrictions.AnyAsync(row => row.UserId == person.Id, ct);
            if ((restricted || ticket.AssignedSupportGroupId != null) && (access == null || !TicketAccessPolicy.CanReadStaffContent(access, ticket)))
                denied.Add(person.Email.Trim());
        }
        if (denied.Count == 0) return email;

        var recipients = email.Recipients.Where(address => !denied.Contains(address.Trim())).ToArray();
        if (recipients.Length == 0) return null;
        return email with
        {
            Recipients = recipients,
            Cc = (email.Cc ?? []).Where(address => !denied.Contains(address.Trim())).ToArray(),
            Bcc = email.Bcc.Where(address => !denied.Contains(address.Trim())).ToArray()
        };
    }

    private Task<Ticket?> LoadTicketAsync(string id, CancellationToken ct) =>
        db.Tickets.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);

}
