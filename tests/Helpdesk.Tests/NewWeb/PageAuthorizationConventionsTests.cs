extern alias NewWeb;

using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Xunit;
using Roles = NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.Role.RoleManagement;
using Datasets = NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.Resources.DataManagement;
using Rules = NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.Automation.AutomationRuleManagement;
using Services = NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.Requests.ServiceExplorer;
using Webhooks = NewWeb::HelpDesk.NewWeb.Components.Pages.Admin.AiAssistantWebhooks;
using Assets = NewWeb::HelpDesk.NewWeb.Components.Pages.Assets.AssetList;
using AssetDetail = NewWeb::HelpDesk.NewWeb.Components.Pages.Assets.AssetDetail;
using Workspace = NewWeb::HelpDesk.NewWeb.Components.Layout.WorkspaceLayout;

namespace Helpdesk.Tests.NewWeb;

public class PageAuthorizationConventionsTests
{
    [Fact]
    public void RoutablePages_DeclareAuthorizationExplicitly()
    {
        var repoRoot = TestEnvironment.RepositoryRoot;
        var pageRoot = Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages");

        var pageFiles = Directory.EnumerateFiles(pageRoot, "*.razor", SearchOption.AllDirectories)
            .Where(path => File.ReadLines(path).Any(line => line.StartsWith("@page", StringComparison.Ordinal)))
            .OrderBy(path => path)
            .ToList();

        Assert.NotEmpty(pageFiles);

        var undecoratedPages = pageFiles
            .Where(path =>
            {
                var contents = File.ReadAllText(path);
                return !contents.Contains("@attribute [Authorize", StringComparison.Ordinal)
                    && !contents.Contains("@attribute [Microsoft.AspNetCore.Authorization.Authorize", StringComparison.Ordinal)
                    && !contents.Contains("@attribute [AllowAnonymous", StringComparison.Ordinal)
                    && !contents.Contains("@attribute [Microsoft.AspNetCore.Authorization.AllowAnonymous", StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToList();

        Assert.True(
            undecoratedPages.Count == 0,
            $"Routable pages must declare auth explicitly. Missing: {string.Join(", ", undecoratedPages)}");
    }

    [Theory]
    [InlineData(typeof(Roles), "/admin/roles", "Tenant.Roles.Assign,HelpdeskAdmin", true)]
    [InlineData(typeof(Datasets), "/admin/resources/data-management", "HelpdeskAdmin,DataManagement.Admin", true)]
    [InlineData(typeof(Rules), "/admin/automation", "HelpdeskAdmin", true)]
    [InlineData(typeof(Services), "/admin/requests/services/{ServiceId}", "HelpdeskAdmin", true)]
    [InlineData(typeof(Webhooks), "/admin/ai-assistant-webhooks", "HelpdeskAdmin", true)]
    [InlineData(typeof(Assets), "/assets", "HelpdeskAdmin", false)]
    [InlineData(typeof(AssetDetail), "/assets/{Id}", "HelpdeskAdmin", false)]
    public void Administration_routes_retain_page_level_authorization(Type page, string route, string roles, bool inWorkspace)
    {
        Assert.Contains(page.GetCustomAttributes<RouteAttribute>(), attribute => attribute.Template == route);
        Assert.Equal(roles, Assert.Single(page.GetCustomAttributes<AuthorizeAttribute>()).Roles);
        Assert.Equal(inWorkspace, page.GetCustomAttribute<LayoutAttribute>()?.LayoutType == typeof(Workspace));
    }

    [Fact]
    public void EmailSettingsPage_IsRestrictedToInstanceAdministrators()
    {
        var pagePath = Path.Combine(TestEnvironment.RepositoryRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "Email", "EmailSettings.razor");
        var contents = File.ReadAllText(pagePath);

        Assert.Contains("@page \"/admin/email-settings\"", contents, StringComparison.Ordinal);
        Assert.Contains("@attribute [Authorize(Roles = \"HelpdeskAdmin\")]", contents, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantMembershipPage_UsesApiResolvedTenantAccess()
    {
        var repoRoot = TestEnvironment.RepositoryRoot;
        var page = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "User", "TenantAdministration.razor"));
        var navigation = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Layout", "TenantAdministrationNavigation.razor"));
        var navMenu = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Layout", "NavMenu.razor"));

        Assert.Contains("@page \"/tenant-administration\"", page, StringComparison.Ordinal);
        Assert.Contains("@attribute [Authorize(Roles = \"Tenant.Users.Manage,Tenant.Roles.Assign,HelpdeskAdmin\")]", page, StringComparison.Ordinal);
        Assert.Contains("api/v1/tenant-admin/organizations", page, StringComparison.Ordinal);
        Assert.Contains("TenantRoleAssignmentDialog", page, StringComparison.Ordinal);
        Assert.Contains("No delegable roles assigned", page, StringComparison.Ordinal);
        Assert.Contains("Edit roles", page, StringComparison.Ordinal);
        Assert.Contains("OnParametersSetAsync", page, StringComparison.Ordinal);
        Assert.Contains("ApplyOrganizationParameterAsync", page, StringComparison.Ordinal);
        var shell = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Layout", "WorkspaceLayout.razor"));
        Assert.Contains("\"admin/organizations\", \"Tenant.Roles.Assign,Tenant.Settings.Manage,HelpdeskAdmin\"", shell, StringComparison.Ordinal);
        var settingsPage = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "User", "TenantSettings.razor"));
        Assert.Contains("api/v1/tenant-admin/organizations/search?permission=Tenant.Settings.Manage", settingsPage, StringComparison.Ordinal);
        Assert.Contains("profile.HasPermission(HelpdeskPermissions.TenantSettingsManage, organization.Id)", settingsPage, StringComparison.Ordinal);
        Assert.Contains("OnParametersSetAsync", settingsPage, StringComparison.Ordinal);
        Assert.Contains("ApplyOrganizationParameterAsync", settingsPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Href=\"/admin/roles\"", navigation, StringComparison.Ordinal);
        Assert.DoesNotContain("Href=\"/tenant-administration\"", navigation, StringComparison.Ordinal);
        Assert.DoesNotContain("Href=\"/tenant-settings\"", navigation, StringComparison.Ordinal);

        var organizationPage = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "Organization", "OrganizationManagement.razor"));
        Assert.Contains("General &amp; settings", organizationPage, StringComparison.Ordinal);
        Assert.Contains("Members &amp; access", organizationPage, StringComparison.Ordinal);
        Assert.Contains("OrganizationId=\"@OrganizationId\"", organizationPage, StringComparison.Ordinal);
        Assert.Contains("<TenantAdministrationNavigation />", navMenu, StringComparison.Ordinal);

        var teamPage = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "User", "UserManagement.razor"));
        Assert.Contains("@attribute [Authorize(Roles = \"Tenant.Users.Manage,Tenant.Roles.Assign,HelpdeskAdmin\")]", teamPage, StringComparison.Ordinal);
        Assert.Contains("<TenantAdministration IsCanonical=\"true\" OrganizationId=\"@QueryOrganization\" />", teamPage, StringComparison.Ordinal);

        var rolePage = File.ReadAllText(Path.Combine(repoRoot, "src", "HelpDesk.NewWeb", "Components", "Pages", "Admin", "Role", "RoleManagement.razor"));
        Assert.Contains("role-protected-status", rolePage, StringComparison.Ordinal);
        Assert.Contains("Variant=\"Variant.Outlined\"", rolePage, StringComparison.Ordinal);
    }
}
