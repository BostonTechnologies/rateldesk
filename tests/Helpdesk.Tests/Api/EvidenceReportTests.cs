using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using Helpdesk.Infrastructure.EmailTemplates;
using Helpdesk.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class EvidenceReportTests
{
    [Fact]
    public async Task Evidence_revision_is_opt_in_pinned_and_distinguishes_measurements_from_monitoring_gaps()
    {
        const string catalogue = "/api/v1/integrations/netratel/incident-templates";
        const string query = "?contextVersion=netratel.incident-context.v2&primaryMessage=true";
        await using var h = await IncidentReceiverTests.Harness.CreateAsync(false, serviceIdentity: true);
        var client = await PairingBusinessFixture.CreateAsync(h, templates: true);
        var token = await PairingBusinessFixture.TokenAsync(h, client);
        using var old = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Get, catalogue + query);
        var legacy = (await old.Content.ReadFromJsonAsync<IncidentTemplateCatalogueItem[]>())!;
        using var response = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Get, catalogue + query + "&evidenceSummary=true");
        var choices = (await response.Content.ReadFromJsonAsync<IncidentTemplateCatalogueItem[]>())!;
        Assert.Equal(legacy.Select(x => x.Presentation), choices.Where(x => x.Presentation.Revision != "3").Select(x => x.Presentation));
        var sensor = Current(AutomationTraceContract.SensorReportTemplate);
        var infrastructure = Current(AutomationTraceContract.MonitoringReportTemplate);
        Assert.NotEqual(legacy.Single(item => item.Id == sensor.TemplateId && item.Presentation.Revision == "2").Presentation.ContentDigest,
            sensor.ContentDigest);

        var path = Path.Combine(TestEnvironment.RepositoryRoot, "docs", "contracts", "rateldesk-incident-create.v4.fixtures.json");
        using var vector = JsonDocument.Parse(File.ReadAllText(path));
        var baseline = vector.RootElement.GetProperty("create").GetProperty("context").Deserialize<AutomationIncidentContext>(AutomationTraceValidation.Json)!;
        var sample = baseline.Sensor!;
        var preview = await Preview(sensor, baseline);
        Assert.Contains("HTTP 503", preview.Subject);
        Assert.Contains("3 consecutive checks failed", preview.Summary);
        Assert.Contains("Expected HTTP 200–299", preview.Summary);
        Assert.Contains("241 ms", preview.Summary);
        Assert.Contains("60 s", preview.Summary);
        Assert.Contains("<table>", preview.PrimaryHtml);
        Assert.Contains("UnexpectedStatus", preview.Html);
        Assert.Contains("Server", preview.Html);
        Assert.Contains("View occurrence", preview.Html);
        Assert.DoesNotContain("UnexpectedStatus", preview.PrimaryHtml);
        Assert.DoesNotContain("Server", preview.PrimaryHtml);
        Assert.DoesNotContain("Last success", preview.Summary);
        Assert.DoesNotContain("First failure", preview.Summary);

        foreach (var (protocol, code, availability, expected) in new[]
        {
            ("HTTP", "PolicyDenied", "Unknown", "Policy prevented"),
            ("HTTP", "ExecutorUnavailable", "Unknown", "executor was unavailable"),
            ("HTTP", "None", "Up", "probe succeeded"),
            ("TCP", "ConnectionRefused", "Down", "connection was refused"),
            ("DNS", "NameNotFound", "Down", "DNS resolver"),
            ("ICMP", "TimedOut", "Down", "before its timeout"),
            ("TLS", "CertificateExpired", "Down", "certificate had expired")
        })
        {
            var context = baseline with { Sensor = sample with
            {
                Protocol = protocol, Status = code, Availability = availability, HttpStatus = null,
                TargetLabel = "https://secret.example.test/private", FailureCondition = "api_key=synthetic",
                DnsAnswers = protocol == "DNS" ? 0 : null,
                CertificateExpiresAtUtc = protocol == "TLS" ? sample.ObservedAtUtc.AddHours(-1) : null
            } };
            var shown = await Preview(sensor, context);
            Assert.Contains(expected, shown.Summary);
            Assert.DoesNotContain("synthetic", shown.Summary);
            Assert.DoesNotContain("secret.example.test", shown.Html);
            if (availability == "Unknown")
            {
                Assert.Contains("availability is unknown", shown.Summary);
                Assert.DoesNotContain("consecutive checks failed", shown.Summary);
                Assert.DoesNotContain("241 ms", shown.Summary);
            }
            if (availability == "Up") Assert.Contains("Threshold breached", shown.Subject);
            if (protocol == "DNS") Assert.Contains("DNS answers — 0", shown.Summary);
            if (protocol == "TLS") Assert.Contains("Certificate expires", shown.Summary);
        }

        foreach (var (metric, observed, display, expected) in new (string, double?, string?, string)[]
        {
            ("CpuUsagePercent", 92, null, "92%"),
            ("MemoryUsagePercent", 85, null, "85%"),
            ("DiskFreePercent", 9, null, "9% free"),
            ("ServiceExpectedState", null, "Stopped", "Stopped"),
            ("ClientAvailability", 2, "2 clients offline", "2 clients offline")
        })
        {
            var context = baseline with
            {
                SourceKind = "monitoring", Sensor = null,
                Monitoring = new("Example", "Internal host", "private.example.test", "Health", "Resource", metric, "Warning",
                    "Firing", observed, display, "Configured breach", "Configured recovery", sample.ObservedAtUtc, sample.ObservedAtUtc,
                    metric == "DiskFreePercent" ? new(100UL << 30, 9UL << 30, "ext4") : null)
            };
            var shown = await Preview(infrastructure, context);
            Assert.Contains(expected, shown.Summary);
            Assert.Contains("Warning", shown.Subject);
            Assert.Contains("Configured breach", shown.Summary);
            Assert.Contains("Raised", shown.Summary);
            Assert.Contains("Internal host", shown.Html);
            Assert.DoesNotContain("Internal host", shown.PrimaryHtml);
            Assert.DoesNotContain("private.example.test", shown.Html);
        }

        using var mismatch = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post, catalogue + "/preview",
            new IncidentTemplatePreviewRequest(sensor with { LayoutDigest = infrastructure.ContentDigest }, baseline));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal(0, (await h.CountsAsync()).Incidents);
        var body = new AutomationIncidentCreate(AutomationTraceContract.IncidentVersion, new(h.OrganizationId, h.CustomerId, null, [], 2),
            sensor, baseline);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/netratel/incidents") { Content = JsonContent.Create(body) };
        h.Authorize(request, "new-sensor-template", credential: token);
        using var created = await h.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await h.EditAsync(async db =>
        {
            var incident = await db.Incidents.SingleAsync();
            Assert.Equal(preview.PrimaryHtml, incident.OriginalEmailHtml);
            Assert.Equal(preview.Summary, incident.OriginalEmailText);
            Assert.Equal(preview.Html, (await db.Set<AutomationIncidentReportRecord>().SingleAsync()).Html);
        });

        IncidentPresentationReference Current(string id) =>
            choices.Single(item => item.Id == id && item.Presentation.Revision == "3").Presentation;

        async Task<IncidentTemplatePreview> Preview(IncidentPresentationReference pin, AutomationIncidentContext context)
        {
            using var rendered = await PairingBusinessFixture.SendAsync(h, token, HttpMethod.Post, catalogue + "/preview",
                new IncidentTemplatePreviewRequest(pin, context));
            Assert.Equal(HttpStatusCode.OK, rendered.StatusCode);
            return (await rendered.Content.ReadFromJsonAsync<IncidentTemplatePreview>())!;
        }
    }
}
