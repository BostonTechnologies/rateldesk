using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Helpdesk.Shared.Pairing;

namespace Helpdesk.Infrastructure.Pairing;

public sealed partial class PairingTransport
{
    public static string Replica { get; } = $"{Environment.MachineName}/{Environment.ProcessId}";
    internal static readonly HttpRequestOptionsKey<Action<string>> NetworkStage = new("Pairing.NetworkStage");

    private sealed class Hop(Guid id, string stage)
    {
        public Guid Id { get; } = id;
        public string Stage { get; } = stage;
        public string Reference { get; } = Guid.NewGuid().ToString("N");
        public string Reason { get; set; } = "address";
        public string? PeerStage { get; private set; }
        public string? PeerReference { get; private set; }

        public void ReadPeer(JsonElement root, PairingExchangeRequest? exchange)
        {
            if (exchange is null || root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("hop", out var value) || value.ValueKind != JsonValueKind.Object) return;
            var peer = value.Deserialize<PairingHop>(Json);
            if (peer is not { Stage: "reverse-entered" or "reverse-api" or "reverse-web", Reference.Length: 32 } ||
                peer.OperationId != Id || !Guid.TryParseExact(peer.Reference, "N", out var reference) || reference == Guid.Empty ||
                PairingCodeRedaction.Apply(peer.Reference, exchange.Code) != peer.Reference) return;
            PeerReference = reference.ToString("N");
            PeerStage = peer.Stage;
        }
    }

    public async Task<PairingMetadata> DiscoverAsync(string address, CancellationToken ct,
        Guid? operationId = null, bool reverse = false, bool httpsOnly = false)
    {
        // Bound all discovery hops together. Leave room for verification and commit inside the 23 s exchange.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(16));
        var id = operationId ?? Guid.NewGuid();
        Task<PairingMetadata> ReadAsync(string target, string stage, PairingMetadata? pinned) =>
            ObserveAsync(new Hop(id, reverse ? "reverse-" + stage : "discovery-" + stage), async hop =>
            {
                if (httpsOnly && !Origin(target).StartsWith("https://", StringComparison.Ordinal))
                    throw new PairingFailure("invalid_address", "Discovery checks require HTTPS origins.", 422);
                var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
                var proof = await SendCoreAsync<PairingMetadataProof>(Origin(target), "/metadata", HttpMethod.Get, null, null, null, budget.Token, nonce, null, hop);
                hop.Reason = "proof-validation";
                VerifyProof(proof, nonce);
                ValidateMetadata(proof.Metadata);
                if (proof.Metadata.Product != "netratel")
                    throw new PairingFailure("wrong_product", "Choose the NetRatel address.");
                if (httpsOnly && (!Origin(proof.Metadata.WebOrigin).StartsWith("https://", StringComparison.Ordinal) ||
                    !Origin(proof.Metadata.ApiOrigin).StartsWith("https://", StringComparison.Ordinal)))
                    throw new PairingFailure("invalid_address", "Discovery checks require HTTPS origins.", 422);
                if (pinned is not null && pinned != proof.Metadata)
                    throw new PairingFailure("identity_mismatch", "The Web and API addresses identify different installations.", 502);
                return proof.Metadata;
            }, ct);

        var metadata = await ReadAsync(address, "entered", null);
        var origin = Origin(address);
        if (origin != Origin(metadata.ApiOrigin)) _ = await ReadAsync(metadata.ApiOrigin, "api", metadata);
        if (httpsOnly && origin != Origin(metadata.WebOrigin)) _ = await ReadAsync(metadata.WebOrigin, "web", metadata);

        return metadata;
    }

    internal Task<PairingExchangeResponse> ExchangeAsync(PairingMetadata peer, PairingExchangeRequest exchange,
        Action<PairingExchangeResponse> verify, CancellationToken ct) =>
        ObserveAsync(new Hop(Guid.Parse(exchange.OperationId), "exchange"), async hop =>
        {
            var response = await SendCoreAsync<PairingExchangeResponse>(peer.ApiOrigin, "/exchange", HttpMethod.Post,
                exchange, null, null, ct, null, null, hop);
            hop.Reason = "proof-validation";
            verify(response);
            return response;
        }, ct);

