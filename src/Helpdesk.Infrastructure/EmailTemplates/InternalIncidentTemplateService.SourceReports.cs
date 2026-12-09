using System.Globalization;
using AutomationTrace.Contracts;

namespace Helpdesk.Infrastructure.EmailTemplates;

public sealed partial class InternalIncidentTemplateService
{
    private const string MonitoringReport = """
        <h3>Infrastructure monitoring alert</h3>
        <p><strong>{{Monitoring.Rule}}</strong> · {{Monitoring.Severity}} · {{Monitoring.State}}</p>
        <dl>
        {{#if Monitoring.Tenant}}<dt>Tenant</dt><dd>{{Monitoring.Tenant}}</dd>{{/if}}
        <dt>Client</dt><dd>{{Monitoring.Client}}{{#if Monitoring.Hostname}} ({{Monitoring.Hostname}}){{/if}}</dd>
        <dt>Metric and resource</dt><dd>{{Monitoring.Metric}} · {{Monitoring.Resource}}</dd>
        {{#if Monitoring.Value}}<dt>Observed value</dt><dd>{{Monitoring.Value}}</dd>{{/if}}
        {{#if Monitoring.Breach}}<dt>Breach threshold</dt><dd>{{Monitoring.Breach}}</dd>{{/if}}
        {{#if Monitoring.Recovery}}<dt>Recovery condition</dt><dd>{{Monitoring.Recovery}}</dd>{{/if}}
        {{#if Monitoring.Capacity}}<dt>Disk capacity</dt><dd>{{Monitoring.Capacity}}</dd>{{/if}}
        {{#if Monitoring.FileSystem}}<dt>File system</dt><dd>{{Monitoring.FileSystem}}</dd>{{/if}}
        <dt>Observed</dt><dd>{{Monitoring.Observed}}</dd><dt>Raised</dt><dd>{{Monitoring.Raised}}</dd>
        </dl>
        """ + ReportDetails;

    private const string SensorReport = """
        <h3>Synthetic sensor alert</h3>
        <p><strong>{{Sensor.Name}}</strong> · {{Sensor.Protocol}} · {{Sensor.Availability}}</p>
        <dl>
        {{#if Sensor.Tenant}}<dt>Tenant</dt><dd>{{Sensor.Tenant}}</dd>{{/if}}
        {{#if Sensor.Target}}<dt>Target</dt><dd>{{Sensor.Target}}</dd>{{/if}}
        <dt>Probe location</dt><dd>{{Sensor.Location}}</dd>
        <dt>Failure condition</dt><dd>{{Sensor.Condition}}</dd><dt>Status</dt><dd>{{Sensor.Status}}</dd>
        <dt>Consecutive failures</dt><dd>{{Sensor.Consecutive}}{{#if Sensor.Threshold}} · threshold {{Sensor.Threshold}}{{/if}}</dd>
        {{#if Sensor.Interval}}<dt>Check interval</dt><dd>{{Sensor.Interval}}</dd>{{/if}}
        {{#if Sensor.Response}}<dt>Response time</dt><dd>{{Sensor.Response}}</dd>{{/if}}
        {{#if Sensor.HttpStatus}}<dt>HTTP status</dt><dd>{{Sensor.HttpStatus}}</dd>{{/if}}
        {{#if Sensor.DnsAnswers}}<dt>DNS answers</dt><dd>{{Sensor.DnsAnswers}}</dd>{{/if}}
        {{#if Sensor.CertificateExpiry}}<dt>Certificate expires</dt><dd>{{Sensor.CertificateExpiry}}</dd>{{/if}}
        <dt>Observed</dt><dd>{{Sensor.Observed}}</dd>
        </dl>
        """ + ReportDetails;

    private const string ExecutionReport = """
        <h3>Execution failure report</h3>
        <p><strong>{{DefinitionName}}</strong> · {{SourceKind}} · {{SourceOutcome}}</p>
        <p>{{TargetSummary}}</p>
        <dl><dt>Execution</dt><dd>{{ExecutionId}}</dd>
        {{#if RequestReference}}<dt>Origin</dt><dd>{{RequestReference}} — {{RequestTitle}}</dd>{{/if}}
        {{#if OriginAttempt}}<dt>Source attempt</dt><dd>{{OriginAttempt}}</dd>{{/if}}
        <dt>Started</dt><dd>{{StartedAtUtc}}</dd><dt>Completed</dt><dd>{{CompletedAtUtc}}</dd>
        <dt>Duration</dt><dd>{{Duration}}</dd><dt>Evidence</dt><dd>{{EvidenceState}}</dd></dl>
        {{#if Failures}}<h4>Failed steps</h4>
        {{#each Failures}}<p><strong>{{Name}}</strong> · {{Targets}} · {{Outcome}} · exit code {{ExitCode}}</p>
        {{#if Reason}}<p>{{Reason}}</p>{{/if}}{{#if ErrorExcerpt}}<pre>{{ErrorExcerpt}}</pre>{{/if}}{{/each}}{{/if}}
        {{#if Omitted}}<p>{{Omitted}}</p>{{/if}}
        """ + ReportDetails;

