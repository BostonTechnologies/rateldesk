using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Helpdesk.API.Endpoints.SupportNotifications;
using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.API.Endpoints.Tickets;
using Helpdesk.API.Endpoints.WorkLogs;
using Helpdesk.Infrastructure.Auth.Rbac;
using Helpdesk.Infrastructure.Email;
using Helpdesk.Infrastructure.Identity;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Shared.DTOs.SupportNotifications;
using Helpdesk.Shared.DTOs.TicketQueue;
using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Tests.Infrastructure.Email;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class SupportAssignmentDeliveryTests
{
    [Theory]
    [InlineData(false, TicketType.Incident)]
    [InlineData(false, TicketType.Request)]
    [InlineData(false, TicketType.Change)]
    [InlineData(true, TicketType.Incident)]
    [InlineData(true, TicketType.Request)]
    [InlineData(true, TicketType.Change)]
    public async Task Api_created_group_sends_three_real_emails_and_one_timeline_outcome(bool postgres, TicketType module)
    {
        const string issuer = "https://identity.example.test/application/o/queue-fixture";
        var mailpit = Environment.GetEnvironmentVariable("RATELDESK_QUEUE_TEST_MAILPIT_HTTP_URL");
        await using var smtp = mailpit is null ? new SmtpMailboxSenderTests.SmtpFixture(submissions: 3) : null;
        var smtpPort = smtp?.Port ?? int.Parse(Environment.GetEnvironmentVariable("RATELDESK_QUEUE_TEST_MAILPIT_SMTP_PORT")!,
            global::System.Globalization.CultureInfo.InvariantCulture);
        await using var harness = await CreateHarnessAsync(postgres);
        var organization = harness.OrganizationId;
        using var groupResponse = await harness.AdminAsync(HttpMethod.Post, "/api/v1/support/groups/",
            new CreateSupportGroupDto { Name = "Gardening", OwningOrganizationId = organization });
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var group = Assert.IsType<SupportGroupDto>(await groupResponse.Content.ReadFromJsonAsync<SupportGroupDto>());
        Assert.True(group.AssignmentNotificationsActive);
        using var ruleResponse = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/notification-subscriptions/?customerOrganizationId={organization}");
        ruleResponse.EnsureSuccessStatusCode();
        Assert.True(Assert.Single((await ruleResponse.Content.ReadFromJsonAsync<SupportNotificationSubscriptionDto[]>())!,
            rule => rule.RecipientId == group.Id).IsEffective);

        var trackingId = $"QUEUE519{Guid.NewGuid():N}";
        string[] expected = ["gardening-lead@example.test", "gardening-manager@example.test", "gardening-member@example.test"];
        var staff = new[]
        {
            new Member("gardening-member", "gardening-member@example.test", SupportGroupMemberRole.Member),
            new Member("gardening-lead", "gardening-lead@example.test", SupportGroupMemberRole.Lead),
            new Member("gardening-manager", "gardening-manager@example.test", SupportGroupMemberRole.Manager),
            new Member("excluded-membership", "disabled-membership@example.test", Membership: false),
            new Member("excluded-account", "disabled-account@example.test", EnabledAccount: false),
            new Member("excluded-preference", "opt-out@example.test", OptedOut: true),
            new Member("excluded-email", "invalid address"),
            new Member("excluded-permission", "no-permission@example.test", CanRead: false),
            new Member("z-duplicate", " Gardening-Lead@EXAMPLE.TEST ")
        };
        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<RatelDeskIdentityDbContext>();
            identity.Users.AddRange(staff.Where(person => person.Id != "gardening-lead").Select(person => new ApplicationUser
            {
                Id = person.Id == "gardening-manager" ? "hybrid-manager-account" : person.Id,
                UserName = person.Id, IsEnabled = person.EnabledAccount
            }));
            var oidcAccount = await OidcApplicationAccount.ProvisionAdministratorAsync(identity, issuer, "gardening-lead", "Fixture OIDC lead");
            oidcAccount.IsInstanceAdministrator = false;
            await identity.SaveChangesAsync();
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            db.Users.AddRange(staff.Select(person => new User
                { Id = person.Id, OrganizationId = organization, Email = person.Email, Name = person.Id }));
            db.Customers.AddRange(
                new Customer { Id = "oidc-contact", OrganizationId = organization, Name = "OIDC fixture", Email = expected[0] },
                new Customer { Id = "hybrid-contact", OrganizationId = organization, Name = "Hybrid fixture", Email = expected[1] });
            db.CustomerAuthLinks.AddRange(
                new CustomerAuthLink
                {
                    CustomerId = "oidc-contact", DomainUserId = "gardening-lead", AuthProviderType = "Oidc",
                    OidcIssuer = issuer, OidcSubject = "gardening-lead", InviteStatus = CustomerInviteStatus.Active
                },
                new CustomerAuthLink
                {
                    CustomerId = "hybrid-contact", DomainUserId = "gardening-manager", AuthProviderType = "Oidc",
                    LocalAccountId = "hybrid-manager-account", OidcIssuer = issuer, OidcSubject = "gardening-manager",
                    InviteStatus = CustomerInviteStatus.Active
                });
            var role = new Role
            {
                Key = "custom.gardening-readers", Name = "Gardening readers", OwnerOrganizationId = organization,
                TicketAccessScope = TicketAccessScope.MySupportGroups, Permissions = [new RolePermission { Permission = $"{module}.Read" }]
            };
            db.Roles.Add(role);
            var readers = staff.Where(person => person.CanRead).Select(person => person.Id).ToArray();
            db.ScopedRoleAssignments.AddRange(readers.Select(userId => new ScopedRoleAssignment
                { UserId = userId, OrganizationId = organization, RoleKey = role.Key }));
            await TicketWorkforceRestrictions.EnsureAsync(db, organization, readers, "owner", default);
            db.UserSupportNotificationPreferences.AddRange(staff.Where(person => person.OptedOut).Select(person =>
                new UserSupportNotificationPreference
                    { UserId = person.Id, IsEnabled = false, EventType = SupportNotificationEventType.TicketAssignedToSupportGroup }));
            IncidentReceiverTests.ConfigureQueueEmail(scope.ServiceProvider, organization, group.Id, smtpPort,
                smtp is null ? MailboxTlsMode.StartTls : MailboxTlsMode.TlsOnConnect, createSubscription: false);
            Ticket ticket = module switch { TicketType.Incident => new Incident(), TicketType.Request => new Request(), _ => new Change() };
            ticket.Id = "gardening-ticket";
            ticket.OrganizationId = organization;
            ticket.TrackingId = trackingId;
            ticket.Title = "Synthetic group assignment";
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
        }
        foreach (var person in staff)
        {
            using var added = await harness.AdminAsync(HttpMethod.Post, $"/api/v1/support/groups/{group.Id}/members/",
                new CreateSupportGroupMemberDto { UserId = person.Id, Role = person.Role, IsEnabled = person.Membership });
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        }

        using var previewResponse = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/organizations/{organization}/recipient-preview?eventType=TicketAssignedToSupportGroup&supportGroupId={group.Id}&ticketType={module}");
        previewResponse.EnsureSuccessStatusCode();
        var preview = Assert.IsType<SupportNotificationRecipientPreviewDto>(await previewResponse.Content.ReadFromJsonAsync<SupportNotificationRecipientPreviewDto>());
        Assert.Equal(expected, preview.Recipients.Select(item => item.Email).Order().ToArray());
        Assert.Equal(new[] { "AccountUnavailable", "DuplicateEmail", "EmailOptedOut", "InvalidEmail", "MembershipDisabled", "MissingTicketReadPermission" },
            preview.Exclusions.Select(item => item.ReasonCode).Order().ToArray());
        Assert.Empty(preview.ConfigurationIssues);

        var otherModule = module == TicketType.Change ? TicketType.Incident : TicketType.Change;
        using var otherPreviewResponse = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/organizations/{organization}/recipient-preview?eventType=TicketAssignedToSupportGroup&supportGroupId={group.Id}&ticketType={otherModule}");
        otherPreviewResponse.EnsureSuccessStatusCode();
        var otherPreview = Assert.IsType<SupportNotificationRecipientPreviewDto>(
            await otherPreviewResponse.Content.ReadFromJsonAsync<SupportNotificationRecipientPreviewDto>());
        Assert.Empty(otherPreview.Recipients);
        Assert.Equal("NoEligibleRecipients", otherPreview.ReasonCode);

        var moduleName = module.ToString().ToLowerInvariant();
        var url = $"/api/v1/ticket-queues/{moduleName}/assignment";
        var move = new AssignTicketQueueDto([new TicketQueueSelectionDto("gardening-ticket", 0)], group.Id,
            QueueAssigneeAction.Keep, null, "Synthetic gardening escalation");
        using var transfer = await harness.AdminAsync(HttpMethod.Post, url, move);
        Assert.Equal(HttpStatusCode.NoContent, transfer.StatusCode);
        using var noOp = await harness.AdminAsync(HttpMethod.Post, url, move with { Tickets = [new("gardening-ticket", 1)] });
        Assert.Equal(HttpStatusCode.NoContent, noOp.StatusCode);

        using var dispatcher = new MailboxOutboxDispatcher(harness.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailboxOutboxDispatcher>.Instance);
        using var replica = new MailboxOutboxDispatcher(harness.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailboxOutboxDispatcher>.Instance);
        await Task.WhenAll(dispatcher.DispatchBatchAsync(), replica.DispatchBatchAsync());
        for (var batch = 0; batch < 6; batch++) await dispatcher.DispatchBatchAsync();
        using var attemptsResponse = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/group-assignment-notifications?customerOrganizationId={organization}");
        attemptsResponse.EnsureSuccessStatusCode();
        var attempt = Assert.Single((await attemptsResponse.Content.ReadFromJsonAsync<GroupAssignmentAttemptDto[]>())!);
        Assert.Equal("Completed", attempt.ProcessingState);
        Assert.Equal(1, attempt.ProcessingAttempts);
        Assert.Equal(SupportGroupEmailOutcome.Accepted, attempt.Outcome);
        Assert.Equal(expected, attempt.Recipients.Select(item => item.Email).Order().ToArray());
        Assert.All(attempt.Recipients, delivered => Assert.Equal(SupportNotificationDeliveryStatus.Sent, delivered.Status));
        Assert.Contains("3 of 3", attempt.Summary);

        using var countResponse = await harness.AdminAsync(HttpMethod.Get, $"/api/v1/{moduleName}s/gardening-ticket/timeline/count");
        countResponse.EnsureSuccessStatusCode();
        Assert.Equal(2, await countResponse.Content.ReadFromJsonAsync<int>());
        if (module == TicketType.Incident)
        {
            using var timelineResponse = await harness.AdminAsync(HttpMethod.Get, "/api/v1/incidents/gardening-ticket/timeline?order=asc");
            timelineResponse.EnsureSuccessStatusCode();
            var timeline = (await timelineResponse.Content.ReadFromJsonAsync<TicketTimelineEventDto[]>())!;
            Assert.Equal(2, timeline.Length);
            var audit = Assert.Single(timeline, row => row.EventType == TimelineEventType.SupportGroupAssignment);
            Assert.Contains("Main Queue to Gardening", audit.MessageText);
            Assert.Contains(move.Reason!, audit.MessageText);
            Assert.Equal(attempt.TransitionId, audit.QueueTransitionId);
            Assert.Equal(attempt.TransitionId, Assert.Single(timeline, row => row.EventType == TimelineEventType.SupportGroupAssignmentEmail).QueueTransitionId);
        }

        if (smtp is not null)
        {
            await smtp.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, smtp.Messages.Count);
            Assert.Equal(expected, smtp.Commands.Where(command => command.StartsWith("RCPT TO:", StringComparison.Ordinal))
                .Select(command => command["RCPT TO:<".Length..^1]).Order().ToArray());
            Assert.All(smtp.Messages, message => Assert.Contains($"/{moduleName}s/gardening-ticket", message));
        }
        else
        {
            using var http = new HttpClient { BaseAddress = new Uri(mailpit!) };
            var result = await http.GetFromJsonAsync<JsonElement>($"api/v1/search?query={Uri.EscapeDataString($"subject:{trackingId}")}");
            var messages = result.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(3, messages.Length);
            Assert.Equal(expected, messages.SelectMany(message => message.GetProperty("To").EnumerateArray())
                .Select(address => address.GetProperty("Address").GetString()).Order().ToArray());
        }

        using var backToMain = await harness.AdminAsync(HttpMethod.Post, url,
            move with { Tickets = [new("gardening-ticket", 1)], SupportGroupId = null, Reason = "Return to Main Queue" });
        Assert.Equal(HttpStatusCode.NoContent, backToMain.StatusCode);
        using var mainAttempts = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/group-assignment-notifications?customerOrganizationId={organization}");
        mainAttempts.EnsureSuccessStatusCode();
        var main = Assert.Single((await mainAttempts.Content.ReadFromJsonAsync<GroupAssignmentAttemptDto[]>())!,
            row => row.SupportGroupId is null);
        Assert.Equal(SupportGroupEmailOutcome.Suppressed, main.Outcome);
        Assert.Equal("MainQueue", main.ReasonCode);
        Assert.Null(main.ProcessingState);
        Assert.Empty(main.Recipients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Processing_keeps_template_and_sender_failures_distinct_from_provider_acceptance(bool postgres)
    {
        await using var harness = await CreateHarnessAsync(postgres);
        var organization = harness.OrganizationId;
        using var created = await harness.AdminAsync(HttpMethod.Post, "/api/v1/support/groups/",
            new CreateSupportGroupDto { Name = "Diagnostic fixture", OwningOrganizationId = organization });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var group = Assert.IsType<SupportGroupDto>(await created.Content.ReadFromJsonAsync<SupportGroupDto>());
        const string ticketId = "assignment-outcome-ticket";
        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<RatelDeskIdentityDbContext>();
            identity.Users.Add(new ApplicationUser { Id = "support-user", UserName = "support-user", IsEnabled = true });
            await identity.SaveChangesAsync();
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            db.Roles.Add(new Role
            {
                Key = "custom.diagnostic-incident-reader", Name = "Incident reader", OwnerOrganizationId = organization,
                Permissions = [new RolePermission { Permission = "Incident.Read" }]
            });
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignment
                { UserId = "support-user", OrganizationId = organization, RoleKey = "custom.diagnostic-incident-reader" });
            db.SupportGroupMembers.Add(new SupportGroupMember { SupportGroupId = group.Id, UserId = "support-user" });
            db.Incidents.Add(new Incident { Id = ticketId, OrganizationId = organization, TrackingId = "QUEUE519-FAILURE", Title = "Synthetic diagnostic ticket" });
            await db.SaveChangesAsync();
        }

        using var dispatcher = new MailboxOutboxDispatcher(harness.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailboxOutboxDispatcher>.Instance);
        await TransferAsync(group.Id, 0);
        var missingTemplate = await DispatchAndReadAsync();
        Assert.Equal("Completed", missingTemplate.ProcessingState);
        Assert.Equal(SupportGroupEmailOutcome.Failed, missingTemplate.Outcome);
        Assert.Equal("MissingAssignmentTemplate", Assert.Single(missingTemplate.Recipients).ReasonCode);

        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            db.EmailTemplates.Add(new EmailTemplate
            {
                Name = "SupportTicketAssignedToSupportGroup", Subject = "{{TicketRef}}",
                HtmlContent = "<p><a href=\"{{TicketLink}}\">{{TicketRef}}</a></p>"
            });
            await db.SaveChangesAsync();
        }
        await TransferAsync(null, 1);
        await TransferAsync(group.Id, 2);
        var missingSender = await DispatchAndReadAsync();
        Assert.Equal("Completed", missingSender.ProcessingState);
        Assert.Equal(SupportGroupEmailOutcome.Failed, missingSender.Outcome);
        Assert.Equal("NoEffectiveMailbox", Assert.Single(missingSender.Recipients).ReasonCode);

        await TransferAsync(null, 3);
        await TransferAsync(group.Id, 4);
        foreach (var active in new[] { false, true })
        {
            using var updated = await harness.AdminAsync(HttpMethod.Put, $"/api/v1/support/groups/{group.Id}", new UpdateSupportGroupDto
            {
                OwningOrganizationId = organization, Name = group.Name, NotifyMembersOnAssignment = active
            });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }
        var invalidated = await DispatchAndReadAsync();
        Assert.Equal(SupportGroupEmailOutcome.Suppressed, invalidated.Outcome);
        Assert.Equal("ConfigurationChanged", invalidated.ReasonCode);
        Assert.Empty(invalidated.Recipients);

        async Task TransferAsync(string? destination, long version)
        {
            using var response = await harness.AdminAsync(HttpMethod.Post, "/api/v1/ticket-queues/incident/assignment",
                new AssignTicketQueueDto([new(ticketId, version)], destination, QueueAssigneeAction.Keep, null, null));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        async Task<GroupAssignmentAttemptDto> DispatchAndReadAsync()
        {
            for (var cycle = 0; cycle < 5; cycle++) await dispatcher.DispatchBatchAsync();
            using var response = await harness.AdminAsync(HttpMethod.Get,
                $"/api/v1/support/group-assignment-notifications?customerOrganizationId={organization}&supportGroupId={group.Id}");
            response.EnsureSuccessStatusCode();
            var attempts = Assert.IsType<GroupAssignmentAttemptDto[]>(await response.Content.ReadFromJsonAsync<GroupAssignmentAttemptDto[]>());
            return attempts[0];
        }
    }

    private static Task<IncidentReceiverTests.Harness> CreateHarnessAsync(bool postgres) =>
        IncidentReceiverTests.Harness.CreateAsync(postgres, configureServices: services =>
        {
            services.AddAuthorization(options =>
            {
                options.AddPolicy("HelpdeskAdmin", policy => policy.RequireAuthenticatedUser());
                options.AddPolicy("TicketReadAccess", policy => policy.RequireAuthenticatedUser());
            });
        }, configureApp: app =>
        {
            app.MapSupportGroupEndpoints(); app.MapOrganizationSupportCoverageEndpoints();
            app.MapSupportNotificationSubscriptionEndpoints(); app.MapSupportGroupMemberEndpoints();
            app.MapTicketQueueEndpoints(); app.MapTicketEndpoints(); app.MapWorkLogEndpoints();
        });

    private sealed record Member(string Id, string Email, SupportGroupMemberRole Role = SupportGroupMemberRole.Member,
        bool Membership = true, bool EnabledAccount = true, bool OptedOut = false, bool CanRead = true);
}
