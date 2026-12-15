using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.Infrastructure.SystemPairing;

public sealed partial class PairingService
{
    private static PairingException Unavailable() => new(410, "pairing-retry-unavailable",
        "This attempt expired, was deleted or was replaced. Check existing connections before pairing with a fresh code.");

    private static string State(PairingConnectAttempt attempt, SystemPairRecord pair, DateTimeOffset now)
    {
        if (pair.DeletedAtUtc is not null || attempt.PairRevision != pair.Revision) return "superseded";
        if (attempt.Rejected) return "rejected";
        if (attempt.ExpiresAtUtc <= now) return "expired";
        if (attempt.Completed) return pair.ProtectedOutboundSecret is null ? "superseded" : "complete";
        return attempt.ProtectedResponse is null ? "awaiting-peer" : "finalization-pending";
    }

    public async Task<PairingDiscoveryResult> CheckAsync(string address, ClaimsPrincipal actor, CancellationToken ct)
    {
        await authority.RequireAdministratorAsync(actor, ct);
        var operation = Guid.NewGuid();
        var peer = await transport.DiscoverAsync(address, "rateldesk", ct, operation, httpsOnly: true);
        return new(PairingTransport.Replica, operation, peer.InstallationId, peer.WebOrigin, peer.ApiOrigin, Hash(Json(peer)));
    }

    public async Task<PairingActivity> ActivityAsync(ClaimsPrincipal actor, Guid? operationId, CancellationToken ct)
    {
        await authority.RequireAdministratorAsync(actor, ct);
        var owner = PairingAuthority.ActorId(actor);
        var now = clock.GetUtcNow();
        var attempts = await (from a in db.Set<PairingConnectAttempt>().AsNoTracking()
                              join p in db.Set<SystemPairRecord>().AsNoTracking() on a.PairId equals p.Id
                              where (a.OwnerId ?? p.AdministratorId) == owner &&
                                    (operationId == null || a.OperationId == operationId)
                              orderby a.ExpiresAtUtc descending
                              select new { Attempt = a, Pair = p }).Take(25).ToListAsync(ct);
        var operations = attempts.Select(x => new PairingOperationStatus(x.Attempt.OperationId, x.Pair.Id,
            State(x.Attempt, x.Pair, now), x.Attempt.ExpiresAtUtc)).ToArray();
        var instance = await authority.CanManageInstanceAsync(actor, ct);
        var cleanup = await db.Set<PairingCleanupRecord>().AsNoTracking()
            .Where(x => x.OwnerId == owner || instance).OrderByDescending(x => x.ExpiresAtUtc).Take(25)
            .Select(x => new PairingCleanupStatus(x.Id, x.PairId, x.MappingId, x.Outcome ?? "pending", x.Attempts, x.Reason))
            .ToArrayAsync(ct);
        return new(operations, cleanup);
    }

    public Task<PairingConnectionDto> ResumeAsync(Guid operationId, ClaimsPrincipal actor, CancellationToken ct) =>
        ConnectCoreAsync(operationId, null, actor, ct);

