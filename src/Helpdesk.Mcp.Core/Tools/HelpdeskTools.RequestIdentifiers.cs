using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Helpdesk.Mcp.Tools;

public sealed partial class HelpdeskTools
{
    private const string RequestIdentifierLookup =
        "Use the authorized helpdesk_requests list operation. Put the tracking ID in request.query, set request.view to all, and match the exact trackingId in the results to obtain its id.";
    internal const string RequestIdentifierDescription = "Canonical request UUID from the id field. " + RequestIdentifierLookup;

    [GeneratedRegex(@"\AREQ-[A-Z0-9]+(?:-[A-Z0-9]+)*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestTrackingIdPattern();

    private HelpdeskToolResponse? RequestIdentifierDiagnostic(string? value, string field = "request.requestId")
    {
        var id = value?.Trim();
        if (id is null || id.Length > 128 || !RequestTrackingIdPattern().IsMatch(id)) return null;

        return Response(false, "validation_failed",
            $"{field} requires a canonical request UUID. {RequestIdentifierLookup}",
            new JsonObject
            {
                ["field"] = field,
                ["expectedIdentifier"] = "request_uuid",
                ["receivedIdentifier"] = "tracking_id",
                ["lookup"] = new JsonObject
                {
                    ["tool"] = "helpdesk_requests",
                    ["operation"] = "list",
                    ["queryField"] = "request.query",
                    ["view"] = "all",
                    ["matchField"] = "trackingId",
                    ["resultField"] = "id"
                }
            },
            Failure: new HelpdeskToolFailure("request_uuid_required", false));
    }

    private HelpdeskToolResponse? RequestTicketIdentifierDiagnostic(string operation, JsonElement? request)
    {
        if (RequestIdentifierDiagnostic(String(request, "requestId")) is { } diagnostic) return diagnostic;
        if (operation == "queue_options") return RequestIdentifierDiagnostic(String(request, "id"), "request.id");

        var property = operation switch
        {
            "assign" or "assign_self" or "bulk_state" => "ids",
            "bulk_close" => "selection",
            "move_queue" => "tickets",
            _ => null
        };
        if (property is null || request is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty(property, out var entries) || entries.ValueKind != JsonValueKind.Array) return null;

        var index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            if (property == "ids")
            {
                if (entry.ValueKind == JsonValueKind.String &&
                    RequestIdentifierDiagnostic(entry.GetString(), $"request.ids[{index}]") is { } invalidId) return invalidId;
            }
            else if (RequestIdentifierDiagnostic(String(entry, "id"), $"request.{property}[{index}].id") is { } invalidRow)
                return invalidRow;
            index++;
        }
        return null;
    }
}
