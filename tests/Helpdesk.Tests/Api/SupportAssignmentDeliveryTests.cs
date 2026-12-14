using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Helpdesk.API.Endpoints.Changes;
using Helpdesk.API.Endpoints.Requests;
using Helpdesk.API.Endpoints.SupportNotifications;
using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.API.Endpoints.Tickets;
using Helpdesk.API.Endpoints.WorkLogs;
using Helpdesk.Infrastructure.Auth.Rbac;
using Helpdesk.Infrastructure.Email;
using Helpdesk.Infrastructure.Identity;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Shared.DTOs;
using Helpdesk.Shared.DTOs.Change;
using Helpdesk.Shared.DTOs.Incident;
using Helpdesk.Shared.DTOs.Request;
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
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions.Authentication;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class SupportAssignmentDeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_picker_searches_before_limiting_and_rechecks_coverage(bool postgres)
    {
        await using var harness = await CreateHarnessAsync(postgres);
        var customer = harness.OrganizationId;
        const string provider = "synthetic-provider";
        await harness.EditAsync(async db =>
        {
            db.Organizations.Add(new() { Id = provider, Name = "Synthetic provider" });
            (await db.Organizations.SingleAsync(org => org.Id == customer)).ItSupportOrganizationId = provider;
            for (var i = 0; i < 1100; i++)
            {
                db.SupportGroups.Add(new()
                {
                    Id = $"fixture-{i}", OwningOrganizationId = i < 1000 ? customer : provider,
                    Name = i is 999 or 1099 ? "Zulu desk" : $"Desk {i:D4}", IsEnabled = i != 998
                });
            }
            db.OrganizationSupportCoverages.Add(new()
            {
                CustomerOrganizationId = customer, ProviderOrganizationId = provider, SupportGroupId = "fixture-1099"
            });
        });

        var initial = await Search("");
        Assert.Equal(20, initial.Items.Count);
        Assert.Null(initial.Items[0].Id);
        Assert.True(initial.HasMore);
        Assert.Equal(1002, initial.TotalEligible);
        Assert.Equal(100, (await Search("&limit=999")).Items.Count);
        var match = await Search("&q=ULU");
        Assert.False(match.HasMore);
        Assert.Equal(["fixture-1099", "fixture-999"], match.Items.Select(item => item.Id));
        Assert.Equal("Zulu desk · Synthetic provider", match.Items[0].Name);
        Assert.Equal("Zulu desk · Synthetic organization", match.Items[1].Name);
        Assert.Equal(match.Items[1], Assert.Single((await Search("&id=fixture-999")).Items));
        Assert.Empty((await Search("&id=fixture-998")).Items);
        Assert.Empty((await Search("&id=fixture-1001")).Items);
        await harness.EditAsync(async db =>
            (await db.OrganizationSupportCoverages.SingleAsync(row => row.SupportGroupId == "fixture-1099")).IsEnabled = false);
        Assert.Empty((await Search("&id=fixture-1099")).Items);
        var remaining = await Search("&q=Zulu");
        Assert.Equal(1001, remaining.TotalEligible);
        Assert.Equal("Zulu desk", Assert.Single(remaining.Items).Name);

        async Task<CreationLookupResult<TicketQueueOptionDto>> Search(string query)
        {
            using var response = await harness.AdminAsync(HttpMethod.Get,
                $"/api/v1/ticket-queues/incident?organizationId={customer}&picker=true&transfer=true{query}");
            response.EnsureSuccessStatusCode();
            return Assert.IsType<CreationLookupResult<TicketQueueOptionDto>>(
                await response.Content.ReadFromJsonAsync<CreationLookupResult<TicketQueueOptionDto>>());
        }
    }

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

        var trackingId = $"QUEUE519{(postgres ? "PG" : "SQLite")}{module}{Guid.NewGuid():N}";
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
        Dictionary<string, string> providerMessageIds;
        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            var deliveries = await (from item in db.TicketTimelineEvents.AsNoTracking()
                join effect in db.Set<MailboxOutboxEffect>().AsNoTracking() on item.Id equals effect.DeliveryEventId
                where item.QueueTransitionId == attempt.TransitionId && effect.Kind == MailboxEffectKind.Email &&
                    effect.State == MailboxEffectState.Completed
                select new { item.EmailRecipient, effect.Id }).ToListAsync();
            Assert.Equal(expected, deliveries.Select(delivery => delivery.EmailRecipient!).Order().ToArray());
            providerMessageIds = deliveries.ToDictionary(delivery => delivery.EmailRecipient!,
                delivery => $"{delivery.Id:N}@example.test");
        }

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
            foreach (var message in messages)
            {
                var address = message.GetProperty("To")[0].GetProperty("Address").GetString()!;
                Assert.Equal(providerMessageIds[address], message.GetProperty("MessageID").GetString());
            }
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

    [Theory]
    [InlineData(false, TicketType.Incident)]
    [InlineData(false, TicketType.Request)]
    [InlineData(false, TicketType.Change)]
    [InlineData(true, TicketType.Incident)]
    [InlineData(true, TicketType.Request)]
    [InlineData(true, TicketType.Change)]
    public async Task Direct_create_in_provider_queue_records_Graph_partial_acceptance_and_loop_suppression(bool postgres, TicketType module)
    {
        const string providerId = "graph-provider";
        const string mailboxAddress = "graph-sender@example.test";
        using var transport = new GraphRecipientFixture();
        var graph = new GraphMailboxSender(_ => new GraphServiceClient(new HttpClient(transport, disposeHandler: false),
            new AnonymousAuthenticationProvider()));
        await using var harness = await CreateHarnessAsync(postgres, graph);
        var customerId = harness.OrganizationId;
        var members = new Dictionary<string, string>
        {
            ["graph-accepted"] = "graph-accepted@example.test",
            ["graph-denied"] = "graph-denied@example.test",
            ["graph-mailbox"] = mailboxAddress
        };
        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<RatelDeskIdentityDbContext>();
            identity.Users.AddRange(members.Keys.Select(id => new ApplicationUser { Id = id, UserName = id, IsEnabled = true }));
            await identity.SaveChangesAsync();
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            db.Organizations.Add(new Organization { Id = providerId, Name = "Synthetic Graph provider" });
            (await db.Organizations.SingleAsync(row => row.Id == customerId)).ItSupportOrganizationId = providerId;
            db.Users.AddRange(members.Select(member => new User
                { Id = member.Key, OrganizationId = providerId, Email = member.Value }));
            var role = new Role
            {
                Key = "custom.graph-queue-readers", Name = "Graph queue readers", OwnerOrganizationId = providerId,
                TicketAccessScope = TicketAccessScope.MySupportGroups, Permissions = [new RolePermission { Permission = $"{module}.Read" }]
            };
            db.Roles.Add(role);
            db.ScopedRoleAssignments.AddRange(members.Keys.Select(id => new ScopedRoleAssignment
                { UserId = id, OrganizationId = providerId, RoleKey = role.Key }));
            await TicketWorkforceRestrictions.EnsureAsync(db, providerId, members.Keys, "owner", default);
            db.EmailTemplates.Add(new EmailTemplate
            {
                Name = "SupportTicketAssignedToSupportGroup", Subject = "Synthetic Graph assignment {{TicketRef}}",
                HtmlContent = "<p><a href=\"{{TicketLink}}\">View the assigned ticket</a></p>"
            });
            var mailbox = new EmailInboxSettings
            {
                Id = Guid.NewGuid(), Scope = MailboxScope.Organization, OrganizationId = customerId,
                MailboxAddress = mailboxAddress, SourceKey = "synthetic-graph-queue", Enabled = true,
                Provider = InboundMailboxProvider.Graph, Authentication = MailboxAuthentication.MicrosoftApplication,
                ClientSecret = "synthetic-graph-fixture"
            };
            db.EmailInboxSettings.Add(mailbox);
            db.Add(new MailboxOutgoingSettings { MailboxId = mailbox.Id, Enabled = true, Transport = MailboxOutgoingTransport.Graph });
            await db.SaveChangesAsync();
        }

        using var groupResponse = await harness.AdminAsync(HttpMethod.Post, "/api/v1/support/groups/",
            new CreateSupportGroupDto { Name = "Provider queue", OwningOrganizationId = providerId });
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var group = (await groupResponse.Content.ReadFromJsonAsync<SupportGroupDto>())!;
        using var coverageResponse = await harness.AdminAsync(HttpMethod.Post, "/api/v1/support/coverage/",
            new CreateOrganizationSupportCoverageDto
                { CustomerOrganizationId = customerId, ProviderOrganizationId = providerId, SupportGroupId = group.Id });
        Assert.Equal(HttpStatusCode.Created, coverageResponse.StatusCode);
        foreach (var id in members.Keys)
        {
            using var added = await harness.AdminAsync(HttpMethod.Post, $"/api/v1/support/groups/{group.Id}/members/",
                new CreateSupportGroupMemberDto { UserId = id });
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        }

        const string title = "Synthetic direct provider assignment";
        var start = DateTime.UtcNow.AddHours(1);
        object payload = module switch
        {
            TicketType.Incident => new CreateQueuedIncidentDto
            {
                OrganizationId = customerId, AssignedSupportGroupId = group.Id, CustomerId = harness.CustomerId,
                Title = title, Description = title
            },
            TicketType.Request => new CreateRequestDto
            {
                OrganizationId = customerId, AssignedSupportGroupId = group.Id, CustomerId = harness.CustomerId,
                Title = title, Description = title
            },
            _ => new CreateChangeDto
            {
                OrganizationId = customerId, AssignedSupportGroupId = group.Id, RequestedForUserId = "support-user",
                Title = title, Description = title, ChangeType = "Standard", SaveAsDraft = true,
                ImplementationStartAt = start, ImplementationEndAt = start.AddHours(1)
            }
        };
        using var created = await harness.AdminAsync(HttpMethod.Post, $"/api/v1/{module.ToString().ToLowerInvariant()}s/", payload);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var ticket = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(group.Id, ticket.GetProperty("assignedSupportGroupId").GetString());
        var ticketId = ticket.GetProperty("id").GetString();
        await using (var scope = harness.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            Assert.Null(await db.Tickets.Where(row => row.Id == ticketId).Select(row => row.AssignedToId).SingleAsync());
        }

        using var dispatcher = new MailboxOutboxDispatcher(harness.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailboxOutboxDispatcher>.Instance);
        for (var cycle = 0; cycle < 6; cycle++) await dispatcher.DispatchBatchAsync();
        using var attemptsResponse = await harness.AdminAsync(HttpMethod.Get,
            $"/api/v1/support/group-assignment-notifications?customerOrganizationId={customerId}&supportGroupId={group.Id}");
        attemptsResponse.EnsureSuccessStatusCode();
        var attempt = Assert.Single((await attemptsResponse.Content.ReadFromJsonAsync<GroupAssignmentAttemptDto[]>())!);
        Assert.Equal(ticketId, attempt.TicketId);
        Assert.Equal("Completed", attempt.ProcessingState);
        Assert.Equal(SupportGroupEmailOutcome.Partial, attempt.Outcome);
        Assert.Contains("1 of 3", attempt.Summary);
        var outcomes = attempt.Recipients.ToDictionary(recipient => recipient.Email);
        Assert.Equal(SupportNotificationDeliveryStatus.Sent, outcomes[members["graph-accepted"]].Status);
        Assert.Equal("GraphSendPermissionDenied", outcomes[members["graph-denied"]].ReasonCode);
        Assert.Equal("Suppressed", outcomes[mailboxAddress].ReasonCode);
        Assert.Equal(SupportNotificationDeliveryStatus.Skipped, outcomes[mailboxAddress].Status);
        Assert.Equal(new[] { members["graph-accepted"], members["graph-denied"] }, transport.Recipients.Order().ToArray());
    }

    private static Task<IncidentReceiverTests.Harness> CreateHarnessAsync(bool postgres, GraphMailboxSender? graph = null) =>
        IncidentReceiverTests.Harness.CreateAsync(postgres, configureServices: services =>
        {
            if (graph is not null) services.AddScoped(_ => graph);
            services.AddAuthorization(options =>
            {
                options.AddPolicy("HelpdeskAdmin", policy => policy.RequireAuthenticatedUser());
                options.AddPolicy("TicketReadAccess", policy => policy.RequireAuthenticatedUser());
                options.AddPolicy("RequestAccess", policy => policy.RequireAuthenticatedUser());
                options.AddPolicy("ChangeAccess", policy => policy.RequireAuthenticatedUser());
            });
        }, configureApp: app =>
        {
            app.MapSupportGroupEndpoints(); app.MapOrganizationSupportCoverageEndpoints();
            app.MapSupportNotificationSubscriptionEndpoints(); app.MapSupportGroupMemberEndpoints();
            app.MapTicketQueueEndpoints(); app.MapTicketEndpoints(); app.MapWorkLogEndpoints();
            if (graph is not null) { app.MapRequestEndpoints(); app.MapChangeEndpoints(); }
        });

    private sealed record Member(string Id, string Email, SupportGroupMemberRole Role = SupportGroupMemberRole.Member,
        bool Membership = true, bool EnabledAccount = true, bool OptedOut = false, bool CanRead = true);

    private sealed class GraphRecipientFixture : HttpMessageHandler
    {
        public ConcurrentQueue<string> Recipients { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var message = document.RootElement.GetProperty("Message");
            if (!message.GetProperty("subject").GetString()!.StartsWith("Synthetic Graph assignment", StringComparison.Ordinal))
                return new(HttpStatusCode.Accepted);
            var recipient = message.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString()!;
            Recipients.Enqueue(recipient);
            return recipient == "graph-accepted@example.test" ? new(HttpStatusCode.Accepted) : new(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"error\":{\"code\":\"Authorization_RequestDenied\",\"message\":\"synthetic\"}}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
