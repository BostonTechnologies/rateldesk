using System.Globalization;
using System.Net;
using AutomationTrace.Contracts;

namespace Helpdesk.Infrastructure.EmailTemplates;

public sealed partial class InternalIncidentTemplateService
{
    // These fields reach the ticket, portal, notifications and search. Keep them
    // independent of custom report HTML, request identity and internal diagnostics.
    private static (string? Headline, string Description) PrimaryMessage(AutomationIncidentContext context, string targetSummary)
    {
        if (context.Monitoring is { } monitoring)
            return MonitoringMessage(monitoring);
        if (context.Sensor is { } sensor)
            return SensorMessage(sensor);
        if (context.SourceKind is "alert" or "monitoring")
            return ("Monitoring alert", "Monitoring alert. Use the source occurrence for available measurements and thresholds.");

        var source = context.SourceKind switch
        {
            "job" => "Job execution",
            "request" => "Request automation",
            "script" => "Script or task execution",
            _ => "Automation execution"
        };
        var definition = context.Origin is null && context.SourceKind != "request" ? context.Definition?.Name : null;
        var description = new List<string> { Join($"{source} {context.SourceOutcome.ToLowerInvariant()}", definition) };
        if (context.Totals is not null) description.Add(targetSummary);
        if (definition is not null && context.EvidenceState == "available")
        {
            var steps = context.Targets.SelectMany(target => target.FailedSteps)
                .Where(step => step.DiagnosticState == "available" && step.Ordinal is > 0)
                .Select(step => step.Ordinal!.Value).Distinct().Order().Take(5).ToArray();
            if (steps.Length > 0) AddLine(description, "Failed step numbers", string.Join(", ", steps));
        }
        return (null, string.Join('\n', description));
    }

    private static (string Headline, string Description) MonitoringMessage(IncidentMonitoringEvidence evidence)
    {
        var metric = evidence.Metric switch
        {
            "DiskFreePercent" or "DiskFreeSpace" or "Disk free space" => "Disk",
            "CpuUsagePercent" => "CPU",
            "ServiceExpectedState" => "Service",
            "ClientOffline" or "ClientAvailability" => "Client availability",
            _ => evidence.Metric
        };
        var resource = evidence.Resource.StartsWith("disk:", StringComparison.Ordinal) ? evidence.Resource[5..] : evidence.Resource;
        if (resource.StartsWith("service:", StringComparison.Ordinal)) resource = resource[8..];
        var measured = evidence.DisplayValue ?? evidence.MeasuredValue?.ToString("0.##", CultureInfo.InvariantCulture);
        if (metric == "CPU" && evidence.DisplayValue is null && evidence.MeasuredValue.HasValue) measured += "%";
        var headlineValue = metric switch
        {
            "Disk" when evidence.Metric == "DiskFreePercent" && evidence.MeasuredValue is >= 0 and <= 100 =>
                FormattableString.Invariant($"{100 - evidence.MeasuredValue.Value:0.##}% used"),
            "Disk" when evidence.Disk is { TotalBytes: > 0 } disk =>
                FormattableString.Invariant($"{100 - 100m * disk.FreeBytes / disk.TotalBytes:0.##}% used"),
            _ => measured ?? evidence.State
        };
        var headlineMetric = metric switch
        {
            "Disk" => $"Disk {Limit(resource, 60)}",
            "Service" => Limit(resource, 68),
            _ => metric
        };
        var subject = Join(evidence.Severity, Limit(evidence.Hostname ?? evidence.Client, 50), headlineMetric, Limit(headlineValue, 54));
        var lines = new List<string> { Join(evidence.Severity, evidence.State) };
        AddLine(lines, "Client", evidence.Client);
        AddLine(lines, "Monitoring rule", evidence.Rule);
        AddLine(lines, "Metric", metric);
        AddLine(lines, "Resource", resource);
        AddLine(lines, "Observed value", measured ?? "Unavailable");
        AddLine(lines, "Breach threshold", evidence.BreachCondition);
        AddLine(lines, "Recovery condition", evidence.RecoveryCondition);
        AddLine(lines, "Disk capacity", FormatDiskCapacity(evidence.Disk));
        AddLine(lines, "Filesystem", evidence.Disk?.FileSystem);
        AddLine(lines, "Observed", FormatTime(evidence.ObservedAtUtc));
        AddLine(lines, "Raised", FormatTime(evidence.RaisedAtUtc));
        return (subject, string.Join('\n', lines));
    }

    private static (string Headline, string Description) SensorMessage(IncidentSensorEvidence evidence)
    {
        // Protocol-specific measurements and condition labels are safe for ticket
        // readers. The connector's endpoint configuration is never used here.
        var condition = evidence.Protocol == "HTTP" && evidence.HttpStatus is { } status ? $"HTTP {status}" :
            evidence.Status switch
            {
                "NameNotFound" => "DNS name not found",
                "DnsServerFailure" => "DNS server failed",
                "ConnectionRefused" => "Connection refused",
                "TimedOut" => "Timed out",
                "NetworkUnreachable" => "Network unreachable",
                "TlsUntrusted" => "Untrusted certificate",
                "TlsNameMismatch" => "Certificate name mismatch",
                "CertificateExpired" => "Certificate expired",
                "UnexpectedStatus" => "Unexpected HTTP status",
                "AssertionFailed" => "Response check failed",
                _ => evidence.Availability == "Up" ? "Threshold breached" : $"Probe {evidence.Availability.ToLowerInvariant()}"
            };
        var response = evidence.ResponseMilliseconds is { } milliseconds ? FormattableString.Invariant($"{milliseconds:0.###} ms") : null;
        var headline = Join(Limit(evidence.SensorName, 110), evidence.Protocol, condition,
            evidence.Availability == "Up" ? response : null);
        var lines = new List<string> { Join(evidence.Protocol, evidence.Availability, condition) };
        AddLine(lines, "Sensor", evidence.SensorName);
        AddLine(lines, "Probe location", evidence.ProbeLocation);
        AddLine(lines, "Consecutive failures", evidence.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture));
        AddLine(lines, "Failure threshold", evidence.FailureThreshold?.ToString(CultureInfo.InvariantCulture));
        AddLine(lines, "Check interval", evidence.CheckIntervalSeconds is { } seconds ? FormattableString.Invariant($"{seconds} s") : null);
        AddLine(lines, "Response time", response);
        AddLine(lines, "DNS answers", evidence.Protocol == "DNS" ? evidence.DnsAnswers?.ToString(CultureInfo.InvariantCulture) : null);
        AddLine(lines, "Certificate expires", evidence.Protocol == "TLS" ? FormatTime(evidence.CertificateExpiresAtUtc) : null);
        AddLine(lines, "Observed", FormatTime(evidence.ObservedAtUtc));
        return (headline, string.Join('\n', lines));
    }

    private static string PrimaryHtml(string description) =>
        string.Concat(description.Split('\n').Select(line => $"<p>{WebUtility.HtmlEncode(line)}</p>"));

    private static void AddLine(List<string> lines, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            lines.Add($"{label}: {Limit(value, 140)}");
    }

    private static string Join(params string?[] values) => string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));
    private static string Limit(string text, int length)
    {
        if (text.Length <= length) return text;
        var end = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return text[..end] + "…";
    }
}
