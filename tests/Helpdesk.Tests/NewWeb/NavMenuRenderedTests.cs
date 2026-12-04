extern alias NewWeb;

using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Security.Claims;
using MudBlazor;
using MudBlazor.Interfaces;
using MudBlazor.Services;
using NavMenu = NewWeb::HelpDesk.NewWeb.Components.Layout.NavMenu;
using NavLink = NewWeb::HelpDesk.NewWeb.Components.Layout.HelpdeskNavLink;

namespace Helpdesk.Tests.NewWeb;

public sealed class NavMenuRenderedTests
{
    private static readonly string[] Account = ["home", "auth", "notifications"];
    private static readonly string[] GlobalAdministration =
    [
        "/admin/users", "/admin/email-settings", "/admin/integration",
        "/admin/automation", "/admin/categories", "/admin/branding", "assets"
    ];

    [Fact]
    public async Task Instance_administrator_retains_every_destination_once_including_account_integration()
    {
        await using var context = Context("HelpdeskAdmin");
        var menu = context.Render<NavMenu>();
        var expected = Account.Concat(GlobalAdministration).Concat([
            "self-service", "incidents", "requests", "tasks", "changes",
            "/ops", "/ai/chat"
        ]).OrderBy(route => route).ToArray();

        Assert.Equal(expected, Hrefs(menu));
        Assert.Single(menu.FindAll("nav[aria-label='Primary navigation']"));
        Assert.Equal(GlobalAdministration, Group(menu, "Administration").FindAll("a").Select(link => link.GetAttribute("href")));
        Assert.DoesNotContain(menu.FindComponents<MudNavGroup>(), group => group.Instance.Title == "Resources");
        Assert.Contains("A very long account name for the customer support team", menu.Markup);
    }

    [Theory]
    [InlineData("HelpdeskAdmin")]
    [InlineData("Tenant.Roles.Assign")]
    public async Task Administration_is_rendered_below_the_user_and_above_logout_for_each_administrator_scope(string role)
    {
        await using var context = Context(role);
        var menu = context.Render<NavMenu>();
        // Inspect one rendered DOM snapshot. A nested component's bUnit query can
        // return a different wrapper for the same element, so use DOM attributes/text.
        var actions = menu.FindAll(".helpdesk-nav-account a[href],.helpdesk-nav-account button").ToList();
        var account = actions.FindIndex(element => element.GetAttribute("href") == "auth");
        var administration = actions.FindIndex(element => element.LocalName == "button" && element.TextContent.Trim() == "Administration");
        var logout = actions.FindIndex(element => element.GetAttribute("form") == "rateldesk-logout");
        Assert.Equal("submit", menu.Find("[data-testid=nav-logout]").GetAttribute("type"));
        Assert.True(account >= 0 && account < administration, "The account link must precede Administration.");
        Assert.True(administration < logout, "Administration must precede Logout.");
    }

    [Fact]
    public void Ticket_categories_canonical_menu_destination_and_legacy_alias_both_resolve_to_a_routable_component()
    {
        var routes = typeof(NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.Categories)
            .GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>()
            .Select(route => route.Template).ToArray();
        Assert.Contains("/admin/categories", routes);
        Assert.Contains("/admin/categories0", routes);
    }

