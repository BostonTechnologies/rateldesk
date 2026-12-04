using System.Net;
using System.Net.Http.Headers;
using Microsoft.JSInterop;

namespace HelpDesk.NewWeb.Services;

/// <summary>Uses the current browser session for interactive Support Routing requests.</summary>
internal static class SupportRoutingBrowserApi
{
    private const string ApiPrefix = "/api/v1/support/";
    private const string BrowserPrefix = "/session/support-routing/";

    public static void MapSupportRoutingBrowserApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapMethods(BrowserPrefix + "{**resource}", ["GET", "POST", "PUT", "DELETE"], RelayAsync).AllowAnonymous();

    public static HttpClient CreateClient(IHttpClientFactory clients, IHttpContextAccessor context, IJSRuntime js)
    {
        var upstream = clients.CreateClient("HelpdeskApi");
        return new HttpClient(new SessionHandler(upstream, context, js)) { BaseAddress = upstream.BaseAddress };
    }

    private static async Task RelayAsync(HttpContext context, string resource, IHttpClientFactory clients)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (context.Request.Headers["Sec-Fetch-Site"] != "same-origin" ||
            context.Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!IsSupportResource(resource))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), ApiPrefix + resource + context.Request.QueryString);
        if (context.Request.HasJsonContentType())
        {
            request.Content = new StreamContent(context.Request.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var client = clients.CreateClient("HelpdeskApi");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.NoContent) return;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "text/plain";
        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static bool IsSupportResource(string resource)
    {
        var segments = resource.TrimEnd('/').Split('/');
        return segments.All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')) && (segments[0] switch
        {
            "groups" => segments.Length <= 4 && (segments.Length < 3 || segments[2] == "members"),
            "coverage" or "notification-subscriptions" => segments.Length <= 2,
            "group-assignment-notifications" => segments.Length == 1,
            "organizations" => segments.Length == 3 && segments[2] == "recipient-preview",
            "bootstrap" => segments is [_, "defaults"],
            _ => false
        });
    }

    private sealed class SessionHandler(HttpClient upstream, IHttpContextAccessor context, IJSRuntime js) : HttpMessageHandler
    {
        private bool browser;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // A full-page GET can render with that request's identity. Dialog continuations
            // must authenticate from the browser's current cookie through a new Web request.
            browser |= request.Method != HttpMethod.Get || context.HttpContext is null ||
                context.HttpContext.Request.Path.StartsWithSegments("/_blazor");
            if (!browser) return await upstream.GetAsync(request.RequestUri, ct);
            var path = request.RequestUri!.AbsolutePath;
            if (!path.StartsWith(ApiPrefix, StringComparison.Ordinal)) throw new InvalidOperationException("Unsupported routing request.");
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", ct, "./js/support-routing-api.js");
            var response = await module.InvokeAsync<BrowserResponse>("send", ct,
                BrowserPrefix + path[ApiPrefix.Length..] + request.RequestUri.Query, request.Method.Method, body);
            var content = new MemoryStream();
            if (response.Body is { } browserBody)
            {
                await using var reference = browserBody;
                await using var stream = await reference.OpenReadStreamAsync(reference.Length, ct);
                await stream.CopyToAsync(content, ct);
            }
            content.Position = 0;
            return new HttpResponseMessage((HttpStatusCode)response.Status)
            {
                Content = new StreamContent(content), RequestMessage = request
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) upstream.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed record BrowserResponse(int Status, IJSStreamReference? Body);
}
