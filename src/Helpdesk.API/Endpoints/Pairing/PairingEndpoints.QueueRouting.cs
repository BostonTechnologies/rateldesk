using System.Data;
using Helpdesk.API.Authentication;
using Helpdesk.API.Endpoints.Integrations;
using Helpdesk.API.Services;
using Helpdesk.Infrastructure.Pairing;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.ServiceIdentity;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.DTOs.TicketQueue;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Pairing;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.API.Endpoints.Pairing;

public static partial class PairingEndpoints
{
    private static void MapQueueRouting(RouteGroupBuilder admin)
    {
        const string path = "/{pairId}/mappings/{mappingId:guid}/incident-queues";
        admin.MapGet(path, (string pairId, Guid mappingId, string? q, string? id, int? take,
            HttpContext http, HelpdeskDbContext db, PairingAuthority authority, CancellationToken ct) => RunAsync(http, async () =>
        {
            await QueueAdministratorAsync(http, ct);
            if (q?.Length > 200 || q?.Any(char.IsControl) == true ||
                id is not null && !IncidentQueueContract.ValidGroupId(id) || take is < 1 or > 100)
                throw new PairingFailure("invalid_queue_search", "Enter a support group name to search.", 400);
            var source = await QueueSourceAsync(db, authority, pairId, mappingId, ct);
            var eligible = TicketQueueAssignment.Destinations(db, source.OrganizationId).AsNoTracking();
            var approvedIds = await db.IncidentReceiverQueueRoutes.AsNoTracking()
                .Where(route => route.SourceNamespaceId == source.SourceNamespaceId)
                .Select(route => route.SupportGroupId).OrderBy(groupId => groupId).ToArrayAsync(ct);
            var approvedGroups = await eligible.Where(queue => approvedIds.Contains(queue.Id))
                .ToDictionaryAsync(queue => queue.Id, queue => queue.Name, ct);
            // Once coverage is gone, an external group's name is no longer exposed.
            var localGroups = await db.SupportGroups.AsNoTracking()
                .Where(queue => queue.OwningOrganizationId == source.OrganizationId && approvedIds.Contains(queue.Id))
                .ToDictionaryAsync(queue => queue.Id, queue => queue.Name, ct);
            var approved = approvedIds.Select(groupId => approvedGroups.TryGetValue(groupId, out var name)
                    ? new PairedQueueApproval(groupId, name, true)
                    : new PairedQueueApproval(groupId, localGroups.GetValueOrDefault(groupId), false))
                .OrderBy(queue => queue.Name, StringComparer.OrdinalIgnoreCase).ThenBy(queue => queue.Id, StringComparer.Ordinal).ToArray();

            if (id is not null) eligible = eligible.Where(queue => queue.Id == id);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var text = q.Trim().ToLowerInvariant();
                eligible = eligible.Where(queue => queue.Name.ToLower().Contains(text));
            }
            var limit = take ?? 25;
            var candidates = await eligible.OrderBy(queue => queue.Name).ThenBy(queue => queue.Id).Take(limit + 1)
                .Select(queue => new PairedQueueCandidate(queue.Id, queue.Name)).ToArrayAsync(ct);
            return Results.Ok(new PairedQueueRoutingDto(source.Revision, approved, candidates.Take(limit).ToArray(), candidates.Length > limit));
        })).WithName("GetPairedIncidentQueueRouting").Produces<PairedQueueRoutingDto>();