    [Theory]
    [InlineData("SelfService.User", "self-service", "")]
    [InlineData("Incident.Read", "incidents,/ai/chat", "Workspace")]
    [InlineData("Incident.Manager", "incidents,/ops,/ai/chat", "Workspace,Operations")]
    [InlineData("Request.User", "requests", "Workspace")]
    [InlineData("Request.Read", "requests,tasks,/ops,/ai/chat", "Workspace,Operations")]
    [InlineData("Request.Manager", "requests,tasks,/ops,/ai/chat", "Workspace,Operations")]
    [InlineData("Change.Read", "changes,/ai/chat", "Workspace")]
    [InlineData("Change.Manager", "changes,/ops,/ai/chat", "Workspace,Operations")]
    [InlineData("DataManagement.Admin", "/admin/resources/data-management", "Administration")]
    [InlineData("Tenant.Roles.Assign", "/admin/users", "Administration")]
    [InlineData("Tenant.Roles.Assign,DataManagement.Admin", "/admin/users,/admin/resources/data-management", "Administration")]
    [InlineData("Tenant.Settings.Manage", "/admin/organizations,/account/integration-credentials", "Administration")]
    public async Task Scoped_roles_keep_exact_leaf_visibility_and_hide_empty_groups(string roles, string routes, string groups)
    {
        await using var context = Context(roles.Split(','));
        context.Authorization.SetClaims(new Claim("organization_id", "test-tenant"));
        var menu = context.Render<NavMenu>();
        Assert.Equal(Account.Concat(routes.Split(',')).OrderBy(route => route), Hrefs(menu));
        Assert.Equal(groups.Split(',', StringSplitOptions.RemoveEmptyEntries).Append("Operations").Distinct().OrderBy(title => title), menu.FindComponents<MudNavGroup>().Select(group => group.Instance.Title).OrderBy(title => title));
        if (!groups.Contains("Administration", StringComparison.Ordinal))
            Assert.DoesNotContain("Administration", menu.FindAll(".nav-section-heading").Select(element => element.TextContent));
    }

    [Theory]
    [InlineData("Incident.Read", "/ai/chat", "Chat", "Chat")]
    [InlineData("Request.Write", "/ai/ops", "Chat,Investigations", "Investigations")]
    [InlineData("HelpdeskAdmin", "/ai/prompts", "Chat,Investigations,Prompts", "Prompts")]
    [InlineData("Tenant.Users.Manage", "/admin/users", "Support Agents", "Support Agents")]
    [InlineData("Tenant.Settings.Manage", "/tenant-settings", "Organizations,Support Routing", "Organizations")]
    [InlineData("Tenant.Settings.Manage", "/admin/support-routing", "Organizations,Support Routing", "Support Routing")]
    [InlineData("Tenant.Roles.Assign", "/admin/organizations", "Support Agents,Organizations,Roles & Permissions", "Organizations")]
    [InlineData("Tenant.Roles.Assign", "/admin/roles?tab=built-in", "Support Agents,Organizations,Roles & Permissions", "Roles & Permissions")]
    [InlineData("HelpdeskAdmin", "/admin/roles?organizationId=example", "Support Agents,Customer Contacts,Organizations,Support Routing,Service Levels,Roles & Permissions", "Roles & Permissions")]
    [InlineData("HelpdeskAdmin", "/admin/requests/services/example", "Rules,Service Catalog,Webhooks,Data Management", "Service Catalog")]
    [InlineData("HelpdeskAdmin", "/admin/resources/data-management", "Rules,Service Catalog,Webhooks,Data Management", "Data Management")]
    [InlineData("DataManagement.Admin", "/admin/resources/data-management?organizationId=example", "Data Management", "Data Management")]
    public async Task Hub_tabs_filter_by_role_and_highlight_the_active_route(string role, string route, string labels, string current)
    {
        await using var context = Context(role);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(route);
        var layout = context.Render<NewWeb::HelpDesk.NewWeb.Components.Layout.WorkspaceLayout>();
        Assert.Equal(labels.Split(','), layout.FindAll("nav a").Select(link => link.TextContent.Trim()));
        Assert.Equal(current, Assert.Single(layout.FindAll("nav a[aria-current='page']")).TextContent.Trim());
    }

    [Fact]
    public async Task Chat_destination_restores_only_the_conversation_of_the_current_organization()
    {
        await using var context = Context("HelpdeskAdmin");
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/ai/chat?organizationId=alpha&conversationId=first");
        var layout = context.Render<NewWeb::HelpDesk.NewWeb.Components.Layout.WorkspaceLayout>();
        await layout.InvokeAsync(() => navigation.NavigateTo("/ai/ops?organizationId=beta"));
        Assert.Equal("/ai/chat?organizationId=beta", layout.Find("a").GetAttribute("href"));
        await layout.InvokeAsync(() => navigation.NavigateTo("/ai/prompts?organizationId=alpha"));
        Assert.Equal("/ai/chat?organizationId=alpha&conversationId=first", layout.Find("a").GetAttribute("href"));
    }