    private const string ReportDetails = """
        {{#if AiInvestigation}}<h4>AI investigation</h4><pre>{{AiInvestigation}}</pre>{{/if}}
        {{#if Recovery}}<h4>Recovery</h4><pre>{{Recovery}}</pre>{{/if}}
        {{#if Links}}<h4>Source links</h4><ul>{{#each Links}}<li><a href="{{Url}}">{{Label}}</a></li>{{/each}}</ul>{{/if}}
        """;

    private sealed record SourceReport(string Id, string Name, string[] Sources, string Schema, string Subject, string Html)
    {
        public IncidentPresentationReference Presentation => Reference(Id, 1, Subject, Html, "", Sources, schema: Schema);
        public IncidentPresentationReference ActionablePresentation =>
            Reference(Id, 2, AlertSubject, Html, "", Sources, schema: Schema);
    }

    private const string AlertSubject = "{{AlertHeadline}}";

    private static readonly SourceReport[] SourceReports =
    [
        new(AutomationTraceContract.MonitoringReportTemplate, "Infrastructure monitoring report", ["alert", "monitoring"],
            AutomationTraceContract.AlertContextVersion, "Infrastructure monitoring alert", MonitoringReport),
        new(AutomationTraceContract.SensorReportTemplate, "Synthetic sensor report", ["sensor"],
            AutomationTraceContract.AlertContextVersion, "Synthetic sensor alert", SensorReport),
        new(AutomationTraceContract.ExecutionReportTemplate, "Execution failure report", ["job", "request", "script"],
            AutomationTraceContract.ContextVersion, DefaultSubject, ExecutionReport)
    ];

    private static void AddSourceEvidence(Dictionary<string, object?> model, AutomationIncidentContext context)
    {
        if (context.Monitoring is { } monitoring)
            model["Monitoring"] = new Dictionary<string, object?>
            {
                ["Tenant"] = monitoring.Tenant, ["Client"] = monitoring.Client, ["Hostname"] = monitoring.Hostname,
                ["Rule"] = monitoring.Rule, ["Severity"] = monitoring.Severity, ["State"] = monitoring.State,
                ["Metric"] = monitoring.Metric, ["Resource"] = monitoring.Resource,
                ["Value"] = monitoring.DisplayValue ?? monitoring.MeasuredValue?.ToString(CultureInfo.InvariantCulture),
                ["Breach"] = monitoring.BreachCondition, ["Recovery"] = monitoring.RecoveryCondition,
                ["Capacity"] = FormatDiskCapacity(monitoring.Disk),
                ["FileSystem"] = monitoring.Disk?.FileSystem,
                ["Observed"] = FormatTime(monitoring.ObservedAtUtc), ["Raised"] = FormatTime(monitoring.RaisedAtUtc)
            };
        if (context.Sensor is { } sensor)
            model["Sensor"] = new Dictionary<string, object?>
            {
                ["Tenant"] = sensor.Tenant, ["Name"] = sensor.SensorName, ["Protocol"] = sensor.Protocol,
                ["Target"] = sensor.TargetLabel, ["Location"] = sensor.ProbeLocation, ["Availability"] = sensor.Availability,
                ["Status"] = sensor.Status, ["Consecutive"] = sensor.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture),
                ["Threshold"] = sensor.FailureThreshold?.ToString(CultureInfo.InvariantCulture),
                ["Interval"] = sensor.CheckIntervalSeconds is { } seconds ? $"{seconds.ToString(CultureInfo.InvariantCulture)} s" : null,
                ["Condition"] = sensor.FailureCondition, ["Observed"] = FormatTime(sensor.ObservedAtUtc),
                ["Response"] = sensor.ResponseMilliseconds is { } response ? $"{response.ToString("0.###", CultureInfo.InvariantCulture)} ms" : null,
                ["HttpStatus"] = sensor.HttpStatus?.ToString(CultureInfo.InvariantCulture),
                ["DnsAnswers"] = sensor.DnsAnswers?.ToString(CultureInfo.InvariantCulture),
                ["CertificateExpiry"] = FormatTime(sensor.CertificateExpiresAtUtc)
            };
    }

    private static string? FormatDiskCapacity(IncidentDiskEvidence? disk)
    {
        if (disk is not { TotalBytes: > 0 } || disk.FreeBytes > disk.TotalBytes) return null;

        var (unit, divisor) = disk.TotalBytes switch
        {
            >= 1UL << 50 => ("PiB", 1UL << 50),
            >= 1UL << 40 => ("TiB", 1UL << 40),
            >= 1UL << 30 => ("GiB", 1UL << 30),
            _ => ("MiB", 1UL << 20)
        };
        var free = FormatCapacityAmount(disk.FreeBytes, divisor);
        var total = FormatCapacityAmount(disk.TotalBytes, divisor);
        var percentFree = 100m * disk.FreeBytes / disk.TotalBytes;
        return FormattableString.Invariant($"{free} {unit} free / {total} {unit} total. {percentFree:0.##}% free / {100m - percentFree:0.##}% used.");
    }

    private static string FormatCapacityAmount(ulong bytes, ulong divisor)
    {
        var scaled = (decimal)bytes / divisor;
        return scaled is > 0 and < 0.005m ? "<0.01" : scaled.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string? FormatTime(DateTimeOffset? value) => value?.ToString("u", CultureInfo.InvariantCulture);
}
