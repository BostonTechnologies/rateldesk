using System.Text.Json.Serialization;

namespace AutomationTrace.Contracts;

// New envelope. The existing v1/v2 context and v2/v3 create contracts remain closed.
public static class AuthoredIncidentContract
{
    public const string Version = "rateldesk.incident-create.v4";
    public const string Mode = "netratel";
    public const string Scope = "rateldesk.incident-reports.create";
    public const int MaximumSubject = 256;
    public const int MaximumHtml = 16_384;
    public const int MaximumText = 12_000;
    public const int MaximumElements = 512;
    public const int MaximumDepth = 12;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthoredIncidentReport(string Subject, string PrimaryHtml, string PrimaryText,
    string StaffHtml, string StaffText, string EvidenceDigest);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthoredIncidentCreate(string ContractVersion, string? AssignedSupportGroupId,
    AutomationIncidentTarget Target, IncidentPresentationReference Presentation, AutomationIncidentContext Context,
    AuthoredIncidentReport Report);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthoredIncidentCapabilities(string ContractVersion, string SchemaVersion,
    string ReceiverInstanceId, string SourceInstanceId, string SourceNamespaceId, string OrganizationId, string CustomerId,
    string CreatePath, string PreviewPath, string KeyHeader, string SourceHeader);
