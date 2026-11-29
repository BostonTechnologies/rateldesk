using System.Data;
using System.Security.Claims;
using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.Auth;
using Helpdesk.Shared.DTOs.SupportNotifications;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Helpdesk.API.Endpoints.SupportNotifications;

public static class SupportGroupEndpoints
{
    public static void MapSupportGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/support/groups")
            .WithTags("Support Groups")
            .RequireAuthorization()
            .WithMetadata(new QueueAwareEndpoint())
            .AddEndpointFilter(FenceMutationAsync);

        group.MapGet("/", async (HelpdeskDbContext db, ClaimsPrincipal actor, ICurrentUserAccessService accessService,
            string? owningOrganizationId, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!CanManageGroups(access, actor)) return Results.Forbid();
            var groups = ManagedGroups(db, access).AsNoTracking();
            if (!string.IsNullOrWhiteSpace(owningOrganizationId))
            {
                var owner = owningOrganizationId.Trim().ToLowerInvariant();
                groups = groups.Where(item => item.OwningOrganizationId.ToLower() == owner);
            }
            var items = await Project(db, groups)
                .OrderBy(x => x.OwningOrganizationId)
                .ThenBy(x => x.Name)
                .ToListAsync(ct);
            return Results.Ok(items);
        });

        group.MapGet("/{id}", async (string id, HelpdeskDbContext db, ClaimsPrincipal actor,
            ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!CanManageGroups(access, actor)) return Results.Forbid();
            var item = await Project(db, ManagedGroups(db, access)).SingleOrDefaultAsync(candidate => candidate.Id == id, ct);
            return item is null ? Results.NotFound() : Results.Ok(item);
        });

        group.MapPost("/", async (CreateSupportGroupDto dto, HelpdeskDbContext db, ClaimsPrincipal actor,
            ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!CanManageGroups(access, actor) || !access.HasPermission(HelpdeskPermissions.TenantSettingsManage, dto.OwningOrganizationId?.Trim()))
                return Results.Forbid();
            if (await ValidateAsync(db, dto.OwningOrganizationId, dto.Name, dto.Description, ct) is { } error)
                return error;

            var created = new SupportGroup
            {
                OwningOrganizationId = dto.OwningOrganizationId.Trim(),
                Name = dto.Name.Trim(),
                Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim(),
                IsEnabled = dto.IsEnabled,
                NotifyMembersOnAssignment = dto.NotifyMembersOnAssignment
            };
            db.SupportGroups.Add(created);
            db.SupportNotificationSubscriptions.Add(AssignmentNotificationRules.NewRule(
                created.Id, created.OwningOrganizationId, dto.NotifyMembersOnAssignment));
            RecordChange(db, actor, created.Id, "Created support group.");
            await db.SaveChangesAsync(ct);
            var saved = await Project(db, db.SupportGroups).SingleAsync(group => group.Id == created.Id, ct);
            return Results.Created($"/api/v1/support/groups/{created.Id}", saved);
        });

        group.MapPut("/{id}", async (string id, UpdateSupportGroupDto dto, HelpdeskDbContext db, ClaimsPrincipal actor,
            ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!CanManageGroups(access, actor)) return Results.Forbid();
            var existing = await ManagedGroups(db, access).SingleOrDefaultAsync(candidate => candidate.Id == id, ct);
            if (existing is null) return Results.NotFound();
            if (!access.IsHelpdeskAdmin && existing.OwningOrganizationId != dto.OwningOrganizationId?.Trim()) return Results.Forbid();
            if (await ValidateAsync(db, dto.OwningOrganizationId, dto.Name, dto.Description, ct) is { } error)
                return error;

            var ownerId = dto.OwningOrganizationId.Trim();
            var ownerChanged = existing.OwningOrganizationId != ownerId;
            if (ownerChanged &&
                (await IsReferencedAsync(db, id, ct) || await db.SupportGroupMembers.AnyAsync(member => member.SupportGroupId == id, ct)))
            {
                return Results.Conflict(new { message = "A support group with existing ticket, role, membership or coverage references must retain its owning organization." });
            }

            if (!existing.IsEnabled && dto.IsEnabled && !access.IsHelpdeskAdmin &&
                await db.SupportGroupMembers.AnyAsync(member => member.SupportGroupId == id && member.IsEnabled &&
                    member.UserId == access.DomainUserId, ct)) return Results.Forbid();
            if (existing.IsEnabled != dto.IsEnabled)
                RecordChange(db, actor, id, dto.IsEnabled ? "Enabled support group." : "Disabled support group.");
            existing.OwningOrganizationId = ownerId;
            existing.Name = dto.Name.Trim();
            existing.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
            existing.IsEnabled = dto.IsEnabled;
            existing.UpdatedUtc = DateTimeOffset.UtcNow;
            if (ownerChanged)
            {
                db.SupportNotificationSubscriptions.RemoveRange(await AssignmentNotificationRules.Rules(db)
                    .Where(row => row.RecipientId == id).ToListAsync(ct));
                existing.NotifyMembersOnAssignment = dto.NotifyMembersOnAssignment ?? existing.NotifyMembersOnAssignment;
                if (existing.NotifyMembersOnAssignment is { } enabled)
                    db.SupportNotificationSubscriptions.Add(AssignmentNotificationRules.NewRule(id, ownerId, enabled));
            }
            else if (dto.NotifyMembersOnAssignment is { } enabled)
            {
                await AssignmentNotificationRules.SetGroupPolicyAsync(db, existing, enabled, ct);
                RecordChange(db, actor, id, enabled ? "Enabled group assignment email." : "Disabled group assignment email.");
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(await Project(db, db.SupportGroups).SingleAsync(group => group.Id == id, ct));
        });

        group.MapDelete("/{id}", async (string id, HelpdeskDbContext db, ClaimsPrincipal actor,
            ICurrentUserAccessService accessService, CancellationToken ct) =>
        {
            var access = await accessService.ResolveAsync(actor, ct);
            if (!CanManageGroups(access, actor)) return Results.Forbid();
            var existing = await ManagedGroups(db, access).SingleOrDefaultAsync(candidate => candidate.Id == id, ct);
            if (existing is null) return Results.NotFound();
            if (await IsReferencedAsync(db, id, ct))
                return Results.Conflict(new { message = "Remove ticket assignments, role references and coverage before deleting this support group." });

            db.SupportNotificationSubscriptions.RemoveRange(await AssignmentNotificationRules.Rules(db)
                .Where(row => row.RecipientId == id).ToListAsync(ct));
            db.SupportGroups.Remove(existing);
            RecordChange(db, actor, id, "Deleted support group.");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    internal static bool CanManageGroups(CurrentUserAccessProfile access, ClaimsPrincipal actor) =>
        access.IsHelpdeskAdmin || (!actor.HasClaim("auth_mode", "integration") &&
            access.OrganizationIdsFor(HelpdeskPermissions.TenantSettingsManage).Count > 0);

    internal static IQueryable<SupportGroup> ManagedGroups(HelpdeskDbContext db, CurrentUserAccessProfile access)
    {
        if (access.IsHelpdeskAdmin) return db.SupportGroups;
        var owners = access.OrganizationIdsFor(HelpdeskPermissions.TenantSettingsManage).ToArray();
        return db.SupportGroups.Where(group => owners.Contains(group.OwningOrganizationId) &&
            db.Organizations.Any(org => org.Id == group.OwningOrganizationId && org.IsEnabled));
    }

    internal static async ValueTask<object?> FenceMutationAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        if (HttpMethods.IsGet(http.Request.Method)) return await next(invocation);
        var db = http.RequestServices.GetRequiredService<HelpdeskDbContext>();
        if (!db.Database.IsRelational()) return await next(invocation);

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, http.RequestAborted);
            var result = await next(invocation);
            if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
                await transaction.CommitAsync(http.RequestAborted);
            return result;
        }
        catch (Exception error) when (TicketQueueEndpoints.IsConcurrentWrite(error) ||
            TicketQueueEndpoints.IsConcurrentWrite(error.InnerException) || IsDuplicateAssignmentRule(error.InnerException))
        {
            return Results.Conflict(new { message = "The support group or its authorization changed. Refresh and try again." });
        }
    }

    private static bool IsDuplicateAssignmentRule(Exception? error) => error switch
    {
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } name } =>
            name.StartsWith("IX_SupportNotificationSubscriptions_CustomerOrganizationId_", StringComparison.Ordinal),
        SqliteException { SqliteExtendedErrorCode: 2067 } sqlite => sqlite.Message.Contains(
            "SupportNotificationSubscriptions.CustomerOrganizationId, SupportNotificationSubscriptions.RecipientId", StringComparison.Ordinal),
        _ => false
    };

    private static async Task<bool> IsReferencedAsync(HelpdeskDbContext db, string id, CancellationToken ct) =>
        await db.Tickets.IgnoreQueryFilters().AnyAsync(ticket => ticket.AssignedSupportGroupId == id, ct) ||
        await db.RoleSupportGroups.AnyAsync(link => link.SupportGroupId == id, ct) ||
        await db.IncidentReceiverQueueRoutes.AnyAsync(route => route.SupportGroupId == id, ct) ||
        await db.OrganizationSupportCoverages.AnyAsync(coverage => coverage.SupportGroupId == id, ct);

    private static async Task<IResult?> ValidateAsync(HelpdeskDbContext db, string organizationId, string name, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(organizationId) || string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200 ||
            description?.Trim().Length > 1024)
            return Results.BadRequest("Provide an owning organization, a group name up to 200 characters and a description up to 1024 characters.");

        return await db.Organizations.AnyAsync(organization => organization.Id == organizationId.Trim() && organization.IsEnabled, ct)
            ? null : Results.BadRequest("Choose an enabled owning organization.");
    }

    internal static void RecordChange(HelpdeskDbContext db, ClaimsPrincipal actor, string id, string message) =>
        db.ActivityLogs.Add(new ActivityLog
        {
            RelatedEntityId = id,
            UserId = actor.FindFirstValue(ClaimTypes.NameIdentifier) ?? actor.FindFirstValue("sub") ?? "unknown",
            Message = message
        });

    private static IQueryable<SupportGroupDto> Project(HelpdeskDbContext db, IQueryable<SupportGroup> groups)
    {
        var rules = AssignmentNotificationRules.Rules(db).Where(rule => !rule.IsAssignmentRuleDeleted);
        var effective = AssignmentNotificationRules.EffectiveRules(db);
        return groups.AsNoTracking().Select(source => new SupportGroupDto
        {
            Id = source.Id,
            OwningOrganizationId = source.OwningOrganizationId,
            Name = source.Name,
            Description = source.Description,
            IsEnabled = source.IsEnabled,
            NotifyMembersOnAssignment = source.NotifyMembersOnAssignment ?? rules.Any(rule => rule.RecipientId == source.Id && rule.IsEnabled),
            HasAssignmentNotificationRule = rules.Any(rule => rule.RecipientId == source.Id),
            AssignmentNotificationsActive = effective.Any(rule => rule.RecipientId == source.Id),
            CreatedUtc = source.CreatedUtc,
            UpdatedUtc = source.UpdatedUtc
        });
    }
}
