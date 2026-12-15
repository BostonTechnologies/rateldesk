using System.Security.Cryptography;
using System.Text;
using Helpdesk.Shared.Pairing;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Pairing;

public sealed partial class SystemPairingService
{
    private static PairingFailure Unavailable() => new("pairing_retry_unavailable",
        "This attempt expired, was deleted or was replaced. Check existing connections before pairing with a fresh code.", 410);

    private static string State(PairingConnectAttempt attempt, SystemPair pair, DateTimeOffset now)
    {
        if (pair.State == "deleted" || attempt.PairGeneration != pair.Generation ||
            pair.ConnectOperationId != attempt.OperationId || pair.OwnerId != attempt.OwnerId) return "superseded";
        if (attempt.Rejected) return "rejected";
        if (attempt.ExpiresAtUtc <= now) return "expired";
        if (attempt.Completed) return pair.State == "paired" && pair.ProtectedOutboundSecret is not null ? "complete" : "superseded";
        return attempt.ProtectedResponse is null ? "awaiting-peer" : "finalization-pending";
    }

    // Pre-upgrade requests have no independent completion marker. Replay the signed receipt
    // within a conservative window instead of inferring success from an older active pair.
    private static PairingConnectAttempt LegacyAttempt(SystemPair pair) => new()
    {
        OperationId = pair.ConnectOperationId!, PairId = pair.Id, OwnerId = pair.OwnerId,
        PairGeneration = pair.Generation, ExpiresAtUtc = pair.UpdatedAtUtc.AddMinutes(10)
    };

    public async Task<PairingDiscoveryResult> CheckAsync(string address, string owner, CancellationToken ct)
    {
        await authority.OwnerAsync(owner, ct);
        var operation = Guid.NewGuid();
        var peer = await transport.DiscoverAsync(address, ct, operation, httpsOnly: true);
        return new(PairingTransport.Replica, operation, peer.InstallationId, peer.WebOrigin, peer.ApiOrigin, Hash(Write(peer)));
    }

    public async Task<PairingActivity> ActivityAsync(string owner, Guid? operationId, CancellationToken ct)
    {
        await authority.OwnerAsync(owner, ct);
        var now = time.GetUtcNow();
        var id = operationId?.ToString("D");
        var attempts = db.Set<PairingConnectAttempt>().AsNoTracking();
        var pairs = db.Set<SystemPair>().AsNoTracking();
        var recent = await (from a in attempts join p in pairs on a.PairId equals p.Id
                            where a.OwnerId == owner && (id == null || a.OperationId == id)
                            orderby a.ExpiresAtUtc descending
                            select new { Attempt = a, Pair = p }).Take(25).ToListAsync(ct);
        var legacy = await pairs.Where(p => p.OwnerId == owner && p.ConnectOperationId != null &&
            (id == null || p.ConnectOperationId == id) && !attempts.Any(a => a.OperationId == p.ConnectOperationId))
            .OrderByDescending(p => p.UpdatedAtUtc).Take(25).ToListAsync(ct);
        var operations = recent.Concat(legacy.Select(p => new { Attempt = LegacyAttempt(p), Pair = p }))
            .OrderByDescending(x => x.Attempt.ExpiresAtUtc).Take(25).Select(x => new PairingOperationStatus(
                Guid.Parse(x.Attempt.OperationId), x.Pair.Id, State(x.Attempt, x.Pair, now), x.Attempt.ExpiresAtUtc)).ToArray();
        var cleanup = await db.Set<PairingCleanup>().AsNoTracking().Where(x => x.OwnerId == owner || x.OwnerId == null)
            .OrderByDescending(x => x.ExpiresAtUtc).Take(25)
            .Select(x => new PairingCleanupStatus(x.Id, x.PairId, x.MappingId, x.Outcome ?? "pending", x.Attempts, x.Reason))
            .ToArrayAsync(ct);
        return new(operations, cleanup);
    }

    public Task<PairingConnectionDto> ResumeAsync(Guid operationId, string owner, CancellationToken ct) =>
        ConnectCoreAsync(operationId, null, owner, ct);

