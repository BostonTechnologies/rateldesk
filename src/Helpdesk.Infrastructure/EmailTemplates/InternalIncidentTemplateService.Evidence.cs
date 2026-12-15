using System.Globalization;
using AutomationTrace.Contracts;

namespace Helpdesk.Infrastructure.EmailTemplates;

public sealed partial class InternalIncidentTemplateService
{
    // Revision 3 binds both audience layouts. Old references never enter this projection.
    private const string EvidencePrimary = """
        <p><strong>{{Lead}}</strong></p>
        <table><tbody>{{#each Facts}}<tr><th>{{Name}}</th><td>{{Value}}</td></tr>{{/each}}</tbody></table>
        """;
    private const string EvidenceStaff = """
        <h3>{{Heading}}</h3>
        """ + EvidencePrimary + """
        <h4>Investigation</h4><p>{{NextStep}}</p>
        {{#if Location}}<p>{{Location}}</p>{{/if}}
        {{#if Code}}<p>Probe result · {{Code}}</p>{{/if}}
        {{#if Links}}<h4>Source links</h4><ul>{{#each Links}}<li><a href="{{Url}}">{{Label}}</a></li>{{/each}}</ul>{{/if}}
        """;

    private static IncidentPresentationReference EvidenceReference(SourceReport report) =>
        Reference(report.Id, 3, AlertSubject, EvidenceStaff, EvidencePrimary, report.Sources, schema: report.Schema);

    private sealed record EvidenceSummary(string Title, string Lead, string NextStep)
    {
        public List<(string Label, string Value)> Facts { get; } = [];
        public void Add(string label, string? value)
        {
            if (Safe(value) is { } text) Facts.Add((label, text));
        }
    }

    private IncidentTemplatePreview RenderEvidence(IncidentTemplatePreviewRequest input, bool validatedLinks)
    {
        var context = input.Context;
        var summary = context.Sensor is { } sensor ? SensorSummary(sensor) : MonitoringSummary(context.Monitoring!);
        var links = validatedLinks
            ? StaffSourceLinks(context).Where(link => AuthoredReportHtml.SafeText(link.Label)).ToArray()
            : [];
        var location = context.Sensor is { } probe
            ? Safe(probe.ProbeLocation) is { } place ? $"Probe location — {place}" : null
            : Safe(context.Monitoring?.Client) is { } client ? $"Monitored client — {client}" : null;
        var model = new Dictionary<string, object?>
        {
            ["Heading"] = context.Sensor is null ? "Infrastructure monitoring alert" : "Synthetic sensor alert",
            ["Lead"] = summary.Lead,
            ["NextStep"] = summary.NextStep,
            ["Code"] = Safe(context.Sensor?.Status),
            ["Location"] = location,
            ["Facts"] = summary.Facts.Select(row => new Dictionary<string, object?> { ["Name"] = row.Label, ["Value"] = row.Value }).ToArray(),
            ["Links"] = links.Select(link => new Dictionary<string, object?> { ["Label"] = link.Label, ["Url"] = link.Url }).ToArray()
        };
        var primary = sanitizer.Sanitize(engine.Render(EvidencePrimary, model, Options));
        var staff = sanitizer.Sanitize(engine.Render(EvidenceStaff, model, Options));
        var text = string.Join('\n', summary.Facts.Select(row => $"{row.Label} — {row.Value}").Prepend(summary.Lead));
        var staffText = string.Join('\n', new[] { text, summary.NextStep, location, Safe(context.Sensor?.Status) }
            .Concat(links.Select(link => $"{link.Label} — {link.Url}")).Where(value => value is not null));
        return new(Limit(summary.Title, 199), text, staff, staffText, input.Presentation)
        {
            PrimaryHtml = primary, StaffLinks = links
        };
    }

    private static EvidenceSummary MonitoringSummary(IncidentMonitoringEvidence evidence)
    {
        var metric = evidence.Metric switch
        {
            "CpuUsagePercent" or "CpuPercent" => "CPU usage",
            "MemoryUsagePercent" or "MemoryPercent" => "Memory usage",
            "DiskFreePercent" or "DiskFreeSpace" => "Disk free space",
            "ServiceExpectedState" => "Service state",
            "ClientOffline" or "ClientAvailability" => "Client availability",
            _ => Safe(evidence.Metric) ?? "Monitoring alert"
        };
        var resource = Safe(evidence.Resource) ?? Safe(evidence.Rule) ?? metric;
        if (resource.StartsWith("disk:", StringComparison.Ordinal)) resource = resource[5..];
        if (resource.StartsWith("service:", StringComparison.Ordinal)) resource = resource[8..];
        var measured = Safe(evidence.DisplayValue);
        if (measured is null && evidence.MeasuredValue is { } reading)
        {
            var unit = evidence.Metric switch
            {
                "CpuUsagePercent" or "CpuPercent" or "MemoryUsagePercent" or "MemoryPercent" or "DiskFreePercent" => "%",
                "DiskFreeSpace" => " bytes",
                _ => ""
            };
            measured = reading.ToString("0.##", CultureInfo.InvariantCulture) + unit;
        }
        var subject = Join(Safe(evidence.Severity), Safe(evidence.Rule) is { } rule ? Limit(rule, 48) : null, metric, Limit(resource, 40), measured);
        var lead = measured is null
            ? $"{metric} triggered an alert for {resource}. No current value was captured."
            : $"{metric} for {resource} was {measured}.";
        if (Safe(evidence.BreachCondition) is { } breach) lead += $" Alert condition — {breach}.";
        var result = new EvidenceSummary(subject, lead, metric switch
        {
            "Service state" => "Check the required state and recent service transitions before restarting the service.",
            "Disk free space" => "Check free capacity and recent growth on this volume.",
            "Client availability" => "Verify the last client heartbeat and gateway connection before diagnosing an outage.",
            _ => "Check the occurrence for sustained readings and compare them with the recovery threshold."
        });
        result.Add("Severity", evidence.Severity);
        result.Add("State", evidence.State);
        result.Add("Monitoring rule", evidence.Rule);
        result.Add("Observed value", measured);
        result.Add("Recovery condition", evidence.RecoveryCondition);
        result.Add("Disk capacity", FormatDiskCapacity(evidence.Disk));
        result.Add("Filesystem", evidence.Disk?.FileSystem);
        result.Add("Observed", FormatTime(evidence.ObservedAtUtc));
        result.Add("Raised", FormatTime(evidence.RaisedAtUtc));
        return result;
    }