    public Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, ClaimsPrincipal actor, CancellationToken ct) =>
        ConnectCoreAsync(request?.OperationId ?? Guid.Empty, request, actor, ct);

    private async Task<(PairingConnectAttempt Attempt, SystemPairRecord Pair)?> FindAttemptAsync(
        Guid operationId, string owner, bool required, CancellationToken ct)
    {
        var attempt = await db.Set<PairingConnectAttempt>().SingleOrDefaultAsync(x => x.OperationId == operationId, ct);
        if (attempt is null)
        {
            if (required) throw Unavailable();
            return null;
        }
        var pair = await db.Set<SystemPairRecord>().SingleOrDefaultAsync(x => x.Id == attempt.PairId, ct);
        // Deletion deliberately erases the ciphertext. Check the tombstone and generation first.
        if (pair is null || (attempt.OwnerId ?? pair.AdministratorId) != owner ||
            State(attempt, pair, clock.GetUtcNow()) is "expired" or "superseded" or "rejected") throw Unavailable();
        await authority.RequireAdministratorAsync(PairingAuthority.Retained(pair.AdministratorId), ct);
        return (attempt, pair);
    }

    private async Task<PairingConnectionDto> ConnectCoreAsync(Guid operationId, PairingConnectRequest? request,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        await authority.RequireAdministratorAsync(actor, ct);
        if (operationId == Guid.Empty || request is not null && request.PairingCode is not { Length: > 0 and <= 32 })
            throw new PairingException(422, "operation-required", "Start this pairing operation again.");
        var owner = PairingAuthority.ActorId(actor);
        db.ChangeTracker.Clear();
        var previous = await FindAttemptAsync(operationId, owner, request is null, ct);
        var local = await MetadataAsync(ct);
        if (request is null && previous is { Attempt.Completed: true } done)
        {
            ValidateAttempt(done.Attempt, done.Pair, local, null);
            return ToDto(done.Pair, null);
        }
        var address = request?.Address ?? Read<PairingMetadata>(previous!.Value.Pair.PeerMetadataJson).WebOrigin;
        var peer = await transport.DiscoverAsync(address, "rateldesk", ct, operationId);
        if (peer.InstallationId == local.InstallationId)
            throw new PairingException(422, "same-installation", "Choose the other product’s installation.");
        PairingExchangeRequest exchange;
        PairingConnectAttempt attempt;
        SystemPairRecord pair;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(ct);
            db.ChangeTracker.Clear();
            var existing = await FindAttemptAsync(operationId, owner, previous is not null, ct);
            if (existing is { } retained)
            {
                (attempt, pair) = retained;
                if (peer != Read<PairingMetadata>(pair.PeerMetadataJson)) throw Unavailable();
                exchange = ValidateAttempt(attempt, pair, local, request);
                if (attempt.Completed) return ToDto(pair, null);
            }
            else
            {
                pair = await EnsurePairAsync(peer, owner, true, ct);
                exchange = new(request!.PairingCode, operationId, local, Unprotect(pair.Id + "/inbound", pair.ProtectedInboundSecret));
                using var key = await signing.GetSigningKeyAsync(ct);
                exchange = exchange with { Signature = Convert.ToBase64String(key.Rsa.SignData(Encoding.UTF8.GetBytes(Json(exchange)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) };
                attempt = new PairingConnectAttempt
                {
                    OperationId = operationId, OwnerId = owner, PairId = pair.Id, PairRevision = pair.Revision,
                    RequestHash = Hash(Json(exchange)), ProtectedRequest = Protect(pair.Id + "/connect", Json(exchange)),
                    ExpiresAtUtc = clock.GetUtcNow().AddMinutes(10)
                };
                db.Add(attempt);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        var response = attempt.ProtectedResponse is null
            ? await SubmitAsync(peer, exchange, attempt, ct)
            : Read<PairingExchangeResponse>(Unprotect(pair.Id + "/accepted", attempt.ProtectedResponse));
        if (attempt.ProtectedResponse is not null) VerifyResponse(peer, pair.Id, response);
        return await transport.FinalizeAsync(operationId, async () =>
        {
            // Checkpoint only a verified response. A failed local commit can then resume without another POST.
            if (attempt.ProtectedResponse is null)
            {
                await using var checkpoint = await db.Database.BeginTransactionAsync(ct);
                await LockAsync(ct);
                db.ChangeTracker.Clear();
                var current = (await FindAttemptAsync(operationId, owner, true, ct))!.Value;
                if (current.Attempt.Completed) return ToDto(current.Pair, null);
                current.Attempt.ProtectedResponse = Protect(pair.Id + "/accepted", Json(response));
                await db.SaveChangesAsync(ct);
                await checkpoint.CommitAsync(ct);
            }
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(ct);
            db.ChangeTracker.Clear();
            (attempt, pair) = (await FindAttemptAsync(operationId, owner, true, ct))!.Value;
            if (attempt.Completed) return ToDto(pair, null);
            if (pair.ProtectedOutboundSecret is not null && !Same(Unprotect(pair.Id + "/outbound", pair.ProtectedOutboundSecret), response.InboundSecret))
            {
                await RevokePairMappingsAsync(pair.Id, ct);
                pair.Revision++;
            }
            pair.ProtectedOutboundSecret = Protect(pair.Id + "/outbound", response.InboundSecret);
            attempt.PairRevision = pair.Revision;
            attempt.Completed = true;
            attempt.ProtectedResponse = null;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return ToDto(pair, null);
        });
    }

    private PairingExchangeRequest ValidateAttempt(PairingConnectAttempt attempt, SystemPairRecord pair,
        PairingMetadata local, PairingConnectRequest? request)
    {
        var exchange = Read<PairingExchangeRequest>(Unprotect(pair.Id + "/connect", attempt.ProtectedRequest));
        if (exchange.OperationId != attempt.OperationId || exchange.Peer != local ||
            !Same(attempt.RequestHash, Hash(Json(exchange))) || !Same(Hash(exchange.InboundSecret), pair.InboundSecretHash) ||
            request is not null && NormalizeCode(exchange.Code) != NormalizeCode(request.PairingCode)) throw Unavailable();
        return exchange;
    }

    private async Task<PairingExchangeResponse> SubmitAsync(PairingMetadata peer, PairingExchangeRequest exchange,
        PairingConnectAttempt attempt, CancellationToken ct)
    {
        try { return await transport.ExchangeAsync(peer, exchange, response => VerifyResponse(peer, attempt.PairId, response), ct); }
        catch (PairingException error) when (error.Hop?.Reason == "code-rejected")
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
            if (!rsa.VerifyData(Encoding.UTF8.GetBytes(Json(response with { Signature = "" })), Convert.FromBase64String(response.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException();
        }
        catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException)
        { throw new PairingException(403, "exchange-response-proof-invalid", "The peer could not authenticate its pairing response."); }
        if (response.PairId != pairId || response.Peer != peer || !SecretValid(response.InboundSecret))
            throw new PairingException(502, "exchange-response-invalid", "The peer’s pairing response does not match this installation.");
    }
}
