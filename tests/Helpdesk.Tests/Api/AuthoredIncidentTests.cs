using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using Helpdesk.API.Endpoints.Integrations;
using Microsoft.AspNetCore.Http;
using AutomationTrace;
using AutomationTrace.Contracts;
using Helpdesk.API.Services;
using Helpdesk.Application.Services.Email;
using Helpdesk.Shared.Models;
using Helpdesk.Infrastructure.EmailTemplates;
using Helpdesk.Infrastructure.ServiceIdentity;
using Helpdesk.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using static Helpdesk.Tests.Api.IncidentReceiverTests;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class AuthoredIncidentTests
{
    private const string Root = "/api/v1/integrations/netratel/";
    private static AuthoredIncidentCreate Vector(out string fingerprint)
    {
        var path = Path.Combine(TestEnvironment.RepositoryRoot, "docs", "contracts", "rateldesk-incident-create.v4.fixtures.json");
        using var vector = JsonDocument.Parse(File.ReadAllText(path));
        fingerprint = vector.RootElement.GetProperty("fingerprint").GetString()!;
        return vector.RootElement.GetProperty("create").Deserialize<AuthoredIncidentCreate>(AutomationTraceValidation.Json)!;
    }

    [Fact]
    public void Normalization_and_evidence_match_published_wire_vector()
    {
        var body = Vector(out var fingerprint);
        var normalized = AuthoredIncidentPresentation.Prepare(body with { Target = body.Target with { AssignedToId = " " } });
        Assert.Equal(fingerprint, normalized!.Fingerprint);
        Assert.Equal(body.Report.EvidenceDigest, AuthoredIncidentPresentation.EvidenceDigest(body.Context));
        Assert.False(AutomationTraceValidation.Create(normalized.Trace));
        Assert.False(AutomationTraceValidation.Presentation(body.Presentation));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Context = body.Context with { SourceOutcome = "Unknown" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { ContractVersion = IncidentQueueContract.Version }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Presentation = body.Presentation with { ContentDigest = "abc" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Presentation = body.Presentation with { Revision = "01" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Presentation = body.Presentation with { TemplateId = "monitoring:" + Guid.NewGuid() } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Report = body.Report with { StaffText = "inconsistent" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Report = body.Report with { Subject = "Header\r\nNew line" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Report = body.Report with { Subject = "Authorization: Bearer synthetic" } }));
        Assert.Null(AuthoredIncidentPresentation.Prepare(body with { Report = body.Report with { Subject = new string('x', 257) } }));
    }

    [Fact]
    public async Task Reader_requires_closed_canonical_members_and_limits_chunked_input()
    {
        var valid = JsonSerializer.Serialize(Vector(out _), AutomationTraceValidation.Json);
        Assert.NotNull(await ReadAsync(valid));
        Assert.Null(await ReadAsync(valid.Replace("\"report\":", "\"report\":null,\"report\":", StringComparison.Ordinal)));
        Assert.Null(await ReadAsync(valid.Replace("\"report\":", "\"Report\":", StringComparison.Ordinal)));
        Assert.Null(await ReadAsync(valid.Replace("\"report\":", "\"untrusted\":42,\"report\":", StringComparison.Ordinal)));
        Assert.Null(await ReadAsync(valid.Replace("\"priority\":2", "\"priority\":\"2\"", StringComparison.Ordinal)));
        Assert.Null(await ReadAsync(valid.Replace("\"clientId\":null", "\"clientId\":null,\"other\":{}", StringComparison.Ordinal)));
        Assert.Null(await ReadAsync(valid[..^1]));
        Assert.Null(await ReadAsync(valid + new string(' ', IncidentReceiverContract.MaximumBodyBytes)));

        static async Task<AuthoredIncidentCreate?> ReadAsync(string json)
        {
            var request = new DefaultHttpContext().Request;
            request.ContentType = "application/json";
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            request.Body = stream;
            return await AutomationIncidentEndpoints.ReadAsync(request, CancellationToken.None, AuthoredIncidentJson.Default.AuthoredIncidentCreate);
        }
    }

    [Theory]
    [InlineData("<p onclick='alert(1)'>One</p>", "One")]
    [InlineData("<p style='color:red'>One</p>", "One")]
    [InlineData("<h2>One</h2><img src='https://example.test/pixel'/>", "One")]
    [InlineData("<script>One</script>", "One")]
    [InlineData("<p><a href='javascript:alert(1)'>One</a></p>", "One")]
    [InlineData("<form><p>One</p></form>", "One")]
    [InlineData("<p xmlns='https://example.test'>One</p>", "One")]
    [InlineData("<p><![CDATA[One]]></p>", "One")]
    [InlineData("<p>One</p><!-- comment -->", "One")]
    [InlineData("<p>One", "One")]
    [InlineData("<table><tr><td colspan='5'>One</td></tr></table>", "One")]
    [InlineData("<p>https&#58;//example.test</p>", "https://example.test")]
    [InlineData("<p>pass<strong>word</strong>=synthetic</p>", "pass word =synthetic")]
    [InlineData("<p>&lt;script&gt;</p>", "<script>")]
    [InlineData("<p>One</p>", "Two")]
    [InlineData("<p>One</p>", "One Bearer synthetic")]
    public void Untrusted_content_is_rejected(string html, string text)
    {
        Assert.False(AuthoredReportHtml.TrySanitize(html, text, out _));
    }

    [Fact]
    public void Receiver_enforces_output_and_tree_limits_and_preserves_decoded_text()
    {
        Assert.True(AuthoredReportHtml.TrySanitize("<p>Load &amp; alerts.</p><p>CPU &lt; 10%</p>", "Load & alerts.\nCPU < 10%", out var safe));
        Assert.Equal("<p>Load &amp; alerts.</p><p>CPU &lt; 10%</p>", safe);
        Assert.False(AuthoredReportHtml.TrySanitize("<p>" + new string('x', 16384) + "</p>", "x", out _));
        Assert.False(AuthoredReportHtml.TrySanitize("<p>x</p>" + string.Concat(Enumerable.Repeat("<hr />", 512)), "x", out _));
        Assert.False(AuthoredReportHtml.TrySanitize("<p>" + string.Concat(Enumerable.Repeat("<em>", 12)) +
            "x" + string.Concat(Enumerable.Repeat("</em>", 12)) + "</p>", "x", out _));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "support-group")]
    public async Task Authored_alert_freezes_both_audiences_and_reconciles_lost_response_on_second_host(bool postgres, string? queue)
    {
        await using var h = await Harness.CreateAsync(postgres, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h, authoredReports: true);
        var token = await PairingBusinessFixture.TokenAsync(h, client);
        var narrow = await PairingBusinessFixture.TokenAsync(h, client, [ServiceIdentityScopes.IncidentCreate, ServiceIdentityScopes.IncidentReceipts]);
        using var route = await h.AdminAsync(HttpMethod.Put,
            $"/api/v1/integrations/netratel/sources/{client.MappingId:D}/queues",
            new { expectedRevision = 1, supportGroupIds = new[] { "support-group" } });
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);

        var body = Vector(out _) with { Target = new(h.OrganizationId, h.CustomerId, null, [], 2), AssignedSupportGroupId = queue };
        using var denied = await SendAsync(h, narrow, "authored-capabilities");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var access = await SendAsync(h, token, "authored-capabilities");
        Assert.Equal(HttpStatusCode.OK, access.StatusCode);
        var capability = (await access.Content.ReadFromJsonAsync<AuthoredIncidentCapabilities>())!;
        Assert.Equal(client.MappingId.ToString("D"), capability.SourceNamespaceId);
        Assert.Equal(AuthoredIncidentContract.Version, capability.ContractVersion);
        Assert.Equal(Root + "authored-incidents", capability.CreatePath);
        using var invalid = await SendAsync(h, token, "authored-preview", body with { Report = body.Report with { StaffHtml = "<p onclick='0'>x</p>" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var unapproved = await SendAsync(h, narrow, "authored-incidents", body, "attempt");
        Assert.Equal(HttpStatusCode.Forbidden, unapproved.StatusCode);
        using var wrongTenant = await SendAsync(h, token, "authored-incidents", body with { Target = body.Target with { OrganizationId = "foreign" } }, "attempt");
        Assert.Equal(HttpStatusCode.Forbidden, wrongTenant.StatusCode);
        using var wrongRoute = await SendAsync(h, token, "authored-preview", body with { AssignedSupportGroupId = "other" });
        Assert.Equal(HttpStatusCode.Forbidden, wrongRoute.StatusCode);
        var link = body.Context.Links.Single();
        var foreign = body.Context with { Links = [link with { Url = link.Url.Replace("tenantId=17", "tenantId=21", StringComparison.Ordinal) }] };
        using var rejected = await SendAsync(h, token, "authored-incidents", body with { Context = foreign,
            Report = body.Report with { EvidenceDigest = AuthoredIncidentPresentation.EvidenceDigest(foreign) } }, "attempt");
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var preview = await SendAsync(h, token, "authored-preview", body);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var rendered = (await preview.Content.ReadFromJsonAsync<IncidentTemplatePreview>())!;
        Assert.Equal(body.Report.PrimaryHtml, rendered.PrimaryHtml);
        Assert.Equal(body.Report.PrimaryText, rendered.Summary);
        Assert.Contains("UnexpectedStatus", rendered.Html);
        Assert.Contains("View occurrence", rendered.Html);
        Assert.DoesNotContain("UnexpectedStatus", rendered.PrimaryHtml);
        Assert.DoesNotContain("peer.example.test", rendered.Summary);
        Assert.Equal(0, (await h.CountsAsync()).Incidents);

        await h.EditAsync(async db =>
        {
            var confirmation = await db.EmailTemplates.SingleAsync(t => t.Name == "NewTicketConfirmation");
            confirmation.HtmlContent = "<h2>{{RequestTitle}}</h2><p>{{RequestDescription}}</p>";
        });
        await h.AddReplicaAsync();
        var lost = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(h, token, "authored-incidents", body, "v4-key", loseResponse: true));
        Assert.IsAssignableFrom<IOException>(lost.InnerException);
        var counts = await h.CountsAsync();
        Assert.Equal(1, counts.Incidents);
        Assert.Equal(1, counts.Receipts);
        Assert.Equal(1, counts.Confirmation);
        var receiptPath = queue is null ? "incident-receipts/v4-key" : "queue-receipt";
        using var hidden = await SendAsync(h, narrow, receiptPath, key: "v4-key", replica: 1);
        Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);
        using var lookup = await SendAsync(h, token, receiptPath, key: "v4-key", replica: 1);
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
        var accepted = await lookup.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(accepted);
        var receipt = document.RootElement.GetProperty("integrationReceipt");
        Assert.Equal(AuthoredIncidentContract.Version, receipt.GetProperty("contractVersion").GetString());
        Assert.Equal(AuthoredIncidentPresentation.Prepare(body)!.Fingerprint, receipt.GetProperty("fingerprint").GetString());
        Assert.Equal(body.Presentation, receipt.GetProperty("presentation").Deserialize<IncidentPresentationReference>(AutomationTraceValidation.Json));
        Assert.Equal(queue, receipt.TryGetProperty("assignedSupportGroupId", out var id) ? id.GetString() : null);
        Assert.DoesNotContain("UnexpectedStatus", accepted);
        using var replay = await SendAsync(h, token, "authored-incidents", body, "v4-key", replica: 1);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(accepted, await replay.Content.ReadAsStringAsync());
        using var conflict = await SendAsync(h, token, "authored-incidents", body with { Report = body.Report with { Subject = "Edited" } }, "v4-key");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(counts, await h.CountsAsync());

        var incidentId = receipt.GetProperty("incidentId").GetString();
        using var peek = await h.AdminAsync(HttpMethod.Get, $"/api/v1/incidents/{incidentId}/peek");
        Assert.Equal(HttpStatusCode.OK, peek.StatusCode);
        var message = await peek.Content.ReadAsStringAsync();
        Assert.Contains("HTTP 503", message);
        Assert.DoesNotContain("UnexpectedStatus", message);
        Assert.DoesNotContain("peer.example.test", message);
        await h.EditAsync(async db =>
        {
            var ticket = await db.Incidents.SingleAsync();
            Assert.Equal(queue, ticket.AssignedSupportGroupId);
            Assert.Equal(rendered.Subject, ticket.Title);
            Assert.Equal(rendered.PrimaryHtml, ticket.OriginalEmailHtml);
            Assert.Equal(rendered.Summary, ticket.OriginalEmailText);
            var effects = await db.Set<MailboxOutboxEffect>().Where(e => e.Kind == MailboxEffectKind.Email).ToListAsync();
            var customerMail = Assert.Single(effects.Select(e => JsonSerializer.Deserialize<IngressEmailEffect>(e.Payload)!),
                mail => mail.SupportDeliveryId is null);
            Assert.Contains(body.Report.Subject, customerMail.Html);
            Assert.Contains(body.Report.PrimaryText, WebUtility.HtmlDecode(customerMail.Html));
            Assert.DoesNotContain("UnexpectedStatus", customerMail.Html);
            Assert.DoesNotContain("peer.example.test", customerMail.Html);
            var report = await db.Set<AutomationIncidentReportRecord>().SingleAsync();
            Assert.Equal(rendered.Html, report.Html);
            Assert.Equal(rendered.PlainText, report.PlainText);
            Assert.Equal(JsonSerializer.Serialize(body.Context, AutomationTraceValidation.Json), report.ContextJson);
            (await db.IncidentReceiverSources.SingleAsync(x => x.SourceNamespaceId == client.MappingId)).IsEnabled = false;
        });
        using var revoked = await SendAsync(h, token, receiptPath, key: "v4-key");
        Assert.Contains(revoked.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    private static async Task<HttpResponseMessage> SendAsync(Harness h, string token, string path,
        AuthoredIncidentCreate? body = null, string? key = null, int replica = 0, bool loseResponse = false)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, Root + path);
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add(IncidentReceiverContract.SourceHeader, h.SourceId.ToString("D"));
        if (key is not null) request.Headers.Add(IncidentReceiverContract.KeyHeader, key);
        if (loseResponse) request.Headers.Add("X-Synthetic-Lost-Response", "true");
        if (body is not null) request.Content = JsonContent.Create(body);
        return await h.ReplicaClient(replica).SendAsync(request);
    }
}