    private static EvidenceSummary SensorSummary(IncidentSensorEvidence evidence)
    {
        var name = Safe(evidence.SensorName) ?? $"{evidence.Protocol} sensor";
        var unknown = evidence.Availability == "Unknown" || evidence.Status is "PolicyDenied" or "ExecutorPermissionDenied" or
            "ExecutorUnavailable" or "Unsupported" or "Overloaded" or "MissedDeadline" or "Cancelled" or "CredentialUnavailable";
        var condition = unknown ? "Monitoring interrupted" :
            evidence.Availability == "Up" ? "Threshold breached" : "Check failed";
        var reason = SensorReason(evidence.Status, unknown, evidence.Availability);
        var measurement = !unknown && evidence.Protocol == "HTTP" && evidence.HttpStatus is { } status
            ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" : null;
        var response = !unknown && evidence.ResponseMilliseconds is { } ms ? FormattableString.Invariant($"{ms:0.###} ms") : null;
        var title = Join(Limit(name, 94), condition, measurement ?? evidence.Protocol, response);
        var lead = unknown
            ? $"{name} could not be measured. {reason} Application availability is unknown."
            : $"{name} — {condition.ToLowerInvariant()}. {reason}";
        if (measurement is not null) lead += $" The probe received {measurement}.";
        if (!unknown && evidence.Availability == "Down" && evidence.ConsecutiveFailures > 1)
            lead += FormattableString.Invariant($" {evidence.ConsecutiveFailures} consecutive checks failed.");
        var result = new EvidenceSummary(title, lead, unknown
            ? "Restore the probe's access and confirm a fresh reading before assessing service availability."
            : "Compare the observed reading with the configured condition and check the occurrence for subsequent results.");
        result.Add("Availability", unknown ? "Unknown" : evidence.Availability);
        result.Add("Protocol", evidence.Protocol);
        result.Add("Configured condition", evidence.FailureCondition);
        if (!unknown)
        {
            result.Add("Response time", response);
            if (evidence.Protocol == "DNS") result.Add("DNS answers", evidence.DnsAnswers?.ToString(CultureInfo.InvariantCulture));
            if (evidence.Protocol == "TLS") result.Add("Certificate expires", FormatTime(evidence.CertificateExpiresAtUtc));
            result.Add(evidence.Availability == "Up" ? "Consecutive breaches" : "Consecutive failures",
                evidence.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture));
            result.Add("Trigger count", evidence.FailureThreshold?.ToString(CultureInfo.InvariantCulture));
        }
        if (evidence.CheckIntervalSeconds is { } interval) result.Add("Check interval", FormattableString.Invariant($"{interval} s"));
        result.Add("Observed", FormatTime(evidence.ObservedAtUtc));
        return result;
    }

    private static string SensorReason(string code, bool unknown, string availability) => code switch
    {
        "PolicyDenied" or "ExecutorPermissionDenied" => "Policy prevented the check.",
        "CredentialUnavailable" => "The probe could not access its credential.",
        "ExecutorUnavailable" => "The configured executor was unavailable.",
        "MissedDeadline" => "The scheduled check missed its deadline.",
        "Overloaded" => "The executor had no available capacity.",
        "Cancelled" => "The scheduled check was cancelled.",
        "Unsupported" => "The executor does not support this check.",
        _ when unknown => "The probe did not return a confirmed result.",
        _ when availability == "Up" => "The probe succeeded, but the reading crossed the alert threshold.",
        "UnexpectedStatus" or "Unexpected status" => "The HTTP response was outside the configured success range.",
        "AssertionFailed" => "The response did not match the configured check.",
        "ResponseLimitExceeded" => "The response exceeded the check limit.",
        "RedirectDenied" => "The redirect was outside the allowed destination.",
        "NameNotFound" => "The DNS resolver could not find the requested name.",
        "DnsServerFailure" => "The DNS server returned an error.",
        "ConnectionRefused" => "The connection was refused.",
        "TimedOut" => "The probe did not receive a response before its timeout.",
        "NetworkUnreachable" => "The probe could not reach the network.",
        "TlsUntrusted" => "The certificate chain was not trusted.",
        "TlsNameMismatch" => "The certificate did not match the requested name.",
        "CertificateExpired" => "The certificate had expired at the observation time.",
        "ProtocolError" => "The response did not satisfy the protocol.",
        _ => "The check did not meet its configured condition."
    };

    private static string? Safe(string? value) =>
        !string.IsNullOrWhiteSpace(value) && AuthoredReportHtml.SafeText(value) ? value : null;
}
