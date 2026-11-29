using Helpdesk.Infrastructure.Persistence.Entities;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Helpdesk.Tests.Infrastructure.Persistence;

public sealed class SupportAssignmentMigrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upgrade_preserves_explicit_denial_and_projects_history_without_sending(bool postgres)
    {
        await using var fixture = await ServiceIdentityMigrationTests.DatabaseFixture.CreateAsync(postgres);
        const string tenant = "synthetic-customer";
        const string group = "gardening";
        const string ticketId = "historic-incident";
        const string templateName = "SupportTicketAssignedToSupportGroup";
        var when = new DateTime(2026, 11, 28, 10, 30, 0, DateTimeKind.Utc);
        var transition = new TicketQueueTransition
        {
            TicketId = ticketId, TicketType = TicketType.Incident, OrganizationId = tenant, AssignmentVersion = 1,
            AssignedSupportGroupId = group, PreviousSupportGroupId = "deleted-group", ActorId = "synthetic-operator",
            Reason = "Recovered from beta.12", OccurredUtc = when
        };
        var pending = new TicketTimelineEvent
        {
            TicketId = ticketId, EventType = TimelineEventType.EmailDelivery, CreatedUtc = when, EmailStatus = EmailDeliveryStatus.Pending
        };
        await using (var db = fixture.Open())
        {
            var beta12 = db.Database.GetMigrations().Single(item => item.EndsWith("_AddTicketQueueAssignment", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(beta12);
            await using var prior = new Beta12SupportNotificationContext(db);
            prior.Organizations.Add(new Organization { Id = tenant, Name = "Synthetic customer" });
            prior.SupportGroups.AddRange(new SupportGroup { Id = group, OwningOrganizationId = tenant, Name = "Gardening" },
                new SupportGroup { Id = "unconfigured", OwningOrganizationId = tenant, Name = "Unconfigured team" });
            prior.Incidents.Add(new Incident { Id = ticketId, OrganizationId = tenant, AssignedSupportGroupId = group, TrackingId = "INC-519" });
            prior.TicketQueueTransitions.Add(transition);
            prior.SupportNotificationSubscriptions.AddRange(
                new SupportNotificationSubscription
                {
                    Id = "enabled-duplicate", CustomerOrganizationId = tenant, RecipientId = group,
                    EventType = SupportNotificationEventType.TicketAssignedToSupportGroup
                },
                new SupportNotificationSubscription
                {
                    Id = "explicit-disable", CustomerOrganizationId = tenant, RecipientId = group,
                    EventType = SupportNotificationEventType.TicketAssignedToSupportGroup, IsEnabled = false
                },
                new SupportNotificationSubscription { Id = "legacy-unassigned", CustomerOrganizationId = tenant, RecipientId = group });
            prior.UserSupportNotificationPreferences.Add(new UserSupportNotificationPreference
            {
                UserId = "opted-out", EventType = SupportNotificationEventType.TicketAssignedToSupportGroup, IsEnabled = false
            });
            prior.EmailTemplates.Add(new EmailTemplate { Name = templateName, Subject = "Custom assignment", HtmlContent = "<p>Custom</p>" });
            prior.TicketTimelineEvents.Add(pending);
            prior.SupportNotificationDeliveries.Add(new SupportNotificationDelivery
            {
                Id = "historic-support-delivery", TicketId = ticketId, QueueTransitionId = transition.Id,
                DeduplicationKey = "historic-recipient", RecipientEmail = "historic@example.test",
                EventType = SupportNotificationEventType.TicketAssignedToSupportGroup
            });
            prior.Set<MailboxOutboxEffect>().AddRange(new MailboxOutboxEffect
            {
                Kind = MailboxEffectKind.SupportGroupAssignment, EffectKey = $"queue-assignment:{transition.Id}"
            }, new MailboxOutboxEffect
            {
                Kind = MailboxEffectKind.Email, DeliveryEventId = pending.Id, EffectKey = "historic-email",
                Payload = """{"SupportDeliveryId":"historic-support-delivery"}"""
            });
            await prior.SaveChangesAsync();
        }

        await using (var db = fixture.Open())
        {
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
            var rule = Assert.Single(await db.SupportNotificationSubscriptions.Where(row =>
                row.EventType == SupportNotificationEventType.TicketAssignedToSupportGroup).ToListAsync());
            Assert.Equal("explicit-disable", rule.Id);
            Assert.False(rule.IsEnabled);
            Assert.True(await db.ActivityLogs.AnyAsync(row => row.RelatedEntityId == "enabled-duplicate"));
            Assert.True((await db.SupportNotificationSubscriptions.SingleAsync(row => row.Id == "legacy-unassigned")).IsEnabled);
            Assert.All(await db.SupportGroups.ToListAsync(), row => Assert.Null(row.NotifyMembersOnAssignment));
            Assert.False((await db.UserSupportNotificationPreferences.SingleAsync()).IsEnabled);
            Assert.Equal("Custom assignment", (await db.EmailTemplates.SingleAsync(row => row.Name == templateName)).Subject);
            var timeline = await db.TicketTimelineEvents.Where(row => row.TicketId == ticketId).ToListAsync();
            Assert.Equal(3, timeline.Count);
            var history = Assert.Single(timeline, row => row.EventType == TimelineEventType.SupportGroupAssignment);
            Assert.Equal(transition.Id, history.QueueTransitionId);
            Assert.Equal(when, history.CreatedUtc.UtcDateTime);
            Assert.Contains("Unavailable support group to Gardening", history.MessageText);
            Assert.Contains(transition.Reason!, history.MessageText);
            Assert.Equal(SupportGroupEmailOutcome.Suppressed,
                Assert.Single(timeline, row => row.EventType == TimelineEventType.SupportGroupAssignmentEmail).GroupEmailOutcome);
            Assert.Equal(transition.Id, Assert.Single(timeline, row => row.Id == pending.Id).QueueTransitionId);
            Assert.All(await db.Set<MailboxOutboxEffect>().ToListAsync(), row => Assert.Equal(MailboxEffectState.Cancelled, row.State));
            Assert.Equal(SupportNotificationDeliveryStatus.Skipped, (await db.SupportNotificationDeliveries.SingleAsync()).Status);
        }
    }
}