    [Theory]
    [InlineData("/self-service", "self-service")]
    [InlineData("/self-service/?catalog=all#list", "self-service")]
    [InlineData("/self-service/my-requests", "self-service")]
    [InlineData("/self-service/my-requests/detail/example?mode=view#comments", "self-service")]
    [InlineData("/self-service/request/example", "self-service")]
    [InlineData("/admin/automation", "/admin/automation")]
    [InlineData("/admin/automation/edit/example", "/admin/automation")]
    [InlineData("/admin/resources/data-management?organizationId=example", "/admin/automation")]
    [InlineData("/admin/roles?tab=built-in", "/admin/users")]
    [InlineData("/assets/example", "assets")]
    [InlineData("/admin/automation/integration", "/admin/integration")]
    [InlineData("/admin/automation/integration/orchestrator/", "/admin/integration")]
    [InlineData("/admin/integrations?section=all", "/admin/integration")]
    [InlineData("/settings/connectivity", "/admin/integration")]
    [InlineData("/admin/orchestration/orchestration", "/admin/integration")]
    [InlineData("/tenant-settings?organizationId=example", "/admin/users")]
    [InlineData("/incidents/detail/example", "incidents")]
    [InlineData("/requests/create", "requests")]
    [InlineData("/tasks/edit/example", "tasks")]
    [InlineData("/changes/example", "changes")]
    [InlineData("/ops/slas/details/example", "/ops")]
    [InlineData("/ai/chat?organizationId=org", "/ai/chat")]
    [InlineData("/ai/ops?id=example", "/ai/chat")]
    [InlineData("/ai/prompts", "/ai/chat")]
    [InlineData("/admin/email-rules/edit/example", "/admin/email-settings")]
    [InlineData("/account/integration-credentials/approve?code=SAFE-CODE", "/admin/integration")]
    [InlineData("/account/authenticator", "auth")]
    [InlineData("/account/change-password", "auth")]
    [InlineData("/admin/categories0", "/admin/categories")]
    [InlineData("/admin/tenants/42/branding", "/admin/branding")]
    public async Task Actual_framework_anchors_select_only_the_owning_leaf(string location, string expectedHref)
    {
        await using var context = Context("HelpdeskAdmin");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(location);
        var menu = context.Render<NavMenu>();
        AssertCurrent(menu, expectedHref);
    }

    [Theory]
    [InlineData("/self-service-other")]
    [InlineData("/admin/automation-extra")]
    [InlineData("/incidents-old")]
    [InlineData("/admin/tenants/42/details")]
    public async Task Route_prefixes_require_a_path_segment_boundary(string location)
    {
        await using var context = Context("HelpdeskAdmin");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(location);
        var menu = context.Render<NavMenu>();
        Assert.Empty(menu.FindAll("a.active"));
        Assert.Empty(menu.FindAll("a[aria-current='page']"));
    }

