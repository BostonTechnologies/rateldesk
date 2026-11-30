using System.Net;
using System.Net.Http.Json;
using Helpdesk.Shared.DTOs.TicketQueue;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Helpdesk.Tests.Api;

[Collection("Incident receiver")]
public sealed class PairedQueueRoutingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mapping_administration_filters_candidates_and_keeps_revision_and_source_authority(bool postgres)
    {
        await using var fixture = await IncidentReceiverTests.Harness.CreateAsync(postgres, serviceIdentity: true);
        var connection = await PairingBusinessFixture.CreateAsync(fixture);
        var other = await PairingBusinessFixture.CreateAsync(fixture);
        var token = await PairingBusinessFixture.TokenAsync(fixture, connection);
        var otherToken = await PairingBusinessFixture.TokenAsync(fixture, other);
        var path = $"/api/v1/admin/system-connections/{connection.PairId}/mappings/{connection.MappingId:D}/incident-queues";
        const string receiver = "/api/v1/integrations/netratel/queues";
        const string groupId = "support-group";

        await fixture.EditAsync(db =>
        {
            db.Organizations.Add(new Organization { Id = "foreign", Name = "Unmapped organization" });
            db.SupportGroups.Add(new SupportGroup { Id = "foreign-group", OwningOrganizationId = "foreign", Name = "Synthetic foreign" });
            db.SupportGroups.Add(new SupportGroup { Id = "alternate", OwningOrganizationId = fixture.OrganizationId, Name = "Alternate group" });
            return Task.CompletedTask;
        });

        using var initial = await fixture.AdminAsync(HttpMethod.Get, path + "?q=SyN");
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.True(initial.Headers.CacheControl?.NoStore);
        var snapshot = (await initial.Content.ReadFromJsonAsync<PairedQueueRoutingDto>())!;
        Assert.Empty(snapshot.Approved);
        Assert.Equal(groupId, Assert.Single(snapshot.Candidates).Id);
        using var previouslyEmpty = await PairingBusinessFixture.SendAsync(fixture, token, HttpMethod.Get, receiver);
        Assert.Empty((await previouslyEmpty.Content.ReadFromJsonAsync<PairedQueueCandidate[]>())!);

        using var misbound = await fixture.AdminAsync(HttpMethod.Get, path.Replace(connection.PairId, other.PairId, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, misbound.StatusCode);
        using var selfApproval = await PairingBusinessFixture.SendAsync(fixture, token, HttpMethod.Put, path,
            new SavePairedQueueRoutingRequest(snapshot.Revision, [groupId]));
        Assert.Equal(HttpStatusCode.Forbidden, selfApproval.StatusCode);
        using var foreign = await fixture.AdminAsync(HttpMethod.Put, path, new SavePairedQueueRoutingRequest(snapshot.Revision, ["foreign-group"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, foreign.StatusCode);
        using var approve = await fixture.AdminAsync(HttpMethod.Put, path, new SavePairedQueueRoutingRequest(snapshot.Revision, [groupId]));
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        using var staleWriter = await fixture.AdminAsync(HttpMethod.Put, path, new SavePairedQueueRoutingRequest(snapshot.Revision, []));
        Assert.Equal(HttpStatusCode.Conflict, staleWriter.StatusCode);

        using var discovered = await PairingBusinessFixture.SendAsync(fixture, token, HttpMethod.Get, receiver + "?q=THEtic");
        Assert.Equal(groupId, Assert.Single((await discovered.Content.ReadFromJsonAsync<PairedQueueCandidate[]>())!).Id);
        using var otherSource = await PairingBusinessFixture.SendAsync(fixture, otherToken, HttpMethod.Get, receiver);
        Assert.Empty((await otherSource.Content.ReadFromJsonAsync<PairedQueueCandidate[]>())!);

        await fixture.EditAsync(async db => (await db.SupportGroups.SingleAsync(group => group.Id == groupId)).IsEnabled = false);
        using var staleApproval = await fixture.AdminAsync(HttpMethod.Get, path);
        var saved = (await staleApproval.Content.ReadFromJsonAsync<PairedQueueRoutingDto>())!;
        Assert.Equal("alternate", Assert.Single(saved.Candidates).Id);
        var stale = Assert.Single(saved.Approved);
        Assert.Equal(groupId, stale.Id);
        Assert.False(stale.Eligible);
        using var revoke = await fixture.AdminAsync(HttpMethod.Put, path, new SavePairedQueueRoutingRequest(saved.Revision, []));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var reloaded = await fixture.AdminAsync(HttpMethod.Get, path);
        Assert.Empty((await reloaded.Content.ReadFromJsonAsync<PairedQueueRoutingDto>())!.Approved);
    }
}
