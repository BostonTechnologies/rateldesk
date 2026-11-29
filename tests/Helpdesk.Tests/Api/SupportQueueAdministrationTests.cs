using System.Net;
using System.Net.Http.Json;
using Helpdesk.Shared.Auth;
using Helpdesk.Shared.DTOs.SupportNotifications;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;

namespace Helpdesk.Tests.Api;

public sealed class SupportQueueAdministrationTests
{
    private const string Groups = "api/v1/support/groups/";
    private const string Subscriptions = "api/v1/support/notification-subscriptions/";
    private const string Coverage = "api/v1/support/coverage/";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owned_group_rule_reconciles_through_the_api_with_stable_identity(bool postgres)
    {
        await using var harness = await RequestLiveProgressTests.Harness.CreateAsync(postgres);
        await harness.WithDbAsync(async db =>
        {
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignment
            {
                UserId = "requester", OrganizationId = "live-org", RoleKey = ScopedRoleCatalog.TenantAdministrator
            });
            await db.SaveChangesAsync();
        });
        using var client = (await harness.ClientsAsync("requester")).CreateClient("HelpdeskApi");

        using var created = await client.PostAsJsonAsync(Groups, new CreateSupportGroupDto
            { OwningOrganizationId = "live-org", Name = "Gardening" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var group = Assert.IsType<SupportGroupDto>(await created.Content.ReadFromJsonAsync<SupportGroupDto>());
        Assert.True(group.NotifyMembersOnAssignment);
        Assert.True(group.AssignmentNotificationsActive);
        var rule = await SingleRuleAsync(client, "live-org");
        Assert.Equal(group.Id, rule.RecipientId);
        Assert.True(rule.IsEffective);

        using var repeated = await client.PostAsJsonAsync(Subscriptions, Rule("live-org", group.Id));
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(rule.Id, (await repeated.Content.ReadFromJsonAsync<SupportNotificationSubscriptionDto>())?.Id);
        using var crossOrganization = await client.PostAsJsonAsync(Subscriptions, Rule("unrelated", group.Id));
        Assert.Equal(HttpStatusCode.BadRequest, crossOrganization.StatusCode);

        using var disabled = await client.PutAsJsonAsync(Subscriptions + rule.Id, new UpdateSupportNotificationSubscriptionDto
        {
            CustomerOrganizationId = "live-org", RecipientId = group.Id,
            EventType = SupportNotificationEventType.TicketAssignedToSupportGroup, IsEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.False((await SingleRuleAsync(client, "live-org")).IsEffective);
        var oldClient = new UpdateSupportGroupDto { OwningOrganizationId = "live-org", Name = "Gardening renamed" };
        using var edit = await client.PutAsJsonAsync(Groups + group.Id, oldClient);
        Assert.False((await edit.Content.ReadFromJsonAsync<SupportGroupDto>())?.NotifyMembersOnAssignment);
        Assert.False((await SingleRuleAsync(client, "live-org")).IsEffective);

        using var removed = await client.DeleteAsync(Subscriptions + rule.Id);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<SupportNotificationSubscriptionDto[]>(Subscriptions + "?customerOrganizationId=live-org"))!);
        oldClient.NotifyMembersOnAssignment = true;
        using var reenabled = await client.PutAsJsonAsync(Groups + group.Id, oldClient);
        Assert.Equal(HttpStatusCode.OK, reenabled.StatusCode);
        var restored = await SingleRuleAsync(client, "live-org");
        Assert.Equal(rule.Id, restored.Id);
        Assert.True(restored.IsEffective);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_creates_leave_one_canonical_group_assignment_rule(bool postgres)
    {
        await using var harness = await RequestLiveProgressTests.Harness.CreateAsync(postgres);
        await harness.WithDbAsync(async db =>
        {
            db.SupportGroups.Add(new SupportGroup { Id = "legacy-gardening", OwningOrganizationId = "live-org", Name = "Existing Gardening" });
            await db.SaveChangesAsync();
        });
        using var first = (await harness.ClientsAsync("operator")).CreateClient("HelpdeskApi");
        using var second = (await harness.ClientsAsync("operator")).CreateClient("HelpdeskApi");
        var request = Rule("live-org", "legacy-gardening");
        var responses = await Task.WhenAll(first.PostAsJsonAsync(Subscriptions, request), second.PostAsJsonAsync(Subscriptions, request));
        var persisted = await SingleRuleAsync(first, "live-org");
        Assert.True(persisted.IsEffective);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        foreach (var response in responses)
        {
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Conflict) continue;
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                var rule = await response.Content.ReadFromJsonAsync<SupportNotificationSubscriptionDto>();
                Assert.Equal(persisted.Id, rule?.Id);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_coverage_creates_only_authorized_rules_and_preserves_customer_override(bool postgres)
    {
        await using var harness = await RequestLiveProgressTests.Harness.CreateAsync(postgres);
        await harness.WithDbAsync(async db =>
        {
            db.Organizations.AddRange(
                new Organization { Id = "covered", Name = "Covered synthetic tenant", ItSupportOrganizationId = "live-org" },
                new Organization { Id = "unrelated", Name = "Unrelated synthetic tenant" });
            await db.SaveChangesAsync();
        });
        using var client = (await harness.ClientsAsync("operator")).CreateClient("HelpdeskApi");
        using var created = await client.PostAsJsonAsync(Groups, new CreateSupportGroupDto
            { OwningOrganizationId = "live-org", Name = "Provider response", NotifyMembersOnAssignment = false });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var group = Assert.IsType<SupportGroupDto>(await created.Content.ReadFromJsonAsync<SupportGroupDto>());
        Assert.False(group.NotifyMembersOnAssignment);
        Assert.False((await SingleRuleAsync(client, "live-org")).IsEffective);
        using var on = await client.PutAsJsonAsync(Groups + group.Id, new UpdateSupportGroupDto
            { OwningOrganizationId = "live-org", Name = group.Name, NotifyMembersOnAssignment = true });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);

        var route = new CreateOrganizationSupportCoverageDto
            { ProviderOrganizationId = "live-org", CustomerOrganizationId = "unrelated", SupportGroupId = group.Id };
        using var invalid = await client.PostAsJsonAsync(Coverage, route);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        route.CustomerOrganizationId = "covered";
        using var added = await client.PostAsJsonAsync(Coverage, route);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var covered = await SingleRuleAsync(client, "covered");
        Assert.True(covered.IsEffective);
        Assert.False(covered.IsAssignmentOverride);

        using var disabled = await client.PutAsJsonAsync(Subscriptions + covered.Id, new UpdateSupportNotificationSubscriptionDto
        {
            CustomerOrganizationId = "covered", RecipientId = group.Id,
            EventType = SupportNotificationEventType.TicketAssignedToSupportGroup, IsEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        foreach (var enabled in new[] { false, true })
        {
            using var edited = await client.PutAsJsonAsync(Groups + group.Id, new UpdateSupportGroupDto
                { OwningOrganizationId = "live-org", Name = group.Name, NotifyMembersOnAssignment = enabled });
            Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        }
        var overridden = await SingleRuleAsync(client, "covered");
        Assert.True(overridden.IsAssignmentOverride);
        Assert.False(overridden.IsEffective);
        Assert.True((await SingleRuleAsync(client, "live-org")).IsEffective);
    }

    private static async Task<SupportNotificationSubscriptionDto> SingleRuleAsync(HttpClient client, string organizationId) =>
        Assert.Single((await client.GetFromJsonAsync<SupportNotificationSubscriptionDto[]>(Subscriptions + "?customerOrganizationId=" + organizationId))!);

    private static CreateSupportNotificationSubscriptionDto Rule(string organizationId, string groupId) => new()
    {
        CustomerOrganizationId = organizationId, RecipientId = groupId,
        EventType = SupportNotificationEventType.TicketAssignedToSupportGroup
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tenant_administrator_manages_owned_group_and_coverage_without_cross_tenant_or_self_assignment(bool postgres)
    {
        await using var harness = await RequestLiveProgressTests.Harness.CreateAsync(postgres);
        await harness.WithDbAsync(async db =>
        {
            db.Organizations.Add(new Organization { Id = "foreign", Name = "Foreign customer", ItSupportOrganizationId = "live-org" });
            db.Users.Add(new User { Id = "foreign-user", Name = "Foreign contact", OrganizationId = "foreign" });
            db.SupportGroups.AddRange(new SupportGroup { Id = "owned", Name = "Local team", OwningOrganizationId = "live-org" },
                new SupportGroup { Id = "foreign-group", Name = "Other team", OwningOrganizationId = "foreign" });
            db.OrganizationSupportCoverages.Add(new OrganizationSupportCoverage
            {
                Id = "foreign-coverage", CustomerOrganizationId = "foreign", ProviderOrganizationId = "live-org",
                SupportGroupId = "owned", Role = SupportCoverageRole.Primary, IsEnabled = true
            });
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignment
            {
                UserId = "requester", OrganizationId = "live-org", RoleKey = ScopedRoleCatalog.TenantAdministrator
            });
            await db.SaveChangesAsync();
        });

        using var client = (await harness.ClientsAsync("requester")).CreateClient("HelpdeskApi");
        const string groups = "api/v1/support/groups/";
        const string coverage = "api/v1/support/coverage/";
        Assert.Equal("owned", Assert.Single((await client.GetFromJsonAsync<SupportGroupDto[]>(groups))!).Id);
        using var foreign = await client.GetAsync(groups + "foreign-group");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var foreignRoster = await client.GetAsync(groups + "foreign-group/members/");
        Assert.Equal(HttpStatusCode.NotFound, foreignRoster.StatusCode);

        using var create = await client.PostAsJsonAsync(groups,
            new CreateSupportGroupDto { OwningOrganizationId = "live-org", Name = "Service desk", IsEnabled = true });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var group = (await create.Content.ReadFromJsonAsync<SupportGroupDto>())!;
        using var foreignOwner = await client.PutAsJsonAsync(groups + group.Id,
            new UpdateSupportGroupDto { OwningOrganizationId = "foreign", Name = group.Name, IsEnabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, foreignOwner.StatusCode);

        var members = groups + group.Id + "/members/";
        using var self = await client.PostAsJsonAsync(members, Member("requester"));
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        using var foreignMember = await client.PostAsJsonAsync(members, Member("foreign-user"));
        Assert.Equal(HttpStatusCode.BadRequest, foreignMember.StatusCode);
        using var existingStaff = await client.PostAsJsonAsync(members, Member("other-requester"));
        Assert.Equal(HttpStatusCode.Created, existingStaff.StatusCode);
        Assert.Equal("other-requester", Assert.Single((await client.GetFromJsonAsync<SupportGroupMemberDto[]>(members))!).UserId);

        Assert.Empty((await client.GetFromJsonAsync<OrganizationSupportCoverageDto[]>(coverage))!);
        using var foreignCoverage = await client.DeleteAsync(coverage + "foreign-coverage");
        Assert.Equal(HttpStatusCode.NotFound, foreignCoverage.StatusCode);
        using var share = await client.PostAsJsonAsync(coverage, Route("foreign", group.Id));
        Assert.Equal(HttpStatusCode.Forbidden, share.StatusCode);
        using var localCoverage = await client.PostAsJsonAsync(coverage, Route("live-org", group.Id));
        Assert.Equal(HttpStatusCode.Created, localCoverage.StatusCode);
        Assert.Equal(group.Id, Assert.Single((await client.GetFromJsonAsync<OrganizationSupportCoverageDto[]>(coverage))!).SupportGroupId);

        static CreateSupportGroupMemberDto Member(string userId) => new()
        {
            UserId = userId, Role = SupportGroupMemberRole.Member, Source = SupportGroupMemberSource.Manual, IsEnabled = true
        };
        static CreateOrganizationSupportCoverageDto Route(string customerId, string groupId) => new()
        {
            CustomerOrganizationId = customerId, ProviderOrganizationId = "live-org", SupportGroupId = groupId,
            Role = SupportCoverageRole.Primary, IsEnabled = true
        };
    }
}
