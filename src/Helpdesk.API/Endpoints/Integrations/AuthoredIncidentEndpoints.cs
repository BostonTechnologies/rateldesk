using AutomationTrace.Contracts;
using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.API.Services;

namespace Helpdesk.API.Endpoints.Integrations;

internal static class AuthoredIncidentEndpoints
{
    private const string Prefix = "/api/v1/integrations/netratel";
    private const string CreatePath = "/authored-incidents";
    private const string PreviewPath = "/authored-preview";

    internal static void MapAuthoredIncidentEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/authored-capabilities", async (HttpContext http, IncidentReceiver receiver, CancellationToken ct) =>
        {
            IncidentReceiverContract.TrySource(http.Request.Headers, out var source);
            var approved = await receiver.ResolveAuthoredAsync(http.User, source, ct);
            if (approved is null) return Denied();
            if (await receiver.ReceiverIdAsync(ct) is not { } id)
                return IncidentReceiverContract.Problem(503, "receiver-not-initialized");
            var root = http.Request.PathBase + Prefix;
            return Results.Ok(new AuthoredIncidentCapabilities(AuthoredIncidentContract.Version, AutomationTraceContract.AlertContextVersion,
                id.ToString("D"), source.ToString("D"), approved.Source.SourceNamespaceId.ToString("D"),
                approved.Organization.Id, approved.Customer.Id, root + CreatePath, root + PreviewPath,
                IncidentReceiverContract.KeyHeader, IncidentReceiverContract.SourceHeader));
        }).WithName("GetAuthoredIncidentCapabilities")
            .WithSummary("Check the paired source's permission to send NetRatel-authored reports.")
            .WithMetadata(new QueueAwareEndpoint());

        group.MapPost(PreviewPath, async (HttpContext http, IncidentReceiver receiver, IncidentOriginValidator origins, CancellationToken ct) =>
        {
            IncidentReceiverContract.TrySource(http.Request.Headers, out var source);
            var approved = await receiver.ResolveAuthoredAsync(http.User, source, ct);
            if (approved is null) return Denied();
            if (await ReadAsync(http.Request, ct) is not { } report) return Rejected();
            var dto = report.Target;
            if (dto.OrganizationId != approved.Organization.Id || dto.CustomerId != approved.Customer.Id)
                return IncidentReceiverContract.Problem(403, "target-not-authorized");
            if (report.GroupId is { } groupId && await receiver.ValidateQueueAsync(approved, groupId, dto.AssignedToId, ct) is { } queueError)
                return queueError;
            if (await receiver.ValidateSelectionAsync(report.GroupId is null ? dto.AssignedToId : null,
                IncidentReceiverContract.Categories(dto.CategoryIds), approved, ct) is { } error)
                return error;
            var check = await origins.ValidateAsync(http.User, approved, report.Trace.Context, ct);
            return check.Error ?? Results.Ok(report.RenderWithValidatedLinks());
        }).Accepts<AuthoredIncidentCreate>("application/json").WithName("PreviewAuthoredIncident")
            .WithSummary("Validate customer and staff content and the approved destination without creating an incident.")
            .WithMetadata(new QueueAwareEndpoint());

        group.MapPost(CreatePath, async (HttpContext http, CancellationToken ct) =>
        {
            IncidentReceiverContract.TrySource(http.Request.Headers, out var source);
            if (!IncidentReceiverContract.TryKey(http.Request.Headers, out var key))
                return IncidentReceiverContract.Problem(400, "invalid-integration-headers");
            if (await ReadAsync(http.Request, ct) is not { } report) return Rejected();
            return await IncidentReceiver.ExecuteCreateAsync(http.RequestServices, http.User, source, key, report.Target, http, ct,
                authored: report);
        }).Accepts<AuthoredIncidentCreate>("application/json").WithName("CreateAuthoredIncident")
            .WithSummary("Commit an approved NetRatel report and incident atomically under the supplied idempotency key.")
            .WithMetadata(new QueueAwareEndpoint());
    }

    private static async Task<AuthoredIncidentPresentation?> ReadAsync(HttpRequest request, CancellationToken ct) =>
        AuthoredIncidentPresentation.Prepare(await AutomationIncidentEndpoints.ReadAsync<AuthoredIncidentCreate>(
            request, ct, AuthoredIncidentJson.Default.AuthoredIncidentCreate));

    private static IResult Denied() => IncidentReceiverContract.Problem(403, "authored-reports-not-approved");
    private static IResult Rejected() => IncidentReceiverContract.Problem(422, "invalid-authored-incident");
}