    [Theory]
    [InlineData("/self-service/my-requests", "")]
    [InlineData("/incidents/detail/example", "Workspace")]
    [InlineData("/ops/slas", "Operations")]
    [InlineData("/admin/resources/data-management", "Administration")]
    [InlineData("/admin/roles", "Administration")]
    [InlineData("/assets/example", "Administration")]
    [InlineData("/admin/users", "Administration")]
    [InlineData("/admin/email-rules", "Administration")]
    [InlineData("/settings/connectivity", "Administration")]
    [InlineData("/admin/integration", "Administration")]
    [InlineData("/admin/operator-policies", "Administration")]
    [InlineData("/ai/chat?organizationId=org", "Operations")]
    [InlineData("/ai/ops", "Operations")]
    [InlineData("/ai/prompts", "Operations")]
    public async Task Deep_links_expand_required_parent_groups(string route, string expandedTitles)
    {
        await using var context = Context("HelpdeskAdmin");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(route);
        var menu = context.Render<NavMenu>();
        Assert.Equal(expandedTitles.Split(',', StringSplitOptions.RemoveEmptyEntries).OrderBy(title => title), menu.FindComponents<MudNavGroup>().Where(group => group.Find("button").GetAttribute("aria-expanded") == "true").Select(group => group.Instance.Title).OrderBy(title => title));
        foreach (var href in menu.FindAll("a[aria-current='page']")) Assert.Equal("0", href.GetAttribute("tabindex"));
    }

    [Fact]
    public async Task Collapse_survives_rerender_query_and_permission_updates_and_back_navigation_opens_the_owner()
    {
        await using var context = Context("HelpdeskAdmin");
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/admin/email-rules");
        var menu = context.Render<NavMenu>();
        var email = Group(menu, "Administration");
        email.Find("button").Click();
        menu.Render();
        await menu.InvokeAsync(() => navigation.NavigateTo("/admin/email-rules?search=a#rule"));
        menu.WaitForAssertion(() => Assert.Equal("false", Group(menu, "Administration").Find("button").GetAttribute("aria-expanded")));
        Assert.Equal("-1", menu.Find("a[href='/admin/email-settings']").GetAttribute("tabindex"));
        AssertCurrent(menu, "/admin/email-settings");

        Group(menu, "Workspace").Find("button").Click();
        await menu.InvokeAsync(() => navigation.NavigateTo("/incidents"));
        await menu.InvokeAsync(() => navigation.NavigateTo("/admin/email-rules"));
        menu.WaitForAssertion(() =>
        {
            Assert.Equal("true", Group(menu, "Administration").Find("button").GetAttribute("aria-expanded"));
            Assert.Equal("true", Group(menu, "Workspace").Find("button").GetAttribute("aria-expanded"));
            AssertCurrent(menu, "/admin/email-settings");
        });
        var authorization = context.Authorization;
        authorization.SetAuthorized("A very long account name for the customer support team");
        authorization.SetRoles("Incident.Read");
        menu.WaitForAssertion(() =>
        {
            Assert.Empty(menu.FindAll("a[href^='/admin/']"));
            Assert.DoesNotContain("Administration", menu.FindAll(".nav-section-heading").Select(element => element.TextContent));
            Assert.Single(menu.FindAll("a[href='incidents']"));
            Assert.Equal("true", Group(menu, "Workspace").Find("button").GetAttribute("aria-expanded"));
        });
    }

    [Fact]
    public async Task Delegated_administration_expands_on_legacy_organization_alias_without_duplicate_global_routes()
    {
        await using var context = Context("Tenant.Roles.Assign");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tenant-administration?organizationId=example");
        var menu = context.Render<NavMenu>();
        AssertCurrent(menu, "/admin/users");
        Assert.Equal("true", Group(menu, "Administration").Find("button").GetAttribute("aria-expanded"));
        Assert.Equal("People & Organizations", menu.Find("a.active").TextContent.Trim());
        Assert.DoesNotContain("/admin/customers", Hrefs(menu));
        Assert.DoesNotContain("/admin/tenant-sla-settings", Hrefs(menu));
    }

