using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutomationTrace;
using AutomationTrace.Contracts;
using Helpdesk.Infrastructure.EmailTemplates;
using Helpdesk.Shared.DTOs.Incident;
using Helpdesk.Shared.Models;

namespace Helpdesk.API.Services;

/// <summary>The only path from an untrusted v4 envelope to a renderable incident.</summary>
public sealed class AuthoredIncidentPresentation
{
    private readonly AuthoredIncidentCreate input;
    private readonly string primary;
    private readonly string staff;

    private AuthoredIncidentPresentation(AuthoredIncidentCreate normalized, string primary, string staff)
    {
        input = normalized;
        this.primary = primary;
        this.staff = staff;
    }

    internal string? GroupId => input.AssignedSupportGroupId;
    internal AutomationIncidentCreate Trace => new(input.ContractVersion, input.Target, input.Presentation, input.Context);
    internal string Fingerprint => Hash(JsonSerializer.SerializeToUtf8Bytes(input, AuthoredIncidentJson.Default.AuthoredIncidentCreate));
    internal CreateIncidentDto Target => new()
    {
        OrganizationId = input.Target.OrganizationId, CustomerId = input.Target.CustomerId,
        AssignedToId = input.Target.AssignedToId, CategoryIds = input.Target.CategoryIds.Select(Guid.Parse).ToList(),
        Priority = (TicketPriority)input.Target.Priority, Title = input.Report.Subject, Description = input.Report.PrimaryText
    };

    // Run only after IncidentOriginValidator proves the authenticated peer, tenant, route and exact IDs.
    internal IncidentTemplatePreview RenderWithValidatedLinks()
    {
        var links = input.Context.Links;
        var html = staff;
        var text = input.Report.StaffText;
        if (links.Count != 0)
        {
            html += "<h3>Source links</h3><ul>" + string.Concat(links.Select(link =>
                $"<li><a href=\"{WebUtility.HtmlEncode(link.Url)}\" target=\"_blank\" rel=\"noopener noreferrer\">{WebUtility.HtmlEncode(link.Label)}</a></li>")) + "</ul>";
            text += "\n\nSource links\n" + string.Join('\n', links.Select(link => $"{link.Label} — {link.Url}"));
        }
        return new(input.Report.Subject, input.Report.PrimaryText, html, text, input.Presentation)
        {
            PrimaryHtml = primary, StaffLinks = links
        };
    }

    internal static AuthoredIncidentPresentation? Prepare(AuthoredIncidentCreate? body)
    {
        if (body?.ContractVersion != AuthoredIncidentContract.Version ||
            body.AssignedSupportGroupId is { } group && !IncidentQueueContract.ValidGroupId(group) ||
            !ValidTarget(body.Target) || !ValidSource(body.Context) || !ValidPin(body.Presentation, body.Context.SourceKind))
            return null;

        var report = body.Report;
        if (report is null || report.EvidenceDigest != EvidenceDigest(body.Context) ||
            !AutomationTraceValidation.Text(report.Subject, AuthoredIncidentContract.MaximumSubject) ||
            !AuthoredReportHtml.SafeText(report.Subject) ||
            !AuthoredReportHtml.TrySanitize(report.PrimaryHtml, report.PrimaryText, out var primary) ||
            !AuthoredReportHtml.TrySanitize(report.StaffHtml, report.StaffText, out var staff))
            return null;
        var trace = AutomationTraceValidation.Normalize(new(body.ContractVersion, body.Target, body.Presentation, body.Context));
        return new(body with { Target = trace.Target }, primary, staff);
    }

    internal static string EvidenceDigest(AutomationIncidentContext context) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(context, AuthoredIncidentJson.Default.AutomationIncidentContext));

    internal static bool IsAuthoredReceipt(string acceptedJson)
    {
        using var result = JsonDocument.Parse(acceptedJson);
        return result.RootElement.TryGetProperty("integrationReceipt", out var receipt) &&
            receipt.TryGetProperty("contractVersion", out var version) && version.GetString() == AuthoredIncidentContract.Version;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool ValidTarget(AutomationIncidentTarget? target) => target is not null &&
        AutomationTraceValidation.Text(target.OrganizationId, 64) && AutomationTraceValidation.Text(target.CustomerId, 64) &&
        AutomationTraceValidation.Text(target.AssignedToId, 64, optional: true) && target.Priority is >= 0 and <= 3 &&
        target.CategoryIds is { Count: <= 16 } && target.CategoryIds.All(AutomationTraceValidation.GuidId);

    private static bool ValidSource(AutomationIncidentContext? context) =>
        context is { SchemaVersion: AutomationTraceContract.AlertContextVersion, SourceKind: "sensor" or "monitoring",
            AlertSource: not null, Supplement: null } && AutomationTraceValidation.Context(context) &&
        AutomationTraceValidation.GuidId(context.Definition?.Id) &&
        context.Links.All(link => AuthoredReportHtml.SafeText(link.Label));

    private static bool ValidPin(IncidentPresentationReference? pin, string kind)
    {
        var prefix = kind + ":";
        return pin is { Mode: AuthoredIncidentContract.Mode, SchemaVersion: AutomationTraceContract.AlertContextVersion } &&
            pin.TemplateId?.StartsWith(prefix, StringComparison.Ordinal) == true &&
            AutomationTraceValidation.GuidId(pin.TemplateId[prefix.Length..]) &&
            int.TryParse(pin.Revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) &&
            revision > 0 && revision.ToString(CultureInfo.InvariantCulture) == pin.Revision &&
            AutomationTraceValidation.Digest(pin.ContentDigest) && AutomationTraceValidation.Digest(pin.LayoutDigest);
    }
}

[JsonSerializable(typeof(AuthoredIncidentCreate))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict, RespectRequiredConstructorParameters = true)]
internal sealed partial class AuthoredIncidentJson : JsonSerializerContext;