    public Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, string ownerId, CancellationToken ct) =>
        ConnectCoreAsync(Guid.TryParse(request?.OperationId, out var id) ? id : Guid.Empty, request, ownerId, ct);

    private async Task<(PairingConnectAttempt Attempt, SystemPair Pair)?> FindAttemptAsync(
        string id, string owner, bool required, CancellationToken ct)
    {
        var attempt = await db.Set<PairingConnectAttempt>().SingleOrDefaultAsync(x => x.OperationId == id, ct);
        var pair = attempt is null
            ? await db.Set<SystemPair>().SingleOrDefaultAsync(x => x.ConnectOperationId == id, ct)
            : await db.Set<SystemPair>().SingleOrDefaultAsync(x => x.Id == attempt.PairId, ct);
        if (pair is null)
        {
            if (required || attempt is not null) throw Unavailable();
            return null;
        }
        attempt ??= LegacyAttempt(pair);
        if (attempt.OwnerId != owner || State(attempt, pair, time.GetUtcNow()) is "expired" or "superseded" or "rejected" ||
            pair.ProtectedExchangeRequest is null) throw Unavailable();
        return (attempt, pair);
    }

    private async Task<PairingConnectionDto> ConnectCoreAsync(Guid operationId, PairingConnectRequest? request,
        string owner, CancellationToken ct)
    {
        var startedAt = time.GetUtcNow();
        await authority.OwnerAsync(owner, ct);
        if (operationId == Guid.Empty || request is not null && (string.IsNullOrWhiteSpace(request.PairingCode) || request.PairingCode.Length > 32))
            throw new PairingFailure("invalid_pairing_request", "Enter a current pairing code and server address.");
        var id = operationId.ToString("D");
        db.ChangeTracker.Clear();
        var previous = await FindAttemptAsync(id, owner, request is null, ct);
        var metadata = await MetadataAsync(ct);
        if (request is null && previous is { Attempt.Completed: true } done)
        {
            ValidateAttempt(done.Attempt, done.Pair, metadata, null);
            return PairDto(done.Pair);
        }
        var address = request?.Address ?? Read<PairingMetadata>(previous!.Value.Pair.PeerJson).WebOrigin;
        var remote = await transport.DiscoverAsync(address, ct, operationId);
        if (remote.Product != "netratel" || remote.InstallationId == metadata.InstallationId)
            throw new PairingFailure("wrong_product", "Choose the NetRatel address.");
        var pairId = PairId(metadata.InstallationId, remote.InstallationId);
        PairingExchangeRequest exchange;
        PairingConnectAttempt attempt;
        SystemPair pair;
        await using (var tx = await BeginAsync(ct))
        {
            await LockPairAsync(pairId, ct);
            db.ChangeTracker.Clear();
            var existing = await FindAttemptAsync(id, owner, previous is not null, ct);
            if (existing is { } retained)
            {
                (attempt, pair) = retained;
                if (pair.Id != pairId || Read<PairingMetadata>(pair.PeerJson) != remote) throw Unavailable();
                exchange = ValidateAttempt(attempt, pair, metadata, request);
                if (attempt.Completed) return PairDto(pair);
                if (db.Entry(attempt).State == EntityState.Detached)
                {
                    attempt.RequestHash = Hash(Write(exchange));
                    db.Add(attempt);
                }
            }
            else
            {
                if (await db.Set<SystemPair>().AnyAsync(x => x.Id == pairId && x.State == "deleted" && x.UpdatedAtUtc >= startedAt, ct))
                    throw Unavailable();
                pair = await EnsurePairAsync(metadata, remote, owner, ct);
                if (Read<PairingMetadata>(pair.PeerJson).SigningPublicKey != remote.SigningPublicKey)
                    throw new PairingFailure("peer_identity_changed", "The paired installation signing identity changed. Delete the connection before pairing this replacement.", 409);
                exchange = new(request!.PairingCode.Trim(), id, metadata, secrets.Unprotect(pair.ProtectedInboundSecret));
                using var signing = await keys.GetSigningKeyAsync(ct);
                exchange = exchange with { Signature = Convert.ToBase64String(signing.Rsa.SignData(Encoding.UTF8.GetBytes(Write(exchange)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) };
                pair.ConnectOperationId = id;
                pair.ProtectedExchangeRequest = Protect(exchange);
                pair.OwnerId = owner;
                pair.Revision++;
                attempt = new PairingConnectAttempt
                {
                    OperationId = id, OwnerId = owner, PairId = pair.Id, PairGeneration = pair.Generation,
                    RequestHash = Hash(Write(exchange)), ExpiresAtUtc = time.GetUtcNow().AddMinutes(10)
                };
                db.Add(attempt);
            }
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }

        var response = attempt.ProtectedResponse is null
            ? await SubmitAsync(remote, exchange, attempt, ct)
            : Unprotect<PairingExchangeResponse>(attempt.ProtectedResponse);
        if (attempt.ProtectedResponse is not null) VerifyResponse(remote, pairId, response);
        return await transport.FinalizeAsync(operationId, async () =>
        {
            if (attempt.ProtectedResponse is null)
            {
                await using var checkpoint = await BeginAsync(ct);
                await LockPairAsync(pairId, ct);
                db.ChangeTracker.Clear();
                var current = (await FindAttemptAsync(id, owner, true, ct))!.Value;
                if (current.Attempt.Completed) return PairDto(current.Pair);
                current.Attempt.ProtectedResponse = Protect(response);
                await db.SaveChangesAsync(ct);
                if (checkpoint is not null) await checkpoint.CommitAsync(ct);
            }
            await using var tx = await BeginAsync(ct);
            await LockPairAsync(pairId, ct);
            db.ChangeTracker.Clear();
            (attempt, pair) = (await FindAttemptAsync(id, owner, true, ct))!.Value;
            if (attempt.Completed) return PairDto(pair);
            if (pair.ProtectedOutboundSecret is not null && Hash(secrets.Unprotect(pair.ProtectedOutboundSecret)) != Hash(response.InboundSecret))
                await RenewGenerationAsync(pair, ct, rotateInbound: false);
            pair.ProtectedOutboundSecret = secrets.Protect(response.InboundSecret);
            pair.State = "paired";
            pair.PeerJson = Write(remote);
            pair.Revision++;
            pair.UpdatedAtUtc = time.GetUtcNow();
            attempt.PairGeneration = pair.Generation;
            attempt.Completed = true;
            attempt.ProtectedResponse = null;
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return PairDto(pair);
        });
    }

    private PairingExchangeRequest ValidateAttempt(PairingConnectAttempt attempt, SystemPair pair, PairingMetadata local,
        PairingConnectRequest? request)
    {
        var exchange = Unprotect<PairingExchangeRequest>(pair.ProtectedExchangeRequest!);
        if (exchange.OperationId != attempt.OperationId || exchange.Peer != local ||
            attempt.RequestHash.Length != 0 && !Matches(attempt.RequestHash, Hash(Write(exchange))) ||
            !Matches(pair.InboundSecretHash, SecretHash(pair.Salt, exchange.InboundSecret)) ||
            request is not null && exchange.Code != request.PairingCode.Trim()) throw Unavailable();
        return exchange;
    }

    private async Task<PairingExchangeResponse> SubmitAsync(PairingMetadata peer, PairingExchangeRequest exchange,
        PairingConnectAttempt attempt, CancellationToken ct)
    {
        try { return await transport.ExchangeAsync(peer, exchange, response => VerifyResponse(peer, attempt.PairId, response), ct); }
        catch (PairingFailure error) when (error.Hop?.Reason == "code-rejected")
        {
            await db.Set<PairingConnectAttempt>().Where(x => x.OperationId == attempt.OperationId && !x.Completed && x.ProtectedResponse == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Rejected, true), ct);
            throw;
        }
    }

    private static void VerifyResponse(PairingMetadata peer, string pairId, PairingExchangeResponse response)
    {
        try
        {
            if (response?.Peer is null || response.Signature is not { Length: > 0 and <= 8192 }) throw new CryptographicException();
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(peer.SigningPublicKey), out _);
            if (!rsa.VerifyData(Encoding.UTF8.GetBytes(Write(response with { Signature = "" })), Convert.FromBase64String(response.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException();
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        { throw new PairingFailure("peer_identity_unproven", "The peer could not prove ownership of this pairing response.", 403); }
        if (response.Peer != peer || response.PairId != pairId || !ValidSecret(response.InboundSecret))
            throw new PairingFailure("invalid_exchange", "The pairing response does not match the selected installation.", 502);
    }
}
