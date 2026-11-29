using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Helpdesk.Tests.Infrastructure.Persistence;

/// <summary>Only historical seed contexts omit later campaign columns; current upgrade/readback contexts retain the full model.</summary>
internal static class PublishedCampaignSeedModel
{
    public static void Configure(ModelBuilder builder)
    {
        OmitTicketQueueAssignment(builder);
        builder.Ignore<RoleSupportGroup>();
        builder.Entity<Role>().Ignore(role => role.TicketAccessScope);
        builder.Entity<Ticket>().Ignore(ticket => ticket.AdministrativeClosureReason);
        builder.Entity<Ticket>().Ignore(ticket => ticket.AdministrativelyClosedBy);
        foreach (var name in new[] { nameof(Request.SelfServiceSubmissionId), nameof(Request.SelfServiceSubmitterId),
                     nameof(Request.SelfServiceSubmissionHash), nameof(Request.WorkflowStateVersion), nameof(Request.OperatorHold),
                     nameof(Request.WorkflowFailureTaskId), nameof(Request.WorkflowFailureAttemptId), nameof(Request.WorkflowFailureCategory) })
            builder.Entity<Request>().Ignore(name);
        foreach (var name in new[] { nameof(RequestTask.AutomationDeadlineUtcTicks), nameof(RequestTask.AutomationNextCheckUtcTicks),
                     nameof(RequestTask.AutomationTimedOutAt), nameof(RequestTask.AutomationTimedOutAttemptId),
                     nameof(RequestTask.AutomationReconciliationLeaseId), nameof(RequestTask.AutomationReconciliationLeaseUntilUtcTicks),
                     nameof(RequestTask.AutomationContinuationPending), nameof(RequestTask.AutomationStateVersion),
                     nameof(RequestTask.AutomationOriginJson), nameof(RequestTask.AutomationDispatchPayloadJson),
                     nameof(RequestTask.ProviderDiagnostic) })
            builder.Entity<RequestTask>().Ignore(name);
        builder.Entity<Customer>().Ignore(customer => customer.IdentityUserId);
        // Domain retirement is integrated in the dependent Team batch. Its
        // historical rows must still be seeded through the published shape.
        builder.Entity<User>().Ignore("IsDeleted");
        builder.Entity<User>().Ignore("DeletedAtUtc");
    }

    public static void OmitTicketQueueAssignment(ModelBuilder builder)
    {
        OmitAssignmentNotifications(builder);
        var ticket = builder.Entity<Ticket>();
        var queueForeignKey = ticket.Metadata.GetForeignKeys().Single(
            key => key.PrincipalEntityType.ClrType == typeof(SupportGroup));
        ticket.Metadata.RemoveForeignKey(queueForeignKey);
        ticket.Ignore(entity => entity.AssignedSupportGroupId);
        ticket.Ignore(entity => entity.QueueAssignmentVersion);
    }

    public static void OmitAssignmentNotifications(ModelBuilder builder)
    {
        builder.Entity<SupportGroup>().Ignore(group => group.NotifyMembersOnAssignment);
        builder.Entity<SupportNotificationSubscription>().Ignore(rule => rule.IsAssignmentOverride)
            .Ignore(rule => rule.IsAssignmentRuleDeleted);
        builder.Entity<TicketTimelineEvent>().Ignore(item => item.QueueTransitionId).Ignore(item => item.GroupEmailOutcome);
        builder.Entity<TicketQueueTransition>().Ignore(transition => transition.NotificationResolutionCode);
    }
}

internal sealed class Beta12SupportNotificationContext(HelpdeskDbContext current) : HelpdeskDbContext(
    (DbContextOptions<HelpdeskDbContext>)current.GetService<IDbContextOptions>(), new AdminTenantContext(), new HttpContextAccessor())
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        PublishedCampaignSeedModel.OmitAssignmentNotifications(builder);
    }

    private sealed class AdminTenantContext : ITenantContext
    {
        public string? TenantId => null;
        public string? UserId => null;
        public bool IsHelpdeskAdmin => true;
    }
}

/// <summary>Seeds published schemas without applying the current model to historical rows.</summary>
internal class PublishedCampaignSeedContext(HelpdeskDbContext current) : HelpdeskDbContext(
    (DbContextOptions<HelpdeskDbContext>)current.GetService<IDbContextOptions>(),
    new AdminTenantContext(), new HttpContextAccessor())
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        PublishedCampaignSeedModel.Configure(builder);
    }

    private sealed class AdminTenantContext : ITenantContext
    {
        public string? TenantId => null;
        public string? UserId => null;
        public bool IsHelpdeskAdmin => true;
    }
}