    internal Task<bool> DeliverDeleteAsync(string origin, string route, string secret, string peer, string caller,
        Guid reference, CancellationToken ct) =>
        ObserveAsync(new Hop(reference, "cleanup"), hop => SendCoreAsync<bool>(origin, route, HttpMethod.Delete,
            null, secret, peer, ct, null, caller, hop), ct);

    internal Task<T> FinalizeAsync<T>(Guid id, Func<Task<T>> save) =>
        ObserveAsync(new Hop(id, "local-finalization") { Reason = "storage" }, _ => save(), CancellationToken.None);

    private async Task<T> ObserveAsync<T>(Hop hop, Func<Hop, Task<T>> action, CancellationToken caller)
    {
        var start = Stopwatch.GetTimestamp();
        var result = "interrupted";
        try
        {
            var value = await action(hop);
            result = "ok";
            return value;
        }
        catch (Exception ex) when (ex is PairingFailure or HttpRequestException or IOException or OperationCanceledException or
            DbUpdateException or System.Data.Common.DbException or CryptographicException or InvalidOperationException or ArgumentException or JsonException)
        {
            result = Reason(ex, hop.Reason);
            if (caller.IsCancellationRequested && ex is OperationCanceledException) throw;
            if (ex is PairingFailure { Status: 410 } && hop.Stage == "local-finalization") throw;
            var failure = ex as PairingFailure;
            var status = failure?.Status ?? (ex is OperationCanceledException ? 504 : 502);
            var code = failure?.Code ?? (status == 504 ? "peer_timeout" : "peer_unavailable");
            if (hop.Reason == "peer-http")
            {
                // Never pass arbitrary peer codes, text, URLs or payloads through setup errors.
                if (hop.Stage == "exchange" && status is 401 or 403 or 409 or 410 &&
                    code is "pairing_code_rejected" or "pairing_code_used" or "pairing-code-invalid" or "pairing-retry-unavailable")
                    result = "code-rejected";
                else if (status is >= 400 and < 500) result = "peer-rejected";
                code = result == "code-rejected" ? "pairing-code-invalid" : "peer-rejected";
            }
            var guidance = hop.Stage switch
            {
                "local-finalization" => "The peer accepted pairing. Check local storage and resume the same operation.",
                "exchange" when result == "code-rejected" => "The peer rejected this code. Check existing connections and use a fresh code.",
                "exchange" when result == "peer-rejected" => "The peer rejected the exchange. Check permissions and peer configuration before retrying.",
                "exchange" when hop.PeerStage is not null => "The peer could not verify the return path. Check reverse discovery and resume this operation.",
                "exchange" => "The exchange outcome is unknown. Resume this operation to recover the result.",
                _ when hop.Stage.StartsWith("reverse-", StringComparison.Ordinal) => "Reverse discovery failed before redemption.",
                _ => "No exchange was sent on this try. Check the peer address, DNS and trusted TLS, then retry."
            };
            if (hop.Stage == "local-finalization") { status = 503; code = "connection-storage-unavailable"; }
            var message = $"{hop.Stage} ({result}). {guidance}";
            if (hop.PeerStage is not null) message += $" Peer {hop.PeerStage} reference {hop.PeerReference}.";
            throw new PairingFailure(code, message, status)
            {
                Hop = new(hop.Id, hop.Stage, result, hop.Reference, hop.PeerStage, hop.PeerReference)
            };
        }
        finally
        {
            logger?.Log(result == "ok" ? LogLevel.Information : LogLevel.Warning,
                "System pairing Replica={Replica} OperationId={OperationId} Reference={Reference} Stage={Stage} Reason={Reason} ElapsedMs={ElapsedMs} PeerStage={PeerStage} PeerReference={PeerReference}",
                Replica, hop.Id, hop.Reference, hop.Stage, result, Stopwatch.GetElapsedTime(start).TotalMilliseconds, hop.PeerStage, hop.PeerReference);
        }
    }

    private static string Reason(Exception error, string current)
    {
        for (Exception? ex = error; ex is not null; ex = ex.InnerException)
        {
            if (ex.Data.Contains("Pairing.NetworkPolicyRejected")) return "address-blocked";
            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }) return "dns";
            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or
                System.Security.Authentication.AuthenticationException) return "tls";
        }
        return current;
    }
}
