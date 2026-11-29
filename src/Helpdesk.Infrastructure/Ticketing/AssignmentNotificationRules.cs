using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Ticketing;

public static class AssignmentNotificationRules
{
    public static IQueryable<SupportNotificationSubscription> Rules(HelpdeskDbContext db) =>
        db.SupportNotificationSubscriptions.Where(row => row.EventType == SupportNotificationEventType.TicketAssignedToSupportGroup &&
            row.RecipientType == SupportNotificationRecipientType.SupportGroup && row.Channel == SupportNotificationChannel.Email);

    public static IQueryable<SupportNotificationSubscription> EffectiveRules(HelpdeskDbContext db) =>
        from rule in Rules(db)
        join route in TicketQueueAssignment.Routes(db) on
            new { OrganizationId = rule.CustomerOrganizationId, GroupId = rule.RecipientId } equals
            new { route.OrganizationId, GroupId = route.Group.Id }
        where rule.IsEnabled && !rule.IsAssignmentRuleDeleted && route.Group.NotifyMembersOnAssignment != false
        select rule;

    public static Task<bool> HasConfiguredRouteAsync(
        HelpdeskDbContext db, string groupId, string organizationId, CancellationToken ct) =>
        TicketQueueAssignment.ConfiguredRoutes(db)
            .AnyAsync(route => route.Group.Id == groupId && route.OrganizationId == organizationId, ct);

    public static SupportNotificationSubscription NewRule(string groupId, string organizationId, bool enabled) => new()
    {
        CustomerOrganizationId = organizationId,
        RecipientId = groupId,
        EventType = SupportNotificationEventType.TicketAssignedToSupportGroup,
        RecipientType = SupportNotificationRecipientType.SupportGroup,
        Channel = SupportNotificationChannel.Email,
        IsEnabled = enabled
    };

    public static async Task SetGroupPolicyAsync(HelpdeskDbContext db, SupportGroup group, bool enabled, CancellationToken ct)
    {
        var policyChanged = group.NotifyMembersOnAssignment != enabled;
        var now = DateTimeOffset.UtcNow;
        group.NotifyMembersOnAssignment = enabled;
        var rules = await Rules(db).Where(row => row.RecipientId == group.Id)
            .ToDictionaryAsync(row => row.CustomerOrganizationId, ct);
        if (policyChanged)
            foreach (var rule in rules.Values) rule.UpdatedUtc = now;
        var organizations = await TicketQueueAssignment.ConfiguredRoutes(db).Where(route => route.Group.Id == group.Id)
            .Select(route => route.OrganizationId).ToListAsync(ct);
        foreach (var organizationId in organizations)
        {
            if (!rules.TryGetValue(organizationId, out var rule))
            {
                db.SupportNotificationSubscriptions.Add(NewRule(group.Id, organizationId, enabled));
                continue;
            }

            if (rule.IsAssignmentOverride) continue;
            if (rule.IsEnabled == enabled && (!enabled || !rule.IsAssignmentRuleDeleted)) continue;
            rule.IsEnabled = enabled;
            if (enabled) rule.IsAssignmentRuleDeleted = false;
            rule.UpdatedUtc = now;
        }
    }

    // Coverage callers save their change in the same fenced transaction before reconciling the route.
    public static async Task EnsureCoveredRuleAsync(HelpdeskDbContext db, string groupId, string customerId, CancellationToken ct)
    {
        if (await TicketQueueAssignment.ConfiguredRoutes(db).AnyAsync(route => route.Group.Id == groupId &&
                route.OrganizationId == customerId && route.Group.NotifyMembersOnAssignment == true, ct) &&
            !await Rules(db).AnyAsync(row => row.RecipientId == groupId && row.CustomerOrganizationId == customerId, ct))
            db.SupportNotificationSubscriptions.Add(NewRule(groupId, customerId, true));
    }
}
