extern alias NewWeb;

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Helpdesk.Shared.Pairing;
using Helpdesk.Shared.DTOs;
using Helpdesk.Shared.DTOs.Organization;
using Microsoft.AspNetCore.WebUtilities;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using MudBlazor.Extensions;
using NSubstitute;
using AccountPage = NewWeb::HelpDesk.NewWeb.Components.Pages.IntegrationCredentials;
using PairingPanel = NewWeb::HelpDesk.NewWeb.Components.Shared.PairingConnectionsPanel;
using ConnectionApi = NewWeb::HelpDesk.NewWeb.Services.Pairing.SystemConnectionApi;

namespace Helpdesk.Tests.NewWeb;

public sealed class PairingConnectionsPageTests
{
    private const string PairId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly PairingMetadata Peer = new(PairingContract.Version, "netratel", "11111111-1111-1111-1111-111111111111", "Office NetRatel", "https://netratel.example.test", "https://api.netratel.example.test", "22222222-2222-2222-2222-222222222222");
    private static readonly PairingSetupDirectory Directory = new([new("42", "Office monitoring")], [new("organization-7", "Support team")], [new("customer-9", "Incident customer", "organization-7")]);
    private static PairingConnectionDto Paired(PairingMapping? mapping = null, string status = "paired") => new(mapping?.Id ?? PairId, PairId, mapping, Peer, status, null);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Actual_account_parent_pairs_with_two_fields_and_saves_exact_mapping_and_independent_capabilities(bool incidents, bool automation)
    {
        var api = new FixtureApi();
        await using var view = await RenderAsync(api);
        var html = await view.HtmlAsync();
        Assert.Contains(">Connections<", html);
        Assert.Contains("API &amp; MCP Credentials", html);
        Assert.Contains("Generate a Pairing Code", html);
        Assert.DoesNotContain("system-connection-finalization", html);
        await view.InvokeAsync("OpenCreate");
        html = await view.HtmlAsync();
        var form = Form(html, "system-pairing-form");
        Assert.Equal(2, Regex.Matches(form, "<input\\b").Count);
        Assert.Contains("Address", form);
        Assert.Contains("Pairing code", form);
        Assert.Contains("Pair &amp; connect", form);
        Assert.DoesNotContain("tenant", form, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("checkbox", form, StringComparison.OrdinalIgnoreCase);
        Assert.False(Property<bool>(view.Panel, "CanPair"));
        Field(view.Panel, "address", "http://192.168.1.20:5000///");
        Field(view.Panel, "pairingCode", "ABCD-EFGH");
        Assert.True(Property<bool>(view.Panel, "CanPair"));
        await view.InvokeAsync("PairAsync");

        var submittedPair = Assert.Single(api.PairRequests);
        Assert.Equal("http://192.168.1.20:5000", submittedPair.Address);
        Assert.Equal("ABCD-EFGH", submittedPair.PairingCode);
        Assert.True(Guid.TryParse(submittedPair.OperationId, out _));
        Assert.Equal("", ReadField<string>(view.Panel, "pairingCode"));
        html = await view.HtmlAsync();
        Assert.DoesNotContain("system-pairing-form", html);
        Assert.Contains("Systems paired", html);
        Assert.Contains("NetRatel tenant", html);
        Assert.Contains("RatelDesk organization", html);
        Assert.DoesNotContain("I accept", html);
        var draft = ReadField<object>(view.Panel, "draft");
        Assert.False(Property<bool>(draft, "RunAutomation"));
        Assert.False(Property<bool>(draft, "UseAuthoredReports"));
        await view.ChangeSelectionAsync("connection-netratel-tenant", "42");
        await view.ChangeSelectionAsync("connection-rateldesk-organization", "organization-7");
        SetProperty(draft, "Name", "  Office monitoring to support  ");
        SetProperty(draft, "CreateIncidents", incidents);
        SetProperty(draft, "UseAuthoredReports", true);
        SetProperty(draft, "RunAutomation", automation);
        await view.InvokeAsync("OrganizationChanged", "organization-7");
        if (incidents) await view.ChangeSelectionAsync("connection-rateldesk-customer", "customer-9");
        Assert.True(Property<bool>(view.Panel, "CanSave"));
        await view.InvokeAsync("OrganizationChanged", "organization-7");
        html = await view.HtmlAsync();
        Assert.Contains("Office monitoring", html);
        Assert.Contains("Support team", html);
        await view.InvokeAsync("SaveAsync");

        var mapping = Assert.Single(api.Saves);
        Assert.Equal("42", mapping.NetRatelTenantId);
        Assert.Equal("organization-7", mapping.RatelDeskOrganizationId);
        Assert.Equal(incidents ? "customer-9" : null, mapping.RatelDeskCustomerId);
        Assert.Equal("Office monitoring to support", mapping.Name);
        Assert.Equal(incidents, mapping.CreateIncidents);
        Assert.Equal(incidents, mapping.UseAuthoredReports);
        Assert.Equal(automation, mapping.RunAutomation);
        Assert.Equal(0, api.TestCount);
        html = await view.HtmlAsync();
        Assert.Contains("Connection configured. Test this mapping to verify current access.", html);
        Assert.Contains("Office monitoring to support", html);
        Assert.DoesNotContain("system-connection-save-form", html);
        // Other approval panels use a synthetic example code as a placeholder.
        // The consumed system-pairing input itself must not retain its value.
        Assert.DoesNotContain("value=\"ABCD-EFGH\"", html);
        Assert.Equal("", ReadField<string>(view.Panel, "pairingCode"));
    }

    [Fact]
    public async Task Generate_has_no_mapping_prerequisite_and_returns_the_readable_code_and_expiry()
    {
        var api = new FixtureApi();
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("GenerateAsync");
        var html = await view.HtmlAsync();
        Assert.Equal(1, api.GenerateCount);
        Assert.Contains("JKLM-NPQR", html);
        Assert.Contains("Expires", html);
        Assert.Contains("Copy code", html);
        Assert.DoesNotContain("system-pairing-form", html);
        Assert.DoesNotContain("system-connection-save-form", html);
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Failed_save_keeps_the_same_nonsecret_draft_and_reload_offers_explicit_resume()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Office draft", "42", "organization-7", "customer-9", true, false);
        var api = new FixtureApi { Rows = [Paired(mapping)], FailSave = true };
        await using (var view = await RenderAsync(api))
        {
            Assert.DoesNotContain("system-connection-save-form", await view.HtmlAsync());
            await view.InvokeAsync("ViewAsync", api.Rows[0]);
            await view.InvokeAsync("SaveAsync");
            var retained = ReadField<object>(view.Panel, "draft");
            Assert.Equal(mapping.Id, Property<string>(retained, "Id"));
            Assert.Equal(mapping.Name, Property<string>(retained, "Name"));
            var html = await view.HtmlAsync();
            Assert.Contains("Choose a customer that belongs to the selected organization.", html);
            Assert.Contains("Reference: pairing-test-ref", html);
            Assert.Contains("system-connection-save-form", html);
            Assert.Single(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        }
        await using var restored = await RenderAsync(api);
        Assert.Contains("Continue setup", await restored.HtmlAsync());
        Assert.DoesNotContain("system-connection-save-form", await restored.HtmlAsync());
        await restored.InvokeAsync("ViewAsync", api.Rows[0]);
        Assert.Equal(mapping.Id, Property<string>(ReadField<object>(restored.Panel, "draft"), "Id"));
        Assert.Contains("Office draft", await restored.HtmlAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopened_saved_or_failed_draft_retains_rendered_organization_and_saves_changed_organization_customer(bool failedSave)
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Office connection", "42", "organization-7", "customer-9", true, true);
        var api = new FixtureApi
        {
            Rows = [Paired(mapping, failedSave ? "paired" : "connected")],
            FailSave = failedSave,
            Choices = new(Directory.NetRatelTenants,
                [new("organization-7", "Support team"), new("organization-8", "Escalation team")],
                [new("customer-9", "Incident customer", "organization-7"), new("customer-10", "Escalation customer", "organization-8")])
        };
        await using var view = await RenderAsync(api);
        if (failedSave)
        {
            await view.InvokeAsync("ViewAsync", api.Rows[0]);
            await view.InvokeAsync("SaveAsync");
            Assert.Contains("Reference: pairing-test-ref", await view.HtmlAsync());
            await view.InvokeAsync("CloseForm");
        }
        await view.InvokeAsync("ViewAsync", api.Rows[0]);

        AssertRenderedSelection(view, await view.HtmlAsync(), "connection-rateldesk-organization", "organization-7", "Support team");
        AssertRenderedSelection(view, await view.HtmlAsync(), "connection-rateldesk-customer", "customer-9", "Incident customer");
        await view.ChangeSelectionAsync("connection-rateldesk-organization", "organization-8");
        AssertRenderedSelection(view, await view.HtmlAsync(), "connection-rateldesk-organization", "organization-8", "Escalation team");
        Assert.Null(view.SelectedId("connection-rateldesk-customer"));
        Assert.False(Property<bool>(view.Panel, "CanSave"));
        Assert.Equal(failedSave ? 1 : 0, api.Saves.Count);

        await view.ChangeSelectionAsync("connection-rateldesk-customer", "customer-10");
        AssertRenderedSelection(view, await view.HtmlAsync(), "connection-rateldesk-customer", "customer-10", "Escalation customer");
        api.FailSave = false;
        await view.InvokeAsync("SaveAsync");

        var submitted = api.Saves.Last();
        Assert.Equal(mapping.Id, submitted.Id);
        Assert.Equal(mapping.PairId, submitted.PairId);
        Assert.Equal(mapping.Name, submitted.Name);
        Assert.Equal("42", submitted.NetRatelTenantId);
        Assert.Equal("organization-8", submitted.RatelDeskOrganizationId);
        Assert.Equal("customer-10", submitted.RatelDeskCustomerId);
        Assert.True(submitted.CreateIncidents);
        Assert.True(submitted.RunAutomation);
        Assert.Equal(failedSave ? 2 : 1, api.Saves.Count);
        Assert.Equal(0, api.TestCount);
        var html = await view.HtmlAsync();
        Assert.Contains("Connection configured. Test this mapping to verify current access.", html);
        Assert.DoesNotContain("system-connection-save-form", html);
        Assert.Contains("Escalation team", html);
        Assert.Contains("Escalation customer", html);
    }

    [Fact]
    public async Task Lost_pair_response_retries_the_same_operation_and_never_creates_another_mapping()
    {
        var api = new FixtureApi { LoseFirstPairResponse = true };
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("OpenCreate");
        Field(view.Panel, "address", "netratel.example.test:443/");
        Field(view.Panel, "pairingCode", "ABCD-EFGH");
        await view.InvokeAsync("PairAsync");
        Assert.Contains("connection-service-unavailable", await view.HtmlAsync());
        await view.InvokeAsync("PairAsync");
        Assert.Equal(2, api.PairRequests.Count);
        Assert.Equal(api.PairRequests[0].OperationId, api.PairRequests[1].OperationId);
        Assert.Single(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Rejected_peer_code_401_keeps_the_pair_form_and_displays_the_code_failure_without_a_sign_in_warning()
    {
        var api = new FixtureApi { RejectPairCode = true };
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("OpenCreate");
        Field(view.Panel, "address", "https://netratel.example.test");
        Field(view.Panel, "pairingCode", "ABCD-EFGH");
        await view.InvokeAsync("PairAsync");

        var html = await view.HtmlAsync();
        Assert.Contains("The pairing code is wrong, expired or replaced. Generate a current code and try again.", html);
        Assert.Contains("Reference: rejected-code-ref", html);
        Assert.Contains("system-pairing-form", html);
        Assert.DoesNotContain("Sign in again", html);
        Assert.Single(api.PairRequests);
        Assert.Empty(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Unstructured_local_authentication_401_retains_the_sign_in_warning()
    {
        var api = new FixtureApi { ExpirePairSession = true };
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("OpenCreate");
        Field(view.Panel, "address", "https://netratel.example.test");
        Field(view.Panel, "pairingCode", "ABCD-EFGH");
        await view.InvokeAsync("PairAsync");

        var html = await view.HtmlAsync();
        Assert.Contains("Sign in again, then retry this action.", html);
        Assert.Contains("Reference: HTTP-401", html);
        Assert.Contains("system-pairing-form", html);
        Assert.Single(api.PairRequests);
        Assert.Empty(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Test_and_delete_target_the_selected_mapping_and_delete_removes_the_row_without_another_test()
    {
        var selected = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "First mapping", "42", "organization-7", "customer-9", true, false);
        var other = selected with { Id = "44444444-4444-4444-4444-444444444444", Name = "Second mapping" };
        var api = new FixtureApi { Rows = [Paired(selected, "connected"), Paired(other, "connected")] };
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("TestAsync", api.Rows[0]);
        Assert.Equal(1, api.TestCount);
        var testedHtml = await view.HtmlAsync();
        Assert.Contains("Current mapping and permissions verified", testedHtml);
        Assert.Equal(new[] { selected.Id, other.Id }, Regex.Matches(testedHtml, "data-connection-id=\"([^\"]+)\"").Select(match => match.Groups[1].Value));
        await view.InvokeAsync("DeleteAsync", api.Rows[0]);
        Assert.Equal(selected.Id, Assert.Single(api.DeletedMappingIds));
        var remaining = Assert.Single(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        Assert.Equal(other.Id, remaining.Mapping!.Id);
        Assert.Equal(1, api.TestCount);
        Assert.Empty(api.Saves);
        var html = await view.HtmlAsync();
        Assert.Contains("Local access is revoked", html);
        Assert.DoesNotContain("First mapping", html);
        Assert.Contains("Second mapping", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_peer_labels_do_not_block_local_delete_or_clear_a_newer_local_list_load(bool peerUnavailable)
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Offline peer mapping", "42", "organization-7", "customer-9", true, false);
        var api = new FixtureApi { Rows = [Paired(mapping, "connected")] };
        await using var view = await RenderAsync(api);
        var peerReply = new TaskCompletionSource<PairingSetupDirectory>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.HeldDirectory = peerReply;
        var oldLoad = view.InvokeAsync("LoadAsync");
        await api.DirectoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var html = await view.HtmlAsync();
        Assert.Contains(mapping.Name, html);
        AssertLocalControls(html, enabled: true);
        await view.InvokeAsync("DeleteAsync", Paired(mapping, "connected"));
        html = await view.HtmlAsync();
        Assert.Contains("Local access is revoked", html);
        Assert.DoesNotContain(mapping.Name, html);
        AssertLocalControls(html, enabled: true);
        Assert.Equal(mapping.Id, Assert.Single(api.DeletedMappingIds));

        var localReply = new TaskCompletionSource<List<PairingConnectionDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.HeldList = localReply;
        var newerLoad = view.InvokeAsync("LoadAsync");
        await api.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AssertLocalControls(await view.HtmlAsync(), enabled: false);
        if (peerUnavailable) peerReply.SetException(new HttpRequestException("Synthetic unavailable peer"));
        else peerReply.SetResult(Directory);
        await oldLoad.WaitAsync(TimeSpan.FromSeconds(10));
        AssertLocalControls(await view.HtmlAsync(), enabled: false);
        localReply.SetResult([]);
        await newerLoad.WaitAsync(TimeSpan.FromSeconds(10));

        html = await view.HtmlAsync();
        AssertLocalControls(html, enabled: true);
        Assert.DoesNotContain(mapping.Name, html);
        Assert.DoesNotContain("system-connection-error", html);
        await view.InvokeAsync("GenerateAsync");
        Assert.Equal(1, api.GenerateCount);
        await view.InvokeAsync("OpenCreate");
        Assert.Contains("system-pairing-form", await view.HtmlAsync());
        await view.InvokeAsync("CloseForm");
        await view.InvokeAsync("LoadAsync");
        Assert.Equal(4, api.ListCount);
        Assert.Empty(ReadField<List<PairingConnectionDto>>(view.Panel, "connections"));
        AssertLocalControls(await view.HtmlAsync(), enabled: true);
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Review_refresh_and_context_navigation_preserve_edits_and_saved_mapping()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Office connection", "42", "organization-7", "customer-9", true, false);
        var api = new FixtureApi
        {
            Rows = [Paired(mapping, "connected")],
            Choices = new(Directory.NetRatelTenants, [new("organization-7", "Support team"), new("organization-8", "Escalation team")], Directory.RatelDeskCustomers)
        };
        await using var view = await RenderAsync(api);
        await view.SetOrganizationHintAsync("organization-8");
        await view.InvokeAsync("ViewAsync", api.Rows[0]);
        var draft = ReadField<object>(view.Panel, "draft");
        Assert.Equal("organization-7", Property<string>(draft, "RatelDeskOrganizationId"));
        SetProperty(draft, "Name", "Unsaved reviewed name");
        await view.InvokeAsync("LoadAsync");
        Assert.Same(draft, ReadField<object>(view.Panel, "draft"));
        Assert.Equal("Unsaved reviewed name", Property<string>(draft, "Name"));
        await view.SetOrganizationHintAsync("organization-missing");
        Assert.Same(draft, ReadField<object>(view.Panel, "draft"));
        Assert.Equal("organization-7", Property<string>(draft, "RatelDeskOrganizationId"));
        var html = await view.HtmlAsync();
        Assert.Contains("connection-organization-hint-error", html);
        Assert.Contains("Your current draft is retained", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("pairing-dialog-body", html);
        Assert.Empty(api.Saves);
        await view.InvokeAsync("CloseForm");
        await view.InvokeAsync("LoadAsync");
        Assert.DoesNotContain("system-connection-save-form", await view.HtmlAsync());
        Assert.Contains("Office connection", await view.HtmlAsync());
    }

    [Theory]
    [InlineData("organization-7", "organization-7", false)]
    [InlineData("organization-missing", "", true)]
    [InlineData(null, "", false)]
    public async Task New_mapping_validates_organization_hint_without_fallback_or_automatic_save(string? hint, string expected, bool unavailable)
    {
        var api = new FixtureApi { Rows = [Paired()] };
        await using var view = await RenderAsync(api);
        await view.SetOrganizationHintAsync(hint);
        await view.InvokeAsync("ViewAsync", api.Rows[0]);
        var draft = ReadField<object>(view.Panel, "draft");
        Assert.Equal(expected, Property<string>(draft, "RatelDeskOrganizationId"));
        Assert.Equal(unavailable, (await view.HtmlAsync()).Contains("connection-organization-hint-error", StringComparison.Ordinal));
        Assert.False(Property<bool>(view.Panel, "CanSave"));
        Assert.Empty(api.Saves);
        if (unavailable)
        {
            await view.InvokeAsync("OrganizationChanged", "organization-7");
            Assert.DoesNotContain("connection-organization-hint-error", await view.HtmlAsync());
        }
    }

    [Fact]
    public async Task Row_test_failure_is_local_retryable_and_does_not_reset_a_review()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "First mapping", "42", "organization-7", "customer-9", true, false);
        var other = mapping with { Id = "44444444-4444-4444-4444-444444444444", Name = "Other mapping" };
        var api = new FixtureApi { Rows = [Paired(mapping, "connected"), Paired(other, "connected")], FailTest = true };
        await using var view = await RenderAsync(api);
        await view.InvokeAsync("ViewAsync", api.Rows[1]);
        var draft = ReadField<object>(view.Panel, "draft");
        await view.InvokeAsync("TestAsync", api.Rows[0]);
        Assert.Same(draft, ReadField<object>(view.Panel, "draft"));
        Assert.Contains("Reference: test-unavailable", await view.HtmlAsync());
        Assert.Null(ReadField<List<PairingConnectionDto>>(view.Panel, "connections").Single(c => c.Id == mapping.Id).LastTest);
        api.FailTest = false;
        await view.InvokeAsync("TestAsync", api.Rows[0]);
        Assert.DoesNotContain("Reference: test-unavailable", await view.HtmlAsync());
        Assert.True(ReadField<List<PairingConnectionDto>>(view.Panel, "connections").Single(c => c.Id == mapping.Id).LastTest!.Success);
        Assert.Same(draft, ReadField<object>(view.Panel, "draft"));
        Assert.Equal(2, api.TestCount);
    }

    [Fact]
    public async Task Confirmed_delete_survives_stale_list_and_test_results_without_affecting_other_rows()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "First mapping", "42", "organization-7", "customer-9", true, false);
        var other = mapping with { Id = "44444444-4444-4444-4444-444444444444", Name = "Other mapping" };
        var stale = new[] { Paired(mapping, "connected"), Paired(other, "connected") };
        var api = new FixtureApi { Rows = stale.ToList() };
        await using var view = await RenderAsync(api);
        var reply = new TaskCompletionSource<PairingTestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.HeldTest = reply;
        var test = view.InvokeAsync("TestAsync", stale[0]);
        await api.TestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await view.InvokeAsync("RequestDelete", stale[0]);
        Assert.Empty(api.DeletedMappingIds);
        Assert.Contains("Delete system connection?", await view.HtmlAsync());
        await view.InvokeAsync("ConfirmDeleteAsync");
        Assert.Equal(mapping.Id, Assert.Single(api.DeletedMappingIds));
        reply.SetResult(new(true, "Old mapping passed", DateTimeOffset.UtcNow));
        await test;
        api.Rows = stale.ToList();
        await view.InvokeAsync("LoadAsync");
        var rows = ReadField<List<PairingConnectionDto>>(view.Panel, "connections");
        Assert.Equal(other.Id, Assert.Single(rows).Id);
        Assert.DoesNotContain("First mapping", await view.HtmlAsync());
        Assert.DoesNotContain("Old mapping passed", await view.HtmlAsync());
    }

    [Fact]
    public async Task Configuration_and_test_outcomes_are_independent_and_filter_the_actual_rendered_cards()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Never checked", "42", "organization-7", "customer-9", true, false);
        var recent = mapping with { Id = "44444444-4444-4444-4444-444444444444", Name = "Recently checked" };
        var stale = mapping with { Id = "55555555-5555-5555-5555-555555555555", Name = "Old successful check" };
        var failed = mapping with { Id = "66666666-6666-6666-6666-666666666666", Name = "Rejected check" };
        var api = new FixtureApi { Rows = [Paired(mapping, "connected"),
            Paired(recent, "connected") with { LastTest = new(true, "Recent permitted access", DateTimeOffset.UtcNow.AddMinutes(-1)) },
            Paired(stale, "connected") with { LastTest = new(true, "Historical permitted access", DateTimeOffset.UtcNow.AddDays(-1)) },
            Paired(failed, "connected") with { LastTest = new(false, "Review the selected tenant permissions.", DateTimeOffset.UtcNow) }] };
        await using var view = await RenderAsync(api);
        var html = await view.HtmlAsync();
        Assert.Equal(4, Regex.Matches(html, "data-testid=\"system-connection-row\"").Count);
        Assert.Contains("Never tested", html);
        Assert.Contains("Last test passed", html);
        Assert.Contains("Stale snapshot", html);
        Assert.Contains("Last test failed", html);
        Assert.Contains("Test details", html);
        Assert.Contains("Capability direction", html);
        Assert.DoesNotContain("Healthy", html);
        Assert.Equal(0, api.TestCount);
        await view.ChangeSelectionAsync("connection-status-filter", "stale");
        html = await view.HtmlAsync();
        Assert.Single(Regex.Matches(html, "data-testid=\"system-connection-row\""));
        Assert.Contains(stale.Name, html);
        Assert.DoesNotContain(recent.Name, html);
        await view.ChangeSelectionAsync("connection-status-filter", "never-tested");
        html = await view.HtmlAsync();
        Assert.Contains(mapping.Name, html);
        Assert.DoesNotContain(stale.Name, html);
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task Unavailable_name_lookup_retains_the_saved_mapping_identity_and_local_actions()
    {
        var mapping = new PairingMapping("33333333-3333-3333-3333-333333333333", PairId, "Saved mapping", "42", "organization-7", "customer-9", true, true);
        var api = new FixtureApi { Rows = [Paired(mapping, "connected")], FailDirectory = true };
        await using var view = await RenderAsync(api);
        var html = await view.HtmlAsync();
        Assert.Contains("Saved mapping (42); name unavailable", html);
        Assert.Contains("Saved mapping (organization-7); name unavailable", html);
        Assert.Contains("Saved mapping (customer-9); name unavailable", html);
        Assert.Contains("Add mapping", html);
        Assert.Contains("Delete connection", html);
        Assert.Contains("Never tested", html);
        Assert.Empty(api.Saves);
        Assert.Equal(0, api.TestCount);
    }

    [Theory]
    [InlineData("host.lan:5100/", "https://host.lan:5100")]
    [InlineData("https://desk.lan///", "https://desk.lan")]
    [InlineData("http://10.0.1.3:5000/", "http://10.0.1.3:5000")]
    [InlineData("http://[fd00::2]:5000/", "http://[fd00::2]:5000")]
    [InlineData("https://user:password@desk.lan", null)]
    [InlineData("https://desk.lan/arbitrary-route", null)]
    public void Address_form_normalizes_supported_origins_and_rejects_credentials_and_arbitrary_routes(string address, string? expected)
        => Assert.Equal(expected, ConnectionApi.NormalizeAddress(address));

    private static string Form(string html, string testId) => Assert.Single(Regex.Matches(html, "<form\\b[^>]*data-testid=\"" + testId + "\"[^>]*>.*?</form>", RegexOptions.Singleline).Cast<Match>()).Value;
    private static void AssertRenderedSelection(RenderedAccount view, string html, string testId, string id, string displayName)
    {
        Assert.Equal(id, view.SelectedId(testId));
        var input = new HtmlParser().ParseDocument(html).QuerySelector($"[data-testid='{testId}'] input[role=combobox]");
        Assert.NotNull(input);
        Assert.Equal(displayName, input.GetAttribute("value"));
    }
    private static void AssertLocalControls(string html, bool enabled)
    {
        var buttons = Regex.Matches(html, "<button\\b[^>]*>.*?</button>", RegexOptions.Singleline).Cast<Match>().Select(match => match.Value).ToList();
        foreach (var identifier in new[] { "data-testid=\"generate-pairing-code\"", "data-testid=\"create-system-connection\"", "Refresh connections" })
        {
            var button = Assert.Single(buttons, button => button.Contains(identifier, StringComparison.Ordinal));
            Assert.Equal(!enabled, Regex.IsMatch(button.Split('>')[0], "\\sdisabled(?:\\s|=|$)"));
        }
    }
    private static void Field(object instance, string name, object value) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    private static T ReadField<T>(object instance, string name) => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static T Property<T>(object instance, string name) => (T)instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static void SetProperty(object instance, string name, object? value) => instance.GetType().GetProperty(name)!.SetValue(instance, value);

    private static async Task<RenderedAccount> RenderAsync(FixtureApi api)
    {
        var services = new ServiceCollection();
        services.AddLogging(); services.AddMudServices();
        services.AddSingleton<IHttpClientFactory>(api);
        services.AddSingleton<NavigationManager>(new Navigation());
        services.AddSingleton<AuthenticationStateProvider>(new AdminAuthentication());
        services.AddSingleton(Substitute.For<IJSRuntime>());
        var capture = new ComponentCapture(); services.AddSingleton<IComponentActivator>(capture);
        var provider = services.BuildServiceProvider();
        var renderer = new AccountRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderAsync());
        return new(provider, renderer, root, capture.Panel!, capture);
    }
    private sealed class AdminAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "operator"), new(ClaimTypes.Role, "HelpdeskAdmin")], "fixture"))));
    }
    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://127.0.0.1/", "http://127.0.0.1/account/integration-credentials");
    }
    private sealed class ComponentCapture : IComponentActivator
    {
        public PairingPanel? Panel { get; private set; }
        public List<MudSelect<string>> Filters { get; } = [];
        public List<MudAutocomplete<OrganizationDto>> Organizations { get; } = [];
        public List<MudAutocomplete<PairingChoice>> Customers { get; } = [];
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is PairingPanel panel) Panel = panel;
            if (component is MudSelect<string> filter) Filters.Add(filter);
            if (component is MudAutocomplete<OrganizationDto> organizations) Organizations.Add(organizations);
            if (component is MudAutocomplete<PairingChoice> customers) Customers.Add(customers);
            return component;
        }
    }
    private sealed class AccountRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
        public async Task<HtmlRootComponent> RenderAsync()
        {
            var root = BeginRenderingComponent(typeof(AccountPage), ParameterView.Empty);
            await root.QuiescenceTask;
            return root;
        }
    }
    private sealed class RenderedAccount(ServiceProvider services, AccountRenderer renderer, HtmlRootComponent root, PairingPanel panel, ComponentCapture capture) : IAsyncDisposable
    {
        public PairingPanel Panel => panel;
        private MudAutocomplete<OrganizationDto> Organization(string testId) =>
            capture.Organizations.Last(component => component.Label == (testId == "connection-netratel-tenant" ? "NetRatel tenant" : "RatelDesk organization"));

        public string? SelectedId(string testId) => testId == "connection-rateldesk-customer"
            ? capture.Customers.Last().GetState(x => x.Value)?.Id : Organization(testId).GetState(x => x.Value)?.Id;

        public Task ChangeSelectionAsync(string testId, string id) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (testId == "connection-status-filter")
            {
                await capture.Filters.Last(field => field.Label == "Status").ValueChanged.InvokeAsync(id);
            }
            else if (testId == "connection-rateldesk-customer")
            {
                var customer = capture.Customers.Last();
                var options = await customer.SearchFunc!("", CancellationToken.None);
                await customer.ValueChanged.InvokeAsync(options!.Single(row => row?.Id == id));
            }
            else
            {
                var picker = Organization(testId);
                var options = await picker.SearchFunc!("", CancellationToken.None);
                await picker.ValueChanged.InvokeAsync(options!.Single(row => row?.Id == id));
            }
        });
        public Task SetOrganizationHintAsync(string? id) => renderer.Dispatcher.InvokeAsync(() => ((IComponent)panel).SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["OrganizationId"] = id })));
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        public Task InvokeAsync(string methodName, object? argument = null)
        {
            var method = typeof(PairingPanel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!;
            Func<Task> callback = () => method.Invoke(panel, argument is null ? null : [argument]) is Task task ? task : Task.CompletedTask;
            return renderer.Dispatcher.InvokeAsync(() => ((IHandleEvent)panel).HandleEventAsync(new EventCallbackWorkItem(callback), null));
        }
        public async ValueTask DisposeAsync() { await renderer.DisposeAsync(); await services.DisposeAsync(); }
    }
    private sealed class FixtureApi : HttpMessageHandler, IHttpClientFactory
    {
        public List<PairingConnectionDto> Rows { get; set; } = [];
        public PairingSetupDirectory Choices { get; set; } = Directory;
        public List<PairingConnectRequest> PairRequests { get; } = [];
        public List<PairingMapping> Saves { get; } = [];
        public List<string> DeletedMappingIds { get; } = [];
        public int GenerateCount, TestCount, ListCount;
        public bool FailSave, LoseFirstPairResponse, RejectPairCode, ExpirePairSession, FailTest, FailDirectory;
        public TaskCompletionSource<PairingSetupDirectory>? HeldDirectory;
        public TaskCompletionSource<PairingTestResult>? HeldTest;
        public TaskCompletionSource TestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<List<PairingConnectionDto>>? HeldList;
        public TaskCompletionSource DirectoryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1/") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/admin/tenants/search") return Json(new { items = new[] { new { id = "organization-7", name = "Support team", isEnabled = true } }, totalEligible = 1, hasMore = false });
            if (path == "/api/v1/organizations") return Json(new[] { new { id = "organization-7", name = "Support team" } });
            if (path == "/api/v1/integration-credentials/") return Json(Array.Empty<object>());
            if (path == "/api/v1/admin/system-connections/activity") return Json(new PairingActivity([], []));
            if (path == "/api/v1/admin/system-connections/")
            {
                ListCount++;
                if (HeldList is { } held) { HeldList = null; ListStarted.TrySetResult(); return Json(await held.Task.WaitAsync(ct)); }
                return Json(Rows);
            }
            if (path.EndsWith("/code", StringComparison.Ordinal)) { GenerateCount++; return Json(new PairingCodeDto("JKLM-NPQR", DateTimeOffset.UtcNow.AddMinutes(5))); }
            if (path.EndsWith("/directory/search", StringComparison.Ordinal))
            {
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                var choices = query["kind"].ToString() switch
                {
                    "netratel" => Choices.NetRatelTenants,
                    "organization" => Choices.RatelDeskOrganizations,
                    _ => Choices.RatelDeskCustomers.Where(customer => customer.ParentId == query["organizationId"].ToString()).ToArray()
                };
                var selected = query.GetValueOrDefault("id").ToString();
                return Json(new CreationLookupResult<PairingChoice>(
                    choices.Where(row => selected.Length == 0 || row.Id == selected).ToList(), choices.Length, false));
            }
            if (path.EndsWith("/directory", StringComparison.Ordinal))
            {
                if (FailDirectory) throw new HttpRequestException("Synthetic unavailable directory.");
                if (HeldDirectory is { } held) { HeldDirectory = null; DirectoryStarted.TrySetResult(); return Json(await held.Task.WaitAsync(ct)); }
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                return Json(Choices.References(query.GetValueOrDefault("tenantId"), query.GetValueOrDefault("organizationId"), query.GetValueOrDefault("customerId"), query.GetValueOrDefault("hint")));
            }
            if (path.EndsWith("/pair", StringComparison.Ordinal))
            {
                PairRequests.Add((await request.Content!.ReadFromJsonAsync<PairingConnectRequest>(ct))!);
                if (LoseFirstPairResponse && PairRequests.Count == 1) throw new HttpRequestException("Synthetic lost success response");
                if (RejectPairCode) return Json(new { code = "pairing_code_rejected", message = "The pairing code is wrong, expired or replaced. Generate a current code and try again.", reference = "rejected-code-ref" }, HttpStatusCode.Unauthorized);
                if (ExpirePairSession) return new(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
                return Json(Paired());
            }
            if (path.EndsWith("/test", StringComparison.Ordinal))
            {
                TestCount++;
                if (HeldTest is { } held) { HeldTest = null; TestStarted.TrySetResult(); return Json(await held.Task.WaitAsync(ct)); }
                return FailTest ? Json(new { message = "The peer is unavailable. Retry this connection.", reference = "test-unavailable" }, HttpStatusCode.ServiceUnavailable)
                    : Json(new PairingTestResult(true, "Current mapping and permissions verified", DateTimeOffset.UtcNow));
            }
            if (request.Method == HttpMethod.Put)
            {
                var mapping = (await request.Content!.ReadFromJsonAsync<PairingMapping>(ct))!; Saves.Add(mapping);
                return FailSave ? Json(new { message = "Choose a customer that belongs to the selected organization.", reference = "pairing-test-ref" }, HttpStatusCode.BadRequest) : Json(Paired(mapping, "connected"));
            }
            if (request.Method == HttpMethod.Delete)
            {
                var id = path.Split('/').Last(); DeletedMappingIds.Add(id);
                Rows.RemoveAll(row => row.Id == id || row.PairId == id);
                return new(HttpStatusCode.NoContent);
            }
            throw new InvalidOperationException($"Unexpected connection request: {request.Method} {path}");
        }
        private static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
    }
}
