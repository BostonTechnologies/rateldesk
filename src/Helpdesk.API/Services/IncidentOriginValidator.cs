using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using Helpdesk.Infrastructure.Pairing;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.ServiceIdentity;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Pairing;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.API.Services;

public sealed record IncidentOriginValidation(Request? Request = null, IResult? Error = null);
public sealed class IncidentOriginValidator(HelpdeskDbContext db, IServicePrincipalRegistry services, IServicePublicSettingsResolver settings)
{
    public async Task<IncidentOriginValidation> ValidateAsync(ClaimsPrincipal principal, AuthorizedIncidentSource approved,
        AutomationIncidentContext context, CancellationToken ct)
    {
        var service = await services.ResolvePrincipalAsync(principal, ServiceIdentityScopes.IncidentCreate, ct);
        if (service?.MappingId is not { } mappingId) return Fail(403, "presentation-peer-unavailable");
        if (await ValidatePeerLinksAsync(service, approved, context, ct) is { } linkError)
            return new(Error: linkError);
        var jobRun = context.JobExecution?.RunId ?? (context.SourceKind != "script" ? context.ExecutionId : null);
        var jobDefinition = context.JobExecution?.DefinitionId ?? (context.SourceKind != "script" ? context.Definition?.Id : null);
        if (context.Origin is not { } origin) return new();
        var local = (await settings.ResolveAsync(ct)).Identity;
        if (origin.SourceInstanceId != local.InstanceId || origin.Organization.Id != approved.Organization.Id)
            return Fail(403, "origin-context-rejected");
        var request = await db.Requests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == origin.Request.Id && x.OrganizationId == approved.Organization.Id, ct);
        var task = await db.RequestTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == origin.Task.Id && x.RequestId == origin.Request.Id && x.OrganizationId == approved.Organization.Id, ct);
        if (request is null || task is null) return Fail(422, "origin-unavailable");
        if (task.OrchestrationPeerInstanceId != service.PeerInstanceId || task.OrchestrationLinkId != mappingId.ToString("D"))
            return Fail(403, "origin-peer-rejected");
        var snapshot = task.AutomationOriginJson;
        var nativeRequest = task.OrchestrationExternalRequestId;
        var nativeRun = task.OrchestrationExternalRunId ?? task.OrchestratorExecutionId;
        var definition = task.OrchestrationJobDefinitionId ?? task.OrchestrationRequestDefinitionId;
        if (task.AutomationAttemptCorrelationId != origin.AttemptId)
        {
            snapshot = null;
            try
            {
                using var history = JsonDocument.Parse(task.AutomationAttemptHistoryJson ?? "[]");
                foreach (var attempt in history.RootElement.EnumerateArray())
                {
                    if (Get(attempt, "AutomationAttemptCorrelationId") != origin.AttemptId) continue;
                    snapshot = Get(attempt, "AutomationOriginJson"); nativeRequest = Get(attempt, "OrchestrationExternalRequestId");
                    nativeRun = Get(attempt, "OrchestrationExternalRunId") ?? Get(attempt, "OrchestratorExecutionId");
                    definition = Get(attempt, "OrchestrationJobDefinitionId") ?? Get(attempt, "OrchestrationRequestDefinitionId");
                    if (Get(attempt, "OrchestrationPeerInstanceId") != service.PeerInstanceId || Get(attempt, "OrchestrationLinkId") != mappingId.ToString("D"))
                        return Fail(403, "origin-peer-rejected");
                    break;
                }
            }
            catch (JsonException) { return Fail(422, "origin-history-unavailable"); }
        }
        if (snapshot is null || snapshot != JsonSerializer.Serialize(origin, AutomationTraceValidation.Json)) return Fail(403, "origin-attempt-rejected");
        // The pre-dispatch snapshot proves the source attempt. The accepted acknowledgement/callback proves the exact native run.
        // A report racing that acknowledgement defers without an incident, false relation or invented execution binding.
        if (nativeRequest is null || nativeRun is null) return Fail(409, "origin-admission-pending");
        if (nativeRequest != context.NativeRequestId || nativeRun != jobRun || definition != jobDefinition)
            return Fail(403, "origin-execution-rejected");
        return new(request);
    }

    public async Task<IResult?> ValidatePreviewLinksAsync(ClaimsPrincipal principal, AuthorizedIncidentSource approved,
        IncidentTemplatePreviewRequest input, CancellationToken ct)
    {
        if (input.Context.Links.Count == 0) return null;
        var scope = input.Presentation.Mode == "standard" ? ServiceIdentityScopes.IncidentReceipts : ServiceIdentityScopes.IncidentTemplates;
        var service = await services.ResolvePrincipalAsync(principal, scope, ct);
        return service is null ? IncidentReceiverContract.Problem(403, "presentation-peer-unavailable") :
            await ValidatePeerLinksAsync(service, approved, input.Context, ct);
    }

    public async Task<AutomationIncidentContext> ForPresentationAsync(AutomationIncidentContext context, CancellationToken ct)
    {
        if (context.Origin is not { Links.Count: > 0 } origin) return context;
        var local = (await settings.ResolveAsync(ct)).Identity;
        var web = CanonicalWebBase(local.WebBaseUrl);
        var id = Uri.EscapeDataString(origin.Request.Id);
        var links = origin.Links.Where(link => web is not null && origin.SourceInstanceId == local.InstanceId &&
            link.Url == (link.Kind switch
            {
                "source-request" => web + "/requests/" + id,
                "source-portal" => web + "/self-service/my-requests/" + id,
                _ => null
            })).ToArray();
        return context with { Origin = origin with { Links = links } };
    }

    private async Task<IResult?> ValidatePeerLinksAsync(ServicePrincipalRegistration service, AuthorizedIncidentSource approved,
        AutomationIncidentContext context, CancellationToken ct)
    {
        var connection = await db.Set<SystemConnection>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == service.MappingId && x.State == "connected", ct);
        var pair = connection is null ? null : await db.Set<SystemPair>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == connection.PairId && x.State == "paired", ct);
        if (pair is null) return IncidentReceiverContract.Problem(403, "presentation-peer-unavailable");
        var peer = SystemPairingService.Read<PairingMetadata>(pair.PeerJson);
        if (peer.InstallationId != service.PeerInstanceId || peer.ProducerInstanceId != approved.Source.SourceInstanceId.ToString("D"))
            return IncidentReceiverContract.Problem(403, "presentation-peer-unavailable");
        if (context.Links.Count == 0) return null;
        var web = CanonicalWebBase(peer.WebOrigin);
        if (web is null || !int.TryParse(service.PeerTenantId, NumberStyles.None, CultureInfo.InvariantCulture, out var tenant) || tenant <= 0)
            return IncidentReceiverContract.Problem(403, "presentation-link-rejected");
        var tenantId = tenant.ToString(CultureInfo.InvariantCulture);
        var run = context.JobExecution?.RunId ?? (context.SourceKind != "script" ? context.ExecutionId : null);
        var definition = context.JobExecution?.DefinitionId ?? (context.SourceKind != "script" ? context.Definition?.Id : null);
        return context.Links.All(link => link.Kind switch
        {
            "flow-run" => link.Url == $"{web}/flows?tenantId={tenantId}&run={context.FlowRunId}",
            "native-request" => context.NativeRequestId is { } id && link.Url == $"{web}/requests?search={id}",
            "job-run" => PositiveId(definition) && PositiveId(run) && link.Url == $"{web}/jobs/{definition}/runs/{run}",
            "monitoring-client" or "monitoring-occurrence" or "sensor" => AllowsAlertLink(link, context, web, tenantId),
            _ => false
        }) ? null : IncidentReceiverContract.Problem(403, "presentation-link-rejected");
    }

    private static string? CanonicalWebBase(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? value.TrimEnd('/') : null;

    private static bool PositiveId(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        && id.ToString(CultureInfo.InvariantCulture) == value;

    private static bool AllowsAlertLink(AutomationLink link, AutomationIncidentContext context, string publicWeb, string tenantId)
    {
        if (context.SchemaVersion != AutomationTraceContract.AlertContextVersion) return false;
        var route = link.Kind switch
        {
            "monitoring-client" when context.Monitoring is not null => $"/clients?tenantId={tenantId}&clientId=",
            "monitoring-occurrence" when context.Monitoring is not null || context.Sensor is not null => $"/monitoring?tenantId={tenantId}&alert=",
            "sensor" when context.Sensor is not null => $"/sensors?tenantId={tenantId}&sensorId=",
            _ => null
        };
        if (route is null) return false;
        var prefix = publicWeb + route;
        if (link.Url.Length != prefix.Length + 36 || !link.Url.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(link.Url.AsSpan(prefix.Length), "D", out var id) || id == Guid.Empty)
            return false;
        var expected = link.Kind switch
        {
            "sensor" => context.Definition?.Id,
            "monitoring-occurrence" => context.AlertSource?.OccurrenceId,
            _ => context.AlertSource?.ClientId
        };
        return expected == id.ToString("D") || context.AlertSource is null && link.Kind != "sensor";
    }

    private static string? Get(JsonElement element, string key) => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static IncidentOriginValidation Fail(int status, string code) => new(Error: IncidentReceiverContract.Problem(status, code));
}
