using System.Net.Http.Json;
using Helpdesk.Infrastructure.Auth.Rbac;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.Auth;
using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Tests.Api;

public sealed class SupportAssignmentTimelineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeline_returns_redacted_group_history_for_scoped_staff_and_keeps_it_internal_to_staff(bool postgres)
    {
        await using var harness = await RequestLiveProgressTests.Harness.CreateAsync(postgres);
        await harness.WithDbAsync(async db =>
        {
            db.SupportGroups.AddRange(
                new SupportGroup { Id = "old-queue", OwningOrganizationId = "live-org", Name = "Private response team" },
                new SupportGroup { Id = "current-queue", OwningOrganizationId = "live-org", Name = "Gardening" });
            db.SupportGroupMembers.Add(new SupportGroupMember
                { SupportGroupId = "current-queue", UserId = "other-requester" });
            var read = new Role
            {
                Name = "Gardening readers", OwnerOrganizationId = "live-org", Key = "custom.timeline-readers",
                TicketAccessScope = TicketAccessScope.MySupportGroups,
                Permissions = [new RolePermission { Permission = HelpdeskPermissions.RequestRead }]
            };
            db.Roles.Add(read);
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignment
                { RoleKey = read.Key, OrganizationId = "live-org", UserId = "other-requester" });
            await TicketWorkforceRestrictions.EnsureAsync(db, "live-org", ["other-requester"], "operator", default);
            await db.SaveChangesAsync();
            var ticket = await db.Requests.SingleAsync(row => row.Id == "live-request");
            await TicketQueueAssignment.StageAsync(db, ticket, "old-queue", null, "operator", null, DateTime.UtcNow, default);
            await db.SaveChangesAsync();
            await TicketQueueAssignment.StageAsync(db, ticket, "current-queue", null, "operator",
                "Internal review reason", DateTime.UtcNow, default);
            await db.SaveChangesAsync();
        });

        const string timelineUrl = "api/v1/requests/live-request/timeline";
        using var administrator = (await harness.ClientsAsync("operator")).CreateClient("HelpdeskApi");
        var full = (await administrator.GetFromJsonAsync<TicketTimelineEventDto[]>(timelineUrl))!;
        Assert.Equal(2, full.Count(row => row.EventType == TimelineEventType.SupportGroupAssignmentEmail));
        Assert.Contains(full, row => row.EventType == TimelineEventType.SupportGroupAssignment &&
            row.MessageText!.Contains("Private response team to Gardening. Reason: Internal review reason", StringComparison.Ordinal) &&
            row.CreatedByUserId == "operator" && row.QueueTransitionId != null);

        using var scoped = (await harness.ClientsAsync("other-requester")).CreateClient("HelpdeskApi");
        var projected = (await scoped.GetFromJsonAsync<TicketTimelineEventDto[]>(timelineUrl))!;
        var audit = projected.Where(row => row.EventType == TimelineEventType.SupportGroupAssignment).ToArray();
        Assert.Equal(2, audit.Length);
        Assert.All(audit, row =>
        {
            Assert.Equal("Support group assignment changed.", row.MessageText);
            Assert.Empty(row.CreatedByUserId);
            Assert.Empty(row.CreatedByUserName);
            Assert.Null(row.QueueTransitionId);
            Assert.Null(row.EmailRecipient);
        });
        Assert.DoesNotContain(projected, row => row.EventType == TimelineEventType.SupportGroupAssignmentEmail);

        using var customer = (await harness.ClientsAsync("requester")).CreateClient("HelpdeskApi");
        var customerHistory = (await customer.GetFromJsonAsync<TicketTimelineEventDto[]>(timelineUrl))!;
        Assert.DoesNotContain(customerHistory, row => row.EventType is TimelineEventType.SupportGroupAssignment or TimelineEventType.SupportGroupAssignmentEmail);
    }
}
