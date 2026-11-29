using System.Security.Claims;
using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.Auth;
using Helpdesk.Shared.DTOs.SupportNotifications;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.API.Endpoints.SupportNotifications;

public static class SupportNotificationSubscriptionEndpoints
{
    public static void MapSupportNotificationSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/support/notification-subscriptions")
            .WithTags("Support Notification Subscriptions")
            .RequireAuthorization()
            .WithMetadata(new QueueAwareEndpoint())
            .AddEndpointFilter(SupportGroupEndpoints.FenceMutationAsync);

        group.MapGet("/", async (HelpdeskDbContext db, ClaimsPrincipal actor, ICurrentUserAccessService accessService,
            string? customerOrganizationId, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!SupportGroupEndpoints.CanManageGroups(access, actor)) return Results.Forbid();
            var rules = ManagedRules(db, access).Where(rule => !rule.IsAssignmentRuleDeleted);
            if (!string.IsNullOrWhiteSpace(customerOrganizationId))
            {
                var organizationId = customerOrganizationId.Trim().ToLowerInvariant();
                rules = rules.Where(rule => rule.CustomerOrganizationId.ToLower() == organizationId);
            }
            var items = await Project(db, rules).OrderBy(rule => rule.CustomerOrganizationId)
                .ThenBy(rule => rule.EventType).ThenBy(rule => rule.Id).ToListAsync(ct);
            return Results.Ok(items);
        });

        group.MapPost("/", async (CreateSupportNotificationSubscriptionDto dto, HelpdeskDbContext db,
            ClaimsPrincipal actor, ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!SupportGroupEndpoints.CanManageGroups(access, actor) || (!access.IsHelpdeskAdmin && !IsAssignment(dto.EventType)))
                return Results.Forbid();
            var validation = Validate(dto.CustomerOrganizationId, dto.RecipientId, dto.Channel, dto.EventType, dto.RecipientType);
            if (validation is not null) return validation;

            var organizationId = dto.CustomerOrganizationId.Trim();
            var recipientId = dto.RecipientId.Trim();
            var rule = new SupportNotificationSubscription
            {
                CustomerOrganizationId = organizationId, EventType = dto.EventType,
                RecipientType = dto.RecipientType, RecipientId = recipientId, Channel = dto.Channel, IsEnabled = dto.IsEnabled
            };
            if (IsAssignment(dto.EventType))
            {
                var destination = await ResolveDestinationAsync(db, access, organizationId, recipientId, ct);
                if (destination is null || !await AssignmentNotificationRules.HasConfiguredRouteAsync(db, recipientId, organizationId, ct))
                    return InvalidRoute();
                var canonical = await AssignmentNotificationRules.Rules(db).SingleOrDefaultAsync(row =>
                    row.CustomerOrganizationId == organizationId && row.RecipientId == recipientId, ct);
                if (canonical is { IsAssignmentRuleDeleted: false })
                {
                    if (canonical.IsEnabled != dto.IsEnabled)
                        return Results.Conflict(new { message = "This assignment rule already exists. Edit its enabled setting in Notification rules." });
                    return Results.Ok(await ReadAsync(db, canonical.Id, ct));
                }
                if (canonical is null) db.SupportNotificationSubscriptions.Add(rule);
                else rule = canonical;
                await SetAssignmentAsync(db, destination, rule, dto.IsEnabled, deleted: false, ct);
                SupportGroupEndpoints.RecordChange(db, actor, rule.Id, "Configured group assignment email rule.");
            }
            else
            {
                db.SupportNotificationSubscriptions.Add(rule);
            }
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/support/notification-subscriptions/{rule.Id}", await ReadAsync(db, rule.Id, ct));
        });

        group.MapPut("/{id}", async (string id, UpdateSupportNotificationSubscriptionDto dto, HelpdeskDbContext db,
            ClaimsPrincipal actor, ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!SupportGroupEndpoints.CanManageGroups(access, actor)) return Results.Forbid();
            var rule = await ManagedRules(db, access).SingleOrDefaultAsync(row => row.Id == id && !row.IsAssignmentRuleDeleted, ct);
            if (rule is null) return Results.NotFound();
            var validation = Validate(dto.CustomerOrganizationId, dto.RecipientId, dto.Channel, dto.EventType, dto.RecipientType);
            if (validation is not null) return validation;
            if (IsAssignment(rule.EventType) || IsAssignment(dto.EventType))
            {
                if (rule.EventType != dto.EventType || rule.Channel != dto.Channel || rule.RecipientType != dto.RecipientType ||
                    rule.CustomerOrganizationId != dto.CustomerOrganizationId.Trim() || rule.RecipientId != dto.RecipientId.Trim())
                    return Results.BadRequest("The organization, support group, event and channel identify a group assignment rule. Edit its enabled setting or configure a different rule.");
                var destination = await ResolveDestinationAsync(db, access, rule.CustomerOrganizationId, rule.RecipientId, ct);
                if (destination is null || (dto.IsEnabled && !await AssignmentNotificationRules.HasConfiguredRouteAsync(
                        db, rule.RecipientId, rule.CustomerOrganizationId, ct)))
                    return InvalidRoute();
                await SetAssignmentAsync(db, destination, rule, dto.IsEnabled, deleted: false, ct);
                SupportGroupEndpoints.RecordChange(db, actor, id, dto.IsEnabled ? "Enabled group assignment email rule." : "Disabled group assignment email rule.");
            }
            else
            {
                rule.CustomerOrganizationId = dto.CustomerOrganizationId.Trim();
                rule.RecipientId = dto.RecipientId.Trim();
                rule.EventType = dto.EventType;
                rule.RecipientType = dto.RecipientType;
                rule.Channel = dto.Channel;
                rule.IsEnabled = dto.IsEnabled;
                rule.UpdatedUtc = DateTimeOffset.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(await ReadAsync(db, id, ct));
        });

        group.MapDelete("/{id}", async (string id, HelpdeskDbContext db, ClaimsPrincipal actor,
            ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!SupportGroupEndpoints.CanManageGroups(access, actor)) return Results.Forbid();
            var rule = await ManagedRules(db, access).SingleOrDefaultAsync(row => row.Id == id && !row.IsAssignmentRuleDeleted, ct);
            if (rule is null) return Results.NotFound();
            if (IsAssignment(rule.EventType))
            {
                var destination = await ResolveDestinationAsync(db, access, rule.CustomerOrganizationId, rule.RecipientId, ct);
                await SetAssignmentAsync(db, destination, rule, enabled: false, deleted: true, ct);
                SupportGroupEndpoints.RecordChange(db, actor, id, "Removed group assignment email rule.");
            }
            else
            {
                db.SupportNotificationSubscriptions.Remove(rule);
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static bool IsAssignment(SupportNotificationEventType value) => value == SupportNotificationEventType.TicketAssignedToSupportGroup;

    private static IQueryable<SupportNotificationSubscription> ManagedRules(HelpdeskDbContext db, CurrentUserAccessProfile access)
    {
        if (access.IsHelpdeskAdmin) return db.SupportNotificationSubscriptions;
        var organizations = access.OrganizationIdsFor(HelpdeskPermissions.TenantSettingsManage).ToArray();
        var ownedGroups = SupportGroupEndpoints.ManagedGroups(db, access);
        return AssignmentNotificationRules.Rules(db).Where(rule => organizations.Contains(rule.CustomerOrganizationId) &&
            ownedGroups.Any(group => group.Id == rule.RecipientId));
    }

    private static Task<SupportGroup?> ResolveDestinationAsync(HelpdeskDbContext db, CurrentUserAccessProfile access,
        string organizationId, string groupId, CancellationToken ct) =>
        access.HasPermission(HelpdeskPermissions.TenantSettingsManage, organizationId)
            ? SupportGroupEndpoints.ManagedGroups(db, access).SingleOrDefaultAsync(group => group.Id == groupId, ct)
            : Task.FromResult<SupportGroup?>(null);

    private static async Task SetAssignmentAsync(HelpdeskDbContext db, SupportGroup? destination,
        SupportNotificationSubscription rule, bool enabled, bool deleted, CancellationToken ct)
    {
        var changed = rule.IsEnabled != enabled || rule.IsAssignmentRuleDeleted != deleted;
        if (destination?.OwningOrganizationId == rule.CustomerOrganizationId)
        {
            // Save the canonical owner row inside the existing transaction before synchronizing inherited routes.
            rule.IsEnabled = enabled;
            rule.IsAssignmentRuleDeleted = deleted;
            await db.SaveChangesAsync(ct);
            await AssignmentNotificationRules.SetGroupPolicyAsync(db, destination, enabled, ct);
        }
        else
        {
            rule.IsAssignmentOverride = true;
        }
        rule.IsEnabled = enabled;
        rule.IsAssignmentRuleDeleted = deleted;
        if (changed) rule.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private static IResult InvalidRoute() => Results.BadRequest("Choose a group owned by this organization or covered by an active support relationship.");

    private static IResult? Validate(string customerOrganizationId, string recipientId, SupportNotificationChannel channel,
        SupportNotificationEventType eventType, SupportNotificationRecipientType recipientType)
    {
        if (string.IsNullOrWhiteSpace(customerOrganizationId) || customerOrganizationId.Trim().Length > 128 ||
            string.IsNullOrWhiteSpace(recipientId) || recipientId.Trim().Length > 128 ||
            !Enum.IsDefined(eventType) || !Enum.IsDefined(recipientType))
            return Results.BadRequest("Choose an organization, event and recipient.");
        if (channel != SupportNotificationChannel.Email)
            return Results.BadRequest("Only email support notifications are supported in v1.");
        if (IsAssignment(eventType) && recipientType != SupportNotificationRecipientType.SupportGroup)
            return Results.BadRequest("Group assignment notifications require a support group recipient.");
        return null;
    }

    private static Task<SupportNotificationSubscriptionDto> ReadAsync(HelpdeskDbContext db, string id, CancellationToken ct) =>
        Project(db, db.SupportNotificationSubscriptions).SingleAsync(row => row.Id == id, ct);

    private static IQueryable<SupportNotificationSubscriptionDto> Project(HelpdeskDbContext db,
        IQueryable<SupportNotificationSubscription> rules)
    {
        var effective = AssignmentNotificationRules.EffectiveRules(db);
        return rules.AsNoTracking().Select(source => new SupportNotificationSubscriptionDto
        {
            Id = source.Id,
            CustomerOrganizationId = source.CustomerOrganizationId,
            EventType = source.EventType,
            RecipientType = source.RecipientType,
            RecipientId = source.RecipientId,
            Channel = source.Channel,
            IsEnabled = source.IsEnabled,
            IsEffective = source.EventType == SupportNotificationEventType.TicketAssignedToSupportGroup
                ? effective.Any(rule => rule.Id == source.Id) : source.IsEnabled,
            IsAssignmentOverride = source.IsAssignmentOverride,
            CreatedUtc = source.CreatedUtc,
            UpdatedUtc = source.UpdatedUtc
        });
    }
}