        admin.MapPut(path, (string pairId, Guid mappingId, HttpContext http, HelpdeskDbContext db,
            PairingAuthority authority, TimeProvider time, CancellationToken ct) => RunAsync(http, async () =>
        {
            var actor = await QueueAdministratorAsync(http, ct);
            var request = await ReadAsync<IncidentReceiverSourceEndpoints.ChangeQueueRoutes>(http.Request, ct);
            if (!IncidentReceiverSourceEndpoints.ValidQueueRoutes(request))
                throw new PairingFailure("invalid_queue_routes", "Select up to 100 distinct support groups.", 400);
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var source = await QueueSourceAsync(db, authority, pairId, mappingId, ct);
            if (source.Revision != request.ExpectedRevision)
                throw new PairingFailure("source_revision_conflict", "The saved approvals changed. Reload them before saving.", 409);
            var result = await IncidentReceiverSourceEndpoints.SetQueueRoutesAsync(db, source, request.SupportGroupIds, actor, time, ct);
            if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status422UnprocessableEntity })
                throw new PairingFailure("queue_no_longer_eligible", "One or more selected groups are no longer eligible. Reload approvals and review the selection.", 422);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return result;
        })).Accepts<SavePairedQueueRoutingRequest>("application/json").WithName("SetPairedIncidentQueueRouting");
    }

    private static async Task<string> QueueAdministratorAsync(HttpContext http, CancellationToken ct) =>
        (await http.RequestServices.GetRequiredService<IIntegrationCredentialOwnerResolver>().ResolveAsync(http.User, ct))?.UserId
        ?? throw new PairingFailure("owner_administration_required", "Sign in as an administrator to manage incident queues.", 403);

    private static async Task<IncidentReceiverSource> QueueSourceAsync(HelpdeskDbContext db, PairingAuthority authority,
        string pairId, Guid mappingId, CancellationToken ct)
    {
        var connection = await db.Set<SystemConnection>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == mappingId && row.PairId == pairId && row.State != "deleted", ct)
            ?? throw new PairingFailure("queue_mapping_missing", "This connection mapping is no longer available. Refresh System Connections.", 404);
        var pair = await db.Set<SystemPair>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == pairId && row.State == "paired" && row.Generation == connection.PairGeneration, ct);
        var mapping = SystemPairingService.Read<PairingMapping>(connection.MappingJson);
        var peer = pair is null ? null : SystemPairingService.Read<PairingMetadata>(pair.PeerJson);
        if (connection.State != "connected" || connection.InboundPrincipalId is not { } principalId ||
            mapping.Id != mappingId.ToString("D") || mapping.PairId != pairId || !mapping.CreateIncidents ||
            peer is not { Product: "netratel" } || !Guid.TryParseExact(peer.ProducerInstanceId, "D", out var producer) ||
            !await authority.BusinessUsableAsync(mappingId, ServiceIdentityScopes.IncidentCreate, ct))
            throw new PairingFailure("queue_mapping_inactive", "Save an active NetRatel connection with Create incidents enabled to manage its queues.", 409);

        var principal = await db.Set<ServicePrincipalRegistration>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == principalId && row.Status == "active" && row.MappingId == mappingId &&
            row.MappingRevision == connection.Revision && row.PeerInstanceId == peer.InstallationId &&
            row.PeerTenantId == mapping.NetRatelTenantId && row.SourceInstanceId == producer &&
            row.OrganizationId == mapping.RatelDeskOrganizationId, ct);
        if (principal?.SourceNamespaceId is not { } namespaceId ||
            !ServicePrincipalRegistry.ReadArray(principal.AllowedScopesJson).Contains(ServiceIdentityScopes.IncidentCreate, StringComparer.Ordinal) ||
            !ServicePrincipalRegistry.ReadArray(principal.CustomerIdsJson).Contains(mapping.RatelDeskCustomerId, StringComparer.Ordinal))
            throw StaleQueueSource();

        var bindingId = principalId.ToString("N");
        return await db.IncidentReceiverSources.SingleOrDefaultAsync(source =>
            source.SourceNamespaceId == namespaceId && source.IsEnabled && source.SourceInstanceId == producer &&
            source.OrganizationId == mapping.RatelDeskOrganizationId && source.CustomerId == mapping.RatelDeskCustomerId &&
            db.IncidentReceiverPrincipalBindings.Any(binding => binding.SourceNamespaceId == namespaceId &&
                binding.PrincipalKind == "service_principal" && binding.PrincipalId == bindingId && binding.IsEnabled), ct)
            ?? throw StaleQueueSource();
    }

    private static PairingFailure StaleQueueSource() =>
        new("queue_source_unavailable", "The current incident receiver authorization could not be verified. Review this mapping and test the connection.", 409);
}
