using System.Net.Mail;
using Helpdesk.Application.Services.SupportNotifications;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Persistence.Entities;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Ticketing;

public sealed class QueueNotificationEligibility(HelpdeskDbContext db, ICurrentUserAccessService accessService)
{
    public async Task<bool> CanDeliverAsync(SupportNotificationDelivery delivery, CancellationToken ct)
    {
        var ticket = await db.Tickets.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(row => row.Id == delivery.TicketId, ct);
        return ticket is not null && await CanDeliverAsync(ticket, delivery, ct);
    }

    public async Task<bool> CanDeliverAsync(Ticket ticket, SupportNotificationDelivery delivery, CancellationToken ct)
    {
        if (delivery.QueueTransitionId is null || delivery.RecipientUserId is null || ticket.AssignedSupportGroupId is null ||
            ticket.OrganizationId is null || delivery.TicketId != ticket.Id)
            return false;
        var transition = await db.TicketQueueTransitions.AsNoTracking().SingleOrDefaultAsync(row => row.Id == delivery.QueueTransitionId, ct);
        if (transition is null || transition.NotificationResolutionCode == "Historical" ||
            !await IsCurrentAsync(db, ticket, transition, ct)) return false;
        var current = await ResolveAsync(ticket, ct, delivery.RecipientUserId, transition.OccurredUtc);
        return current.Recipients.Any(recipient => string.Equals(recipient.Email, delivery.RecipientEmail.Trim(),
            StringComparison.OrdinalIgnoreCase));
    }

    internal static async Task<bool> IsCurrentAsync(HelpdeskDbContext db, Ticket ticket, TicketQueueTransition transition, CancellationToken ct) =>
        ticket.Id == transition.TicketId && ticket.OrganizationId == transition.OrganizationId &&
        ticket.AssignedSupportGroupId == transition.AssignedSupportGroupId && TicketAccessPolicy.Module(ticket) == transition.TicketType &&
        !await db.TicketQueueTransitions.AnyAsync(row => row.TicketId == ticket.Id && row.AssignmentVersion > transition.AssignmentVersion, ct);

    public async Task<QueueNotificationEligibilityResult> ResolveAsync(Ticket ticket, CancellationToken ct,
        string? recipientId = null, DateTime? assignmentUtc = null)
    {
        if (ticket.AssignedSupportGroupId is not { } groupId || ticket.OrganizationId is not { } organizationId)
            return new("MainQueue", [], []);
        var group = await db.SupportGroups.AsNoTracking().SingleOrDefaultAsync(item => item.Id == groupId, ct);
        if (group is null) return new("DestinationUnavailable", [], []);
        if (!group.IsEnabled) return new("GroupDisabled", [], []);
        if (!await TicketQueueAssignment.Destinations(db, organizationId).AnyAsync(item => item.Id == groupId, ct))
            return new("InvalidCoverage", [], []);
        if (group.NotifyMembersOnAssignment == false) return new("GroupNotificationsDisabled", [], []);
        var rule = await AssignmentNotificationRules.Rules(db).AsNoTracking().SingleOrDefaultAsync(item =>
            item.CustomerOrganizationId == organizationId && item.RecipientId == groupId && !item.IsAssignmentRuleDeleted, ct);
        if (rule is null) return new("MissingRule", [], []);
        if (!rule.IsEnabled) return new("RuleDisabled", [], []);
        if (assignmentUtc is { } assigned && (rule.UpdatedUtc ?? rule.CreatedUtc).UtcDateTime > assigned)
            return new("ConfigurationChanged", [], []);

        var members = await (from member in db.SupportGroupMembers.AsNoTracking()
            join person in db.Users.AsNoTracking() on member.UserId equals person.Id into users
            from user in users.DefaultIfEmpty()
            where member.SupportGroupId == groupId && (recipientId == null || member.UserId == recipientId)
            orderby member.UserId
            select new
            {
                member.UserId, MemberEnabled = member.IsEnabled,
                Name = user == null ? null : user.Name, Address = user == null ? null : user.Email,
                AccountActive = user != null && !user.IsDeleted,
                OptedOut = db.UserSupportNotificationPreferences.Any(preference => preference.UserId == member.UserId &&
                    preference.EventType == SupportNotificationEventType.TicketAssignedToSupportGroup &&
                    preference.Channel == SupportNotificationChannel.Email && !preference.IsEnabled)
            }).ToArrayAsync(ct);

        var recipients = new List<SupportNotificationRecipient>();
        var exclusions = new List<QueueNotificationExclusion>();
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            var address = member.Address?.Trim();
            var reason = !member.MemberEnabled ? "MembershipDisabled"
                : !member.AccountActive ? "AccountUnavailable"
                : member.OptedOut ? "EmailOptedOut"
                : !IsEmailAddress(address) ? "InvalidEmail"
                : await AccountExclusionAsync(ticket, member.UserId, ct);
            if (reason is null && !addresses.Add(address!)) reason = "DuplicateEmail";
            if (reason is not null)
                exclusions.Add(new(member.UserId, member.Name, reason));
            else
                recipients.Add(new(member.UserId, member.Name ?? member.UserId, address!, groupId, group.Name));
        }
        return new(recipients.Count == 0 ? "NoEligibleRecipients" : null, recipients, exclusions);
    }

    private async Task<string?> AccountExclusionAsync(Ticket ticket, string userId, CancellationToken ct)
    {
        var access = await AssigneeQueries.ResolveAccountAccessAsync(db, accessService, userId, ct);
        if (access is not { IsAuthenticated: true } || access.DomainUserId != userId) return "AccountUnavailable";
        return TicketAccessPolicy.CanReadStaffContent(access, ticket) ? null : "MissingTicketReadPermission";
    }

    private static bool IsEmailAddress(string? address) => address is { Length: > 0 and <= 320 } &&
        MailAddress.TryCreate(address, out var parsed) && string.Equals(address, parsed.Address, StringComparison.OrdinalIgnoreCase) &&
        !address.Any(char.IsControl);
}

public sealed record QueueNotificationEligibilityResult(string? ReasonCode, IReadOnlyList<SupportNotificationRecipient> Recipients,
    IReadOnlyList<QueueNotificationExclusion> Exclusions);

public sealed record QueueNotificationExclusion(string UserId, string? UserName, string ReasonCode);