    [Theory]
    [InlineData("/admin/roles?tab=built-in", "/admin/users")]
    [InlineData("/admin/resources/data-management?organizationId=example", "/admin/resources/data-management")]
    public async Task Mixed_delegated_grants_expand_one_group_and_select_the_owning_workspace(string route, string href)
    {
        await using var context = Context("DataManagement.Admin", "Tenant.Roles.Assign", "Tenant.Settings.Manage");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(route);
        var menu = context.Render<NavMenu>();
        AssertCurrent(menu, href);
        Assert.Single(menu.FindAll(".nav-section-heading"), heading => heading.TextContent == "Administration");
        Assert.Equal("true", Group(menu, "Administration").Find("button").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task Account_integration_is_hidden_without_administration_and_logout_removes_authorized_destinations()
    {
        await using var context = Context();
        var menu = context.Render<NavMenu>();
        Assert.Equal(Account.OrderBy(route => route), Hrefs(menu));
        Assert.Equal("Operations", Assert.Single(menu.FindComponents<MudNavGroup>()).Instance.Title);
        var authorization = context.Authorization;
        authorization.SetNotAuthorized();
        menu.WaitForAssertion(() =>
        {
            Assert.Equal(new[] { "/login", "home" }.OrderBy(route => route), Hrefs(menu));
            Assert.Empty(menu.FindAll("[data-testid=nav-logout]"));
        });
    }

    [Fact]
    public async Task Long_names_remain_complete_and_all_menu_links_supply_tooltips()
    {
        await using var context = Context("HelpdeskAdmin");
        var menu = context.Render<NavMenu>();
        Assert.All(menu.FindAll("a .mud-nav-link-text"), label => Assert.False(string.IsNullOrWhiteSpace(label.GetAttribute("title"))));
        var account = menu.Find("a[href='auth']");
        Assert.Equal("A very long account name for the customer support team", account.TextContent.Trim());
        Assert.Contains(menu.FindComponents<MudTooltip>(), tooltip => tooltip.Instance.Text == "A very long account name for the customer support team" && tooltip.Instance.ShowOnFocus);
    }

    [Fact]
    public async Task Real_link_click_notifies_the_drawer_navigation_receiver()
    {
        await using var context = Context();
        var receiver = new Receiver();
        var link = context.Render<CascadingValue<INavigationEventReceiver>>(parameters => parameters
            .Add(parameter => parameter.Value, receiver)
            .AddChildContent<NavLink>(linkParameters => linkParameters.Add(parameter => parameter.Href, "home").AddChildContent("Home")));
        link.Find("a").Click();
        await link.InvokeAsync(() => Task.CompletedTask);
        Assert.Equal(1, receiver.Navigations);
    }

    private static NavigationTestContext Context(params string[] roles) => new(roles);

    private sealed class NavigationTestContext : BunitContext
    {
        public BunitAuthorizationContext Authorization { get; }
        public NavigationTestContext(params string[] roles)
        {
            Services.AddMudServices();
            JSInterop.Mode = JSRuntimeMode.Loose;
            Authorization = AddAuthorization();
            // Keep bUnit's mutable claims provider, while exercising the same
            // authorization handlers as production. Its fake service changes
            // state after notifying subscribers during SetNotAuthorized.
            Services.RemoveAll<IAuthorizationService>();
            Services.RemoveAll<IAuthorizationPolicyProvider>();
            Services.AddAuthorizationCore();
            Authorization.SetAuthorized("A very long account name for the customer support team");
            Authorization.SetRoles(roles);
        }
    }

    private static string[] Hrefs(IRenderedComponent<NavMenu> menu) => menu.FindAll("a[href]").Select(link => link.GetAttribute("href")!).OrderBy(route => route).ToArray();
    private static IRenderedComponent<MudNavGroup> Group(IRenderedComponent<NavMenu> menu, string title) => Assert.Single(menu.FindComponents<MudNavGroup>(), group => group.Instance.Title == title);
    private static void AssertCurrent(IRenderedComponent<NavMenu> menu, string href)
    {
        Assert.Equal(href, Assert.Single(menu.FindAll("a.active")).GetAttribute("href"));
        Assert.Equal(href, Assert.Single(menu.FindAll("a[aria-current='page']")).GetAttribute("href"));
    }
    private sealed class Receiver : INavigationEventReceiver
    {
        public int Navigations { get; private set; }
        public Task OnNavigation() { Navigations++; return Task.CompletedTask; }
    }
}
