using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using Helpdesk.API.Endpoints.Authentication;
using Helpdesk.API.Services;
using Helpdesk.Infrastructure.Auth.Rbac;
using Helpdesk.Infrastructure.Email;
using Helpdesk.Infrastructure.EmailTemplates;
using Helpdesk.Infrastructure.Identity;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Persistence.Entities;
using Helpdesk.Infrastructure.Storage;
using Helpdesk.Shared.DTOs.Incident;
using Helpdesk.Shared.DTOs.Orchestration;
using Helpdesk.Shared.Auth;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Tests.Fixtures;
using Helpdesk.Tests.Infrastructure.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class AutomationTraceabilityTests
{
    [Fact]
    public void Queue_fingerprint_matches_the_documented_vector_with_the_frozen_v2_payload()
    {
        var path = Path.Combine(TestEnvironment.RepositoryRoot, "docs", "contracts", "rateldesk-incident-create.v2.fixtures.json");
        using var vector = JsonDocument.Parse(File.ReadAllText(path));
        var incident = vector.RootElement.GetProperty("create").Deserialize<AutomationIncidentCreate>(AutomationTraceValidation.Json)!;
        Assert.Equal(vector.RootElement.GetProperty("fingerprint").GetString(), AutomationTraceValidation.Fingerprint(incident));
        Assert.Equal("bcfab6e3eb8b9e5a3a5f20d258bb2098e8af3e471c02cdd299ae5715ca4300b9",
            IncidentQueueContract.Fingerprint(incident, "app-vendor"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Negotiated_queue_create_is_source_bound_and_replays_the_same_committed_assignment(bool postgres)
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(postgres, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h);
        var token = await PairingBusinessFixture.TokenAsync(h, client);
        using var route = await h.AdminAsync(HttpMethod.Put,
            $"/api/v1/integrations/netratel/sources/{client.MappingId:D}/queues",
            new { expectedRevision = 1, supportGroupIds = new[] { "support-group" } });
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);
        var body = Payload(h);
        using var capabilities = await SendQueuedAsync(HttpMethod.Get, "queue-capabilities");
        Assert.Equal(HttpStatusCode.OK, capabilities.StatusCode);
        using var discovery = JsonDocument.Parse(await capabilities.Content.ReadAsStringAsync());
        Assert.Equal(IncidentQueueContract.Version, discovery.RootElement.GetProperty("contractVersion").GetString());
        Assert.Equal(client.MappingId, discovery.RootElement.GetProperty("sourceNamespaceId").GetGuid());
        using var choices = await SendQueuedAsync(HttpMethod.Get, "queues");
        Assert.Equal(HttpStatusCode.OK, choices.StatusCode);
        Assert.Contains("support-group", await choices.Content.ReadAsStringAsync());

        await SeedOriginAsync(h, client, body.Context);
        using var unauthorized = await SendQueuedAsync(HttpMethod.Post, "queued-incidents", "unapproved-route", "not-allowlisted");
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);

        var attempts = await Task.WhenAll(
            SendQueuedAsync(HttpMethod.Post, "queued-incidents", "queued-incident", "support-group"),
            SendQueuedAsync(HttpMethod.Post, "queued-incidents", "queued-incident", "support-group"));
        try
        {
            var created = Assert.Single(attempts, attempt => attempt.StatusCode == HttpStatusCode.Created);
            var retry = Assert.Single(attempts, attempt => attempt.StatusCode == HttpStatusCode.OK);
            var accepted = await created.Content.ReadAsStringAsync();
            using var envelope = JsonDocument.Parse(accepted);
            var receipt = envelope.RootElement.GetProperty("integrationReceipt");
            Assert.Equal("support-group", receipt.GetProperty("assignedSupportGroupId").GetString());
            Assert.Equal(IncidentQueueContract.Fingerprint(body, "support-group"), receipt.GetProperty("fingerprint").GetString());
            Assert.Equal(accepted, await retry.Content.ReadAsStringAsync());

            await h.RestartAsync();
            using var lookup = await SendQueuedAsync(HttpMethod.Get, "queue-receipt", "queued-incident");
            Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
            Assert.Equal(accepted, await lookup.Content.ReadAsStringAsync());
            using var conflict = await SendQueuedAsync(HttpMethod.Post, "queued-incidents", "queued-incident", "not-allowlisted");
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            using var legacyConflict = await SendAsync(h, token, "queued-incident", body);
            Assert.Equal(HttpStatusCode.Conflict, legacyConflict.StatusCode);
        }
        finally
        {
            foreach (var attempt in attempts) attempt.Dispose();
        }

        await h.EditAsync(async db =>
        {
            Assert.Equal("support-group", (await db.Incidents.SingleAsync()).AssignedSupportGroupId);
            Assert.Single(await db.TicketQueueTransitions.ToListAsync());
            Assert.Single(await db.Set<MailboxOutboxEffect>().Where(effect => effect.Kind == MailboxEffectKind.SupportGroupAssignment).ToListAsync());
            (await db.SupportGroups.SingleAsync()).IsEnabled = false;
        });
        using var revoked = await SendQueuedAsync(HttpMethod.Get, "queue-receipt", "queued-incident");
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Equal(1, (await h.CountsAsync()).Incidents);

        async Task<HttpResponseMessage> SendQueuedAsync(HttpMethod method, string path, string? key = null, string? groupId = null)
        {
            using var request = new HttpRequestMessage(method, $"/api/v1/integrations/netratel/{path}");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Add("X-NetRatel-Source-Instance", h.SourceId.ToString("D"));
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            if (groupId is not null) request.Content = JsonContent.Create(new IncidentQueueContract.Create(IncidentQueueContract.Version, groupId, body));
            return await h.Client.SendAsync(request);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approved_queue_alert_sends_one_notification_and_the_signed_in_vendor_claims_the_linked_incident(bool postgres)
    {
        const string expectedSubject = "Request automation — Failed";
        const string groupId = "app-vendor";
        const string vendorId = "vendor-operator";
        const string vendorEmail = "vendor@example.test";
        const string password = "synthetic vendor support password";
        var mailpitPort = Environment.GetEnvironmentVariable("RATELDESK_QUEUE_TEST_MAILPIT_SMTP_PORT");
        await using var smtp = mailpitPort == null ? new SmtpMailboxSenderTests.SmtpFixture() : null;
        var port = smtp?.Port ?? int.Parse(mailpitPort!, global::System.Globalization.CultureInfo.InvariantCulture);
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(postgres, serviceIdentity: true);
        var providerId = Guid.NewGuid().ToString("D");
        await using (var scope = h.App.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var account = await identity.CreateAsync(new ApplicationUser
            {
                Id = vendorId, UserName = vendorEmail, Email = vendorEmail, IsEnabled = true
            }, password);
            Assert.True(account.Succeeded, string.Join(", ", account.Errors.Select(error => error.Code)));
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            db.Organizations.Add(new Organization { Id = providerId, Name = "Synthetic application vendor", IsEnabled = true });
            (await db.Organizations.SingleAsync(item => item.Id == h.OrganizationId)).ItSupportOrganizationId = providerId;
            db.Users.Add(new User { Id = vendorId, OrganizationId = providerId, Name = "Application operator", Email = vendorEmail });
            db.SupportGroups.Add(new SupportGroup { Id = groupId, Name = "App Vendor", OwningOrganizationId = providerId });
            db.SupportGroupMembers.Add(new SupportGroupMember { UserId = vendorId, SupportGroupId = groupId });
            db.OrganizationSupportCoverages.Add(new OrganizationSupportCoverage
            {
                CustomerOrganizationId = h.OrganizationId, ProviderOrganizationId = providerId, SupportGroupId = groupId
            });
            var role = new Role
            {
                Key = "custom.vendor-incidents", Name = "Application incident operator", OwnerOrganizationId = providerId,
                TicketAccessScope = TicketAccessScope.MySupportGroups,
                Permissions = [new RolePermission { Permission = HelpdeskPermissions.IncidentRead },
                    new RolePermission { Permission = HelpdeskPermissions.IncidentWrite }]
            };
            db.Roles.Add(role);
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignment { UserId = vendorId, OrganizationId = providerId, RoleKey = role.Key });
            await TicketWorkforceRestrictions.EnsureAsync(db, providerId, [vendorId], "owner", default);
            db.Incidents.Add(new Incident { Id = "hidden-main", OrganizationId = h.OrganizationId, Title = "Private Main Queue incident" });
            IncidentReceiverTests.ConfigureQueueEmail(scope.ServiceProvider, h.OrganizationId, groupId, port,
                smtp == null ? MailboxTlsMode.StartTls : MailboxTlsMode.TlsOnConnect);
            await db.SaveChangesAsync();
        }

        var peer = await PairingBusinessFixture.CreateAsync(h);
        var token = await PairingBusinessFixture.TokenAsync(h, peer);
        using var approval = await h.AdminAsync(HttpMethod.Put,
            $"/api/v1/integrations/netratel/sources/{peer.MappingId:D}/queues", new { expectedRevision = 1, supportGroupIds = new[] { groupId } });
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var payload = Payload(h);
        await SeedOriginAsync(h, peer, payload.Context);
        using var first = await SubmitAsync();
        using var retry = await SubmitAsync();
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var accepted = await first.Content.ReadAsStringAsync();
        Assert.Equal(accepted, await retry.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(accepted);
        Assert.Equal(expectedSubject, receipt.RootElement.GetProperty("subject").GetString());
        var incidentId = receipt.RootElement.GetProperty("integrationReceipt").GetProperty("incidentId").GetString();
        var link = $"https://receiver.example.test/incidents/{incidentId}";

        // Keep the independently authorized customer receipt queued while this SMTP fixture observes the group event.
        await h.EditAsync(async db =>
        {
            var confirmation = Assert.Single(await db.Set<MailboxOutboxEffect>().Where(effect => effect.Kind == MailboxEffectKind.Email).ToListAsync());
            confirmation.AvailableUnixMilliseconds = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        });
        using var dispatcher = new MailboxOutboxDispatcher(h.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailboxOutboxDispatcher>.Instance);
        for (var cycle = 0; cycle < 4; cycle++) await dispatcher.DispatchBatchAsync();
        await h.EditAsync(async db =>
        {
            var delivery = Assert.Single(await db.SupportNotificationDeliveries.ToListAsync());
            Assert.Equal((incidentId, vendorEmail, SupportNotificationDeliveryStatus.Sent),
                (delivery.TicketId, delivery.RecipientEmail, delivery.Status));
        });
        if (smtp != null)
        {
            await smtp.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(smtp.Commands, command => command == "DATA");
            Assert.Contains(smtp.Commands, command => command.Equals($"RCPT TO:<{vendorEmail}>", StringComparison.OrdinalIgnoreCase));
            using var raw = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(smtp.Message));
            Assert.Contains(link, (await MimeKit.MimeMessage.LoadAsync(raw)).HtmlBody);
        }

        await h.PrepareProcessBootstrapAsync();
        var storage = h.App.Services.GetRequiredService<IOptions<StorageOptions>>();
        var signer = new ImageLinkSigner(storage, NullLogger<ImageLinkSigner>.Instance);
        const string worklogId = "vendor-inline-worklog";
        await h.EditAsync(db =>
        {
            db.WorkLogs.Add(new WorkLog { Id = worklogId, TicketId = incidentId, NotesText = "Synthetic inline worklog" });
            return Task.CompletedTask;
        });
        var visibleAssets = new[]
        {
            await StoreRasterAsync("incident", "incidents", incidentId!),
            await StoreRasterAsync("worklog", "worklogs", worklogId)
        };
        var hiddenAsset = await StoreRasterAsync("incident", "incidents", "hidden-main");
        var (process, vendor) = await h.StartApiProcessAsync();
        try
        {
            using var anonymous = await vendor.GetAsync($"/api/v1/incidents/{incidentId}");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            foreach (var asset in visibleAssets)
            {
                using var anonymousAsset = await vendor.GetAsync(asset);
                Assert.Equal(HttpStatusCode.Unauthorized, anonymousAsset.StatusCode);
            }
            vendor.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
            using var login = await vendor.PostAsJsonAsync("/api/v1/local-auth/login", new LocalAuthenticationEndpoints.LocalLoginRequest(vendorEmail, password));
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
            var incidentPath = "/api/v1" + new Uri(link).AbsolutePath;
            var opened = await vendor.GetFromJsonAsync<IncidentDto>(incidentPath);
            Assert.Equal(groupId, opened!.AssignedSupportGroupId);
            Assert.Equal(expectedSubject, opened.Subject);
            var primary = await vendor.GetStringAsync(incidentPath + "/peek");
            Assert.Contains("5 of 5 targets failed", primary);
            Assert.DoesNotContain("REQ-DEMO-001", primary);
            Assert.DoesNotContain("List requested directory", primary);
            using var state = await vendor.PostAsJsonAsync(incidentPath + "/state", new { newState = TicketState.InProgress });
            Assert.Equal(HttpStatusCode.OK, state.StatusCode);
            using var hidden = await vendor.GetAsync("/api/v1/incidents/hidden-main");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var deniedAsset = await vendor.GetAsync(hiddenAsset);
            Assert.Equal(HttpStatusCode.NotFound, deniedAsset.StatusCode);
            foreach (var asset in visibleAssets)
                SyntheticRaster.AssertPng(42, await vendor.GetByteArrayAsync(asset));
            foreach (var unsupported in new[]
            {
                $"/api/v1/tickets/{incidentId}/automation-reports",
                $"/api/v1/reports/sla/breached?tenantId={h.OrganizationId}&ticketType=Incident&page=1&pageSize=10",
                $"/api/v1/reports/sla/compliance?tenantId={h.OrganizationId}&ticketType=Incident&fromUtc=2026-11-01T00:00:00Z&toUtc=2026-12-01T00:00:00Z",
                "/api/v1/sla-report-subscriptions/",
                "/api/v1/notifications?page=1&pageSize=10",
                "/api/v1/notifications/stream",
                "/api/v1/incidents/hidden-main/ai-assistant/chat",
                "/api/v1/incidents/hidden-main/ai-assistant/eligible-configurations"
            })
            {
                using var denied = await vendor.GetAsync(unsupported);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Empty(await denied.Content.ReadAsStringAsync());
            }
            using var claim = await vendor.PostAsync($"/api/v1/ticket-queues/incident/{incidentId}/claim?expectedVersion={opened.QueueAssignmentVersion}", null);
            Assert.Equal(HttpStatusCode.NoContent, claim.StatusCode);
            Assert.Equal(vendorId, (await vendor.GetFromJsonAsync<IncidentDto>(incidentPath))!.AssignedToId);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var hiddenStream = await vendor.GetAsync("/api/v1/incidents/hidden-main/timeline/stream",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, hiddenStream.StatusCode);
            using var stream = await vendor.GetAsync(incidentPath + "/timeline/stream",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(deadline.Token));
            Assert.Equal(": connected", await reader.ReadLineAsync(deadline.Token));
            Assert.Equal(string.Empty, await reader.ReadLineAsync(deadline.Token));
            await h.EditAsync(async db => (await db.SupportGroupMembers.SingleAsync(member => member.UserId == vendorId)).IsEnabled = false);
            Assert.Null(await reader.ReadLineAsync(deadline.Token));
            using var revoked = await vendor.GetAsync(incidentPath);
            Assert.Contains(revoked.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            foreach (var asset in visibleAssets)
            {
                using var revokedAsset = await vendor.GetAsync(asset);
                Assert.Equal(HttpStatusCode.NotFound, revokedAsset.StatusCode);
            }

            await h.EditAsync(async db =>
            {
                (await db.SupportGroupMembers.SingleAsync(member => member.UserId == vendorId)).IsEnabled = true;
                var role = await db.Roles.Include(role => role.Permissions).SingleAsync(role => role.Key == "custom.vendor-incidents");
                role.Permissions.Add(new RolePermission { Permission = HelpdeskPermissions.ChangeRead });
                db.Changes.AddRange(
                    new Change { Id = "visible-change", Title = "Synthetic vendor change", OrganizationId = h.OrganizationId, AssignedSupportGroupId = groupId },
                    new Change { Id = "hidden-change", Title = "Synthetic hidden change", OrganizationId = h.OrganizationId });
            });
            using var changeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var hiddenChange = await vendor.GetAsync("/api/v1/changes/hidden-change/timeline/stream",
                HttpCompletionOption.ResponseHeadersRead, changeDeadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, hiddenChange.StatusCode);
            using var changeStream = await vendor.GetAsync("/api/v1/changes/visible-change/timeline/stream",
                HttpCompletionOption.ResponseHeadersRead, changeDeadline.Token);
            Assert.Equal(HttpStatusCode.OK, changeStream.StatusCode);
            using var changeReader = new StreamReader(await changeStream.Content.ReadAsStreamAsync(changeDeadline.Token));
            Assert.Equal(": connected", await changeReader.ReadLineAsync(changeDeadline.Token));
            Assert.Equal(string.Empty, await changeReader.ReadLineAsync(changeDeadline.Token));
            await h.EditAsync(async db => (await db.SupportGroupMembers.SingleAsync(member => member.UserId == vendorId)).IsEnabled = false);
            Assert.Null(await changeReader.ReadLineAsync(changeDeadline.Token));
            using var deniedReconnect = await vendor.GetAsync("/api/v1/changes/visible-change/timeline/stream",
                HttpCompletionOption.ResponseHeadersRead, changeDeadline.Token);
            Assert.Contains(deniedReconnect.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        }
        finally { await IncidentReceiverTests.Harness.StopProcessAsync(process, vendor); }

        async Task<string> StoreRasterAsync(string scope, string collection, string id)
        {
            const string filename = "synthetic-inline.png";
            var directory = Path.Combine(storage.Value.RootPath, collection, id, "inline");
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, filename), SyntheticRaster.Png(42));
            var signature = signer.GenerateToken(scope, id, filename, DateTimeOffset.UtcNow.AddMinutes(10));
            return $"/api/{collection}/{id}/images/{filename}?token={Uri.EscapeDataString(signature)}";
        }

        async Task<HttpResponseMessage> SubmitAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/netratel/queued-incidents")
            {
                Content = JsonContent.Create(new IncidentQueueContract.Create(IncidentQueueContract.Version, groupId, payload))
            };
            h.Authorize(request, "synthetic-vendor-alert", credential: token);
            return await h.Client.SendAsync(request);
        }
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Human_report_origin_relation_and_effects_commit_once_and_replay_after_restart(bool postgres)
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(postgres, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h);
        var token = await PairingBusinessFixture.TokenAsync(h, client);
        var body = Payload(h);
        await SeedOriginAsync(h, client, body.Context);
        using var emptyReports = await h.AdminAsync(HttpMethod.Get, "/api/v1/tickets/source-request/automation-reports");
        Assert.Equal(HttpStatusCode.OK, emptyReports.StatusCode);
        Assert.Empty((await emptyReports.Content.ReadFromJsonAsync<List<InternalIncidentReportDto>>())!);
        using var first = await SendAsync(h, token, "trace-demo", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var accepted = await first.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(accepted);
        var receipt = document.RootElement.GetProperty("integrationReceipt").Deserialize<AutomationIncidentReceipt>(AutomationTraceValidation.Json)!;
        Assert.Equal("linked", receipt.OriginRelation.Status);
        Assert.Equal(body.Context.Origin!.Request.Id, receipt.OriginRelation.SourceRequestId);
        Assert.Equal(body.Context.Origin.AttemptId, receipt.OriginRelation.SourceAttemptId);
        Assert.Equal(AutomationTraceValidation.Fingerprint(body), receipt.Fingerprint);
        foreach (var ticketId in new[] { receipt.IncidentId, "source-request" })
        {
            using var reportResponse = await h.AdminAsync(HttpMethod.Get, $"/api/v1/tickets/{ticketId}/automation-reports");
            Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
            var report = Assert.Single((await reportResponse.Content.ReadFromJsonAsync<List<InternalIncidentReportDto>>())!);
            Assert.Equal(receipt.IncidentId, report.IncidentId);
            Assert.Contains("5 of 5 targets failed", report.PlainText);
        }
        Assert.DoesNotContain("No such file", document.RootElement.GetProperty("subject").GetString());
        Assert.DoesNotContain("No such file", document.RootElement.GetProperty("summary").GetString());
        var counts = await h.CountsAsync();
        await h.EditAsync(async db =>
        {
            var report = await db.Set<AutomationIncidentReportRecord>().SingleAsync();
            Assert.Contains("5 of 5 targets failed", report.PlainText);
            Assert.Contains("Sam Demo", report.PlainText); Assert.Contains("Alex Example", report.PlainText);
            Assert.Contains("List requested directory", report.PlainText); Assert.Contains("No such file", report.PlainText);
            Assert.Contains("639300000000000001", report.PlainText);
            Assert.Contains("(5 affected)", report.PlainText);
            var relation = await db.TicketRelations.SingleAsync();
            Assert.Equal(receipt.OriginRelation.RelationId, relation.Id.ToString("D"));
            Assert.Equal(Helpdesk.Shared.Enums.TicketRelationType.AutomationFailureOf, relation.RelationType);
            var incident = await db.Incidents.SingleAsync();
            Assert.Equal(h.CustomerId, incident.CustomerId); Assert.Empty(incident.CcRecipients);
            Assert.Equal(0, incident.Replies); Assert.Equal(0, incident.TimeSpentHours);
            Assert.Equal(RequestTaskStatus.Failed, (await db.RequestTasks.SingleAsync()).Status);
        });
        await h.RestartAsync();
        using var replay = await SendAsync(h, token, "trace-demo", body);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode); Assert.Equal(accepted, await replay.Content.ReadAsStringAsync());
        Assert.Equal(counts, await h.CountsAsync());
        using var conflicting = await SendAsync(h, token, "trace-demo", body with { Context = body.Context with { SourceOutcome = "Unknown" } });
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        using var requestRelations = await h.AdminAsync(HttpMethod.Get, "/api/v1/tickets/source-request/relations/");
        var page = await requestRelations.Content.ReadFromJsonAsync<TicketRelationPage>();
        Assert.Equal(receipt.IncidentId, Assert.Single(page!.Items).SourceTicketId);
    }

    [Fact]
    public async Task Early_incident_defers_until_exact_admission_and_foreign_attempt_does_not_link()
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(false, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h); var token = await PairingBusinessFixture.TokenAsync(h, client);
        var body = Payload(h); await SeedOriginAsync(h, client, body.Context, admitted: false);
        using var pending = await SendAsync(h, token, "before-callback", body);
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode); Assert.Contains("origin-admission-pending", await pending.Content.ReadAsStringAsync());
        Assert.Equal(0, (await h.CountsAsync()).Incidents);
        await h.EditAsync(async db => { var task = await db.RequestTasks.SingleAsync(); task.OrchestrationExternalRequestId = "130"; task.OrchestrationExternalRunId = "639300000000000001"; });
        using var accepted = await SendAsync(h, token, "before-callback", body); Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var counts = await h.CountsAsync();
        using var foreign = await SendAsync(h, token, "foreign-attempt", body with
        { Context = body.Context with { Origin = body.Context.Origin! with { AttemptId = "another-attempt" } } });
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode); Assert.Equal(counts, await h.CountsAsync());
    }

    [Fact]
    public async Task Published_template_and_expanded_layout_are_immutable_and_preview_matches_acceptance()
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(false, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h, templates: true); var token = await PairingBusinessFixture.TokenAsync(h, client);
        var body = Payload(h); await SeedOriginAsync(h, client, body.Context);
        IncidentPresentationReference reference;
        await using (var scope = h.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HelpdeskDbContext>();
            var layout = new EmailLayout { Name = "Internal fixture", HtmlContent = "<article>{{{Body}}}</article>" }; db.Add(layout); await db.SaveChangesAsync();
            var service = scope.ServiceProvider.GetRequiredService<InternalIncidentTemplateService>();
            var draft = await service.SaveAsync(InternalIncidentTemplateService.SystemDraft("system-job-failure") with
            { OrganizationId = h.OrganizationId, LayoutId = layout.Id }, default);
            reference = await service.PublishAsync(Guid.Parse(draft.Id), draft.Version, default);
            layout.HtmlContent = "<p>Mutable layout must never appear</p>"; await db.SaveChangesAsync();
        }
        body = body with { Presentation = reference };
        using var preview = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post,
            "/api/v1/integrations/netratel/incident-templates/preview", new IncidentTemplatePreviewRequest(reference, body.Context));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var rendered = await preview.Content.ReadFromJsonAsync<IncidentTemplatePreview>();
        using var create = await SendAsync(h, token, "custom-template", body); Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        await h.EditAsync(async db =>
        {
            var report = await db.Set<AutomationIncidentReportRecord>().SingleAsync(); Assert.Equal(rendered!.Html, report.Html);
            Assert.DoesNotContain("Mutable layout", report.Html);
            var revision = await db.Set<InternalIncidentTemplateRevision>().SingleAsync(); revision.ExpandedHtml = "changed";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        });
        using var deniedCatalogue = await PairingBusinessFixture.SendAsync(h,
            await PairingBusinessFixture.TokenAsync(h, client, [Helpdesk.Infrastructure.ServiceIdentity.ServiceIdentityScopes.IncidentReceipts]),
            HttpMethod.Get, "/api/v1/integrations/netratel/incident-templates");
        Assert.Equal(HttpStatusCode.Forbidden, deniedCatalogue.StatusCode);
    }

    [Fact]
    public async Task Source_reports_match_preview_and_committed_evidence_and_replay_the_same_receipt()
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(false, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h, templates: true);
        var token = await PairingBusinessFixture.TokenAsync(h, client);
        const string cataloguePath = "/api/v1/integrations/netratel/incident-templates";
        using var legacy = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Get, cataloguePath);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.All((await legacy.Content.ReadFromJsonAsync<IncidentTemplateCatalogueItem[]>())!,
            item => Assert.Equal(AutomationTraceContract.ContextVersion, item.Presentation.SchemaVersion));
        using var catalogue = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Get,
            cataloguePath + "?contextVersion=" + AutomationTraceContract.AlertContextVersion + "&primaryMessage=true");
        var templates = (await catalogue.Content.ReadFromJsonAsync<IncidentTemplateCatalogueItem[]>())!;

        var baseline = Payload(h);
        await SeedOriginAsync(h, client, baseline.Context);
        var observed = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var alert = baseline.Context with { SchemaVersion = AutomationTraceContract.AlertContextVersion,
            Origin = null, NativeRequestId = null, ExecutionId = null, JobExecution = null, Totals = null, Targets = [], Links = [],
            OmittedTargets = 0, Supplement = null };
        const string peer = "https://peer.example.test";
        const string sensorId = "271e828a-4b11-4c00-ab94-ab0c8cd42d7f";
        var occurrence = new AutomationLink("monitoring-occurrence", "Open alert",
            peer + "/monitoring?tenantId=17&alert=31496b73-6a3c-4f85-893e-3e51c7e9626b");
        var clientLink = new AutomationLink("monitoring-client", "Open client",
            peer + "/clients?tenantId=17&clientId=05047d69-e6a9-4ce5-b23c-7fc98c632275");
        var sensorLink = new AutomationLink("sensor", "Open sensor", peer + "/sensors?tenantId=17&sensorId=" + sensorId);
        var alertIdentity = new IncidentAlertSource("31496b73-6a3c-4f85-893e-3e51c7e9626b", "05047d69-e6a9-4ce5-b23c-7fc98c632275");
        var monitoring = alert with { SourceKind = "monitoring", AlertSource = alertIdentity, Monitoring = new("Test tenant", "File server", "files.example.test",
            "Low disk free", "/data", "Disk free space", "Warning", "Firing", 8, "8% free", "Below 10%", "Above 15%",
            observed, observed.AddMinutes(1), new(100_000_000_000, 8_000_000_000, "ext4")), Links = [clientLink, occurrence] };
        var sensor = alert with { SourceKind = "sensor", Sensor = new("Test tenant", "Portal check", "HTTP", "Portal endpoint",
            "Server probe", "Down", "Unexpected status", 3, 3, 60, "Availability check failed", observed, 141, HttpStatus: 503),
            Definition = new(sensorId, "Portal check"), AlertSource = alertIdentity with { ClientId = null }, Links = [sensorLink, occurrence] };
        using var route = await h.AdminAsync(HttpMethod.Put,
            $"/api/v1/integrations/netratel/sources/{client.MappingId:D}/queues",
            new { expectedRevision = 1, supportGroupIds = new[] { "support-group" } });
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);

        var old = Assert.Single(templates, item => item.Id == AutomationTraceContract.MonitoringReportTemplate && item.Presentation.Revision == "1");
        using var oldPreview = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post, cataloguePath + "/preview",
            new IncidentTemplatePreviewRequest(old.Presentation, monitoring with { AlertSource = null }));
        Assert.Equal(HttpStatusCode.OK, oldPreview.StatusCode);
        Assert.Equal("Infrastructure monitoring alert", (await oldPreview.Content.ReadFromJsonAsync<IncidentTemplatePreview>())!.Subject);

        var cases = new (string Key, string Id, AutomationIncidentContext Context, string Heading, string Marker, string Title, string? Queue)[]
        {
            (Key: "disk", Id: AutomationTraceContract.MonitoringReportTemplate, Context: monitoring, Heading: "Infrastructure monitoring alert",
                Marker: "8% free", Title: "Warning · files.example.test · Disk /data · 92% used", Queue: (string?)"support-group"),
            ("http", AutomationTraceContract.SensorReportTemplate, sensor, "Synthetic sensor alert",
                "Unexpected status", "Portal check · HTTP · HTTP 503", (string?)null),
            ("request", AutomationTraceContract.ExecutionReportTemplate, baseline.Context, "Execution failure report",
                "5 of 5 targets failed", "Request automation — Failed", (string?)null),
            ("cpu", AutomationTraceContract.MonitoringReportTemplate,
                monitoring with { Monitoring = monitoring.Monitoring! with { Resource = "cpu", Metric = "CpuUsagePercent", DisplayValue = null,
                    MeasuredValue = 96, BreachCondition = "CPU above 90% for 60 s", Disk = null } }, "Infrastructure monitoring alert",
                "CPU above 90% for 60 s", "Warning · files.example.test · CPU · 96%", (string?)null),
            ("service", AutomationTraceContract.MonitoringReportTemplate,
                monitoring with { Monitoring = monitoring.Monitoring! with { Resource = "service:PostgreSQL", Metric = "ServiceExpectedState",
                    DisplayValue = "Stopped", MeasuredValue = null, Severity = "Critical", Disk = null } }, "Infrastructure monitoring alert",
                "Stopped", "Critical · files.example.test · PostgreSQL · Stopped", (string?)null),
            ("availability", AutomationTraceContract.MonitoringReportTemplate,
                monitoring with { Monitoring = monitoring.Monitoring! with { Client = "Monitored clients", Hostname = null, Resource = "Fleet",
                    Metric = "ClientAvailability", DisplayValue = "3 clients offline", MeasuredValue = 3, Disk = null },
                    AlertSource = alertIdentity with { ClientId = null }, Links = [occurrence] }, "Infrastructure monitoring alert",
                "3 clients offline", "Warning · Monitored clients · Client availability · 3 clients offline", (string?)null),
            ("tcp", AutomationTraceContract.SensorReportTemplate, Probe("TCP", "ConnectionRefused"),
                "Synthetic sensor alert", "ConnectionRefused", "Portal check · TCP · Connection refused", (string?)null),
            ("dns", AutomationTraceContract.SensorReportTemplate, Probe("DNS", "NameNotFound", dns: 0),
                "Synthetic sensor alert", "DNS answers", "Portal check · DNS · DNS name not found", (string?)null),
            ("icmp", AutomationTraceContract.SensorReportTemplate, Probe("ICMP", "TimedOut"),
                "Synthetic sensor alert", "TimedOut", "Portal check · ICMP · Timed out", (string?)null),
            ("tls", AutomationTraceContract.SensorReportTemplate, Probe("TLS", "CertificateExpired", expires: observed.AddDays(-1)),
                "Synthetic sensor alert", "Certificate expires", "Portal check · TLS · Certificate expired", (string?)null),
            ("job", AutomationTraceContract.ExecutionReportTemplate, Execution("job", "Nightly maintenance"),
                "Execution failure report", "5 of 5 targets failed", "Nightly maintenance — Failed", (string?)null),
            ("script", AutomationTraceContract.ExecutionReportTemplate, Execution("script", "Inventory task"),
                "Execution failure report", "5 of 5 targets failed", "Inventory task — Failed", (string?)null)
        };
        foreach (var (key, id, context, heading, marker, title, queue) in cases)
        {
            var reference = Current(id);
            using var preview = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post,
                cataloguePath + "/preview", new IncidentTemplatePreviewRequest(reference, context));
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var rendered = (await preview.Content.ReadFromJsonAsync<IncidentTemplatePreview>())!;
            Assert.Contains(heading, rendered.Html);
            Assert.Contains(marker, rendered.PlainText);
            Assert.Equal(title, rendered.Subject);
            Assert.DoesNotContain("Source outcome: Failed", rendered.Summary);
            if (context.Monitoring?.Disk is not null)
            {
                const string capacity = "7.45 GiB free / 93.13 GiB total. 8% free / 92% used.";
                Assert.Contains(capacity, rendered.Html);
                Assert.Contains(capacity, rendered.PlainText);
            }
            if (context.Totals is null) Assert.DoesNotContain("List requested directory", rendered.Html);
            foreach (var link in context.Links) Assert.Contains(link.Label, rendered.Html);
            Assert.All(rendered.StaffLinks!, link => Assert.DoesNotContain(link.Url, rendered.PrimaryHtml));

            var body = baseline with { Presentation = reference, Context = context };
            using var created = await DeliverAsync(key, body, queue);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var receipt = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var incidentId = receipt.RootElement.GetProperty("integrationReceipt").GetProperty("incidentId").GetString();
            using var replay = await DeliverAsync(key, body, queue);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(await created.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
            using var peek = await h.AdminAsync(HttpMethod.Get, $"/api/v1/incidents/{incidentId}/peek");
            Assert.Equal(HttpStatusCode.OK, peek.StatusCode);
            using var message = JsonDocument.Parse(await peek.Content.ReadAsStringAsync());
            Assert.Equal(rendered.Summary, message.RootElement.GetProperty("text").GetString());
            await h.EditAsync(async db =>
            {
                var incident = await db.Incidents.SingleAsync(entry => entry.Id == incidentId);
                Assert.Equal(h.OrganizationId, incident.OrganizationId);
                Assert.Equal(queue, incident.AssignedSupportGroupId);
                Assert.Equal(rendered.Subject, incident.Title);
                Assert.Equal(rendered.Summary, incident.Description);
                Assert.Equal(rendered.Summary, incident.OriginalEmailText);
                Assert.Equal(rendered.PrimaryHtml, incident.OriginalEmailHtml);
                Assert.DoesNotContain("No such file", incident.Description);
                Assert.DoesNotContain("REQ-DEMO-001", incident.Title);
                var reports = await db.Set<AutomationIncidentReportRecord>().AsNoTracking().ToListAsync();
                var report = Assert.Single(reports, entry => entry.Html == rendered.Html);
                Assert.Equal(rendered.PlainText, report.PlainText);
            });
        }

        var monitoringPresentation = Current(AutomationTraceContract.MonitoringReportTemplate);
        foreach (var (disk, expected) in new (IncidentDiskEvidence?, string?)[]
        {
            (new(4UL << 20, 0, "ext4"), "0 MiB free / 4 MiB total. 0% free / 100% used."),
            (new(2UL << 40, 1UL << 40, "ext4"), "1 TiB free / 2 TiB total. 50% free / 50% used."),
            (new(4UL << 50, 1UL << 50, "ext4"), "1 PiB free / 4 PiB total. 25% free / 75% used."),
            (null, null)
        })
        {
            var context = monitoring with { Monitoring = monitoring.Monitoring! with { Disk = disk } };
            using var preview = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post,
                cataloguePath + "/preview", new IncidentTemplatePreviewRequest(monitoringPresentation, context));
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var report = (await preview.Content.ReadFromJsonAsync<IncidentTemplatePreview>())!;
            if (expected is null)
            {
                Assert.DoesNotContain("Disk capacity", report.Html);
                Assert.DoesNotContain("Disk capacity", report.PlainText);
            }
            else
            {
                Assert.Contains(expected, report.Html);
                Assert.Contains(expected, report.PlainText);
            }
        }

        var invalidDisk = monitoring with { Monitoring = monitoring.Monitoring! with { Disk = new(0, 1, null) } };
        using var invalid = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post,
            cataloguePath + "/preview", new IncidentTemplatePreviewRequest(monitoringPresentation, invalidDisk));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        var sensorPresentation = Current(AutomationTraceContract.SensorReportTemplate);
        var rejectedLinks = new[]
        {
            sensorLink with { Url = sensorLink.Url.Replace("tenantId=17", "tenantId=18", StringComparison.Ordinal) },
            sensorLink with { Url = sensorLink.Url.Replace(peer, "https://other.example.test", StringComparison.Ordinal) },
            sensorLink with { Url = sensorLink.Url.Replace(sensorId, Guid.NewGuid().ToString("D"), StringComparison.Ordinal) },
            occurrence with { Url = occurrence.Url + "&extra=1" },
            occurrence with { Url = occurrence.Url.Replace(alertIdentity.OccurrenceId, Guid.NewGuid().ToString("D"), StringComparison.Ordinal) },
            clientLink
        };
        for (var index = 0; index < rejectedLinks.Length; index++)
        {
            using var rejected = await SendAsync(h, token, $"unapproved-alert-link-{index}", baseline with
            {
                Presentation = sensorPresentation, Context = sensor with { Links = [rejectedLinks[index]] }
            });
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
            Assert.Contains("presentation-link-rejected", await rejected.Content.ReadAsStringAsync());
        }
        await h.EditAsync(async db => Assert.Equal(cases.Length, await db.Set<AutomationIncidentReportRecord>().CountAsync()));

        AutomationIncidentContext Probe(string protocol, string status, int? dns = null, DateTimeOffset? expires = null)
            => sensor with { Sensor = sensor.Sensor! with { Protocol = protocol, TargetLabel = protocol + " endpoint",
                Status = status, HttpStatus = null, DnsAnswers = dns, CertificateExpiresAtUtc = expires } };

        AutomationIncidentContext Execution(string kind, string name) => baseline.Context with
        {
            SourceKind = kind, Origin = null, NativeRequestId = null, Links = [],
            Definition = new("67", name)
        };

        IncidentPresentationReference Current(string id) => templates.Where(item => item.Id == id)
            .MaxBy(item => int.Parse(item.Presentation.Revision, global::System.Globalization.CultureInfo.InvariantCulture))!.Presentation;

        async Task<HttpResponseMessage> DeliverAsync(string key, AutomationIncidentCreate body, string? queue)
        {
            if (queue is null) return await SendAsync(h, token, key, body);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/netratel/queued-incidents")
            {
                Content = JsonContent.Create(new IncidentQueueContract.Create(IncidentQueueContract.Version, queue, body))
            };
            h.Authorize(request, key, credential: token);
            return await h.Client.SendAsync(request);
        }
    }

    [Fact]
    public async Task Standard_report_encodes_diagnostics_once_and_restricts_customer_subject_tokens()
    {
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(false);
        await using var scope = h.App.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InternalIncidentTemplateService>();
        var context = InternalIncidentTemplateService.SyntheticContext();
        var first = context.Targets[0]; var malicious = first.FailedSteps[0] with { ErrorExcerpt = "<script>alert(1)</script> & private diagnostic" };
        context = context with { Targets = [first with { FailedSteps = [malicious] }], OmittedTargets = 4 };
        var result = await service.RenderAsync("demo-org", new(InternalIncidentTemplateService.Standard, context), default);
        Assert.DoesNotContain("<script>", result.Html); Assert.Contains("&lt;script&gt;", result.Html); Assert.DoesNotContain("&amp;lt;script", result.Html);
        Assert.DoesNotContain("private diagnostic", result.Subject); Assert.DoesNotContain("private diagnostic", result.Summary);
        Assert.Throws<ArgumentException>(() => service.Render("{{ErrorExcerpt}}", "<p>{{Summary}}</p>", context, InternalIncidentTemplateService.Standard));
        Assert.Throws<ArgumentException>(() => service.Render("{{DefinitionName}}", "<p>{{{ErrorExcerpt}}}</p>", context, InternalIncidentTemplateService.Standard));
    }

    private static AutomationIncidentCreate Payload(IncidentReceiverTests.Harness h)
    {
        var context = InternalIncidentTemplateService.SyntheticContext();
        context = context with { Origin = context.Origin! with { SourceInstanceId = h.PublishedId.ToString("D"),
            Organization = new(h.OrganizationId, "Synthetic organization"), Request = context.Origin.Request with { Id = "source-request" },
            Task = new("source-task", "Directory check"), Links = [new("source-request", "REQ-DEMO-001", "https://receiver-web.example.test/requests/source-request")] },
            Links = [new("native-request", "Request 130", "https://peer.example.test/requests?search=130"),
                new("job-run", "Job execution", "https://peer.example.test/jobs/67/runs/639300000000000001"),
                new("flow-run", "Flow run", "https://peer.example.test/flows?tenantId=17&run=33333333-3333-4333-8333-333333333333")] };
        return new(AutomationTraceContract.IncidentVersion, new(h.OrganizationId, h.CustomerId, null, [], 2), InternalIncidentTemplateService.Standard, context);
    }
    private static Task SeedOriginAsync(IncidentReceiverTests.Harness h, PairingBusinessFixture.Client client,
        AutomationIncidentContext context, bool admitted = true) => h.EditAsync(db =>
    {
        db.Requests.Add(new Request { Id = "source-request", TrackingId = "REQ-DEMO-001", Title = "Multi-node directory test",
            OrganizationId = h.OrganizationId, CustomerId = h.CustomerId });
        db.RequestTasks.Add(new() { Id = "source-task", RequestId = "source-request", OrganizationId = h.OrganizationId,
            Name = "Directory check", Type = RequestTaskType.Automation, Status = RequestTaskStatus.Failed,
            AutomationAttemptCorrelationId = context.Origin!.AttemptId, AutomationOriginJson = JsonSerializer.Serialize(context.Origin, AutomationTraceValidation.Json),
            AutomationDispatchPayloadJson = "{}", OrchestrationLinkId = client.MappingId.ToString("D"), OrchestrationPeerInstanceId = client.PeerId,
            OrchestrationJobDefinitionId = "67", OrchestrationExternalRequestId = admitted ? "130" : null,
            OrchestrationExternalRunId = admitted ? "639300000000000001" : null });
        return Task.CompletedTask;
    });
    private static async Task<HttpResponseMessage> SendAsync(IncidentReceiverTests.Harness h, string token, string key, AutomationIncidentCreate body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/netratel/incidents") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", token); request.Headers.Add("X-NetRatel-Source-Instance", h.SourceId.ToString("D"));
        request.Headers.Add("Idempotency-Key", key); return await h.Client.SendAsync(request);
    }
}
