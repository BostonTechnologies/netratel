using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Gateway;

internal static class RemoteSupportV3RdpTransportEndpoint
{
    internal const string Path = "/internal/managed-windows-sign-in/transport";
    internal const string TargetKind = RemoteSupportLifecycleStore.WindowsTarget;
    internal const long ClaimedRoute = 1;
    internal const long AttachedRoute = 2;

    public static void MapRdpTransport(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(Path, RelayAsync).AllowAnonymous().ExcludeFromDescription()
            .WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

    private static async Task RelayAsync(HttpContext http, IConfiguration configuration, OrchestratorDbContext db,
        RemoteSupportV3Runtime runtime, RemoteSupportV3RdpTunnels tunnels, TimeProvider clock,
        ILogger<RemoteSupportV3RdpTunnels> logger, CancellationToken ct)
    {
        if (!await IsGatewayAsync(http, configuration, clock, ct).ConfigureAwait(false))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (http.Request.Protocol != "HTTP/2" || http.Request.ContentType != "application/octet-stream" ||
            !ReadId(http, "X-NetRatel-Sign-In-Session", out var session) ||
            !ReadId(http, "X-NetRatel-Sign-In-Connection", out var connection))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var active = LeaseRows(db, session, connection);
        var now = clock.GetUtcNow();
        var row = await active.AsNoTracking().SingleOrDefaultAsync(item => item.V3RouteEpoch == ClaimedRoute &&
            item.V3RouteExpiresAtUtc > now && item.ExpiresAtUtc > now, ct).ConfigureAwait(false);
        if (row is null || runtime.FindAgent(new ClientKey(row.TenantId, row.AgentId)) is not { } edge ||
            edge.Agent.ConnectionId != row.V3AgentConnectionId || edge.Agent.ConnectionEpoch != row.V3AgentConnectionEpoch ||
            await active.Where(item => item.V3RouteEpoch == ClaimedRoute && item.V3RouteExpiresAtUtc > now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.V3RouteEpoch, AttachedRoute), ct)
                .ConfigureAwait(false) != 1)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        SetDeadline(lifetime, row.V3RouteExpiresAtUtc!.Value, row.ExpiresAtUtc!.Value, clock);
        var monitor = MonitorLeaseAsync(active, lifetime, clock, logger);
        try
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.ContentType = "application/octet-stream";
            await tunnels.RelayAsync(edge, session, http.Request.Body, http.Response.Body, lifetime.Token,
                SendReadyAsync).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or Grpc.Core.RpcException)
        {
            if (http.Response.HasStarted) http.Abort();
            else http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }

        async Task SendReadyAsync(CancellationToken token)
        {
            await http.Response.StartAsync(token).ConfigureAwait(false);
            // The gateway waits for response headers before writing RDP bytes.
            await http.Response.Body.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private static IQueryable<RemoteSupportSessionRecord> LeaseRows(OrchestratorDbContext db, Guid session, Guid connection) =>
        db.RemoteSupportSessions.Where(row => row.Id == session && row.TargetKind == TargetKind &&
            row.ContractVersion == RemoteSupportV3Session.ContractVersion && row.V3RouteOwner == connection && row.TerminalAtUtc == null);

    private static async Task MonitorLeaseAsync(IQueryable<RemoteSupportSessionRecord> active, CancellationTokenSource lifetime,
        TimeProvider clock, ILogger<RemoteSupportV3RdpTunnels> logger)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
            {
                var now = clock.GetUtcNow();
                var row = await active.AsNoTracking().Where(item => item.V3RouteEpoch == AttachedRoute &&
                    item.V3RouteExpiresAtUtc > now && item.ExpiresAtUtc > now)
                    .Select(item => new { item.V3RouteExpiresAtUtc, item.ExpiresAtUtc })
                    .SingleOrDefaultAsync(lifetime.Token).ConfigureAwait(false);
                if (row is null) break;

                SetDeadline(lifetime, row.V3RouteExpiresAtUtc!.Value, row.ExpiresAtUtc!.Value, clock);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            logger.LogDebug("Windows sign-in lease monitor stopped with its transport.");
        }
        catch (Exception error) when (error is Npgsql.NpgsqlException or TimeoutException)
        {
            logger.LogWarning("Windows sign-in lease check failed ({FailureType}).", error.GetType().Name);
        }
        finally { await lifetime.CancelAsync().ConfigureAwait(false); }
    }

    private static void SetDeadline(CancellationTokenSource lifetime, DateTimeOffset routeExpiry, DateTimeOffset sessionExpiry, TimeProvider clock)
    {
        var expiry = routeExpiry < sessionExpiry ? routeExpiry : sessionExpiry;
        var remaining = expiry - clock.GetUtcNow();
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 0, 10_000)));
    }

    internal static async Task<bool> IsGatewayAsync(HttpContext http, IConfiguration configuration, TimeProvider clock, CancellationToken ct)
    {
        var section = configuration.GetSection("RemoteSupport:ManagedWindowsSignIn");
        if (!section.GetValue<bool>("Enabled") || !http.Request.IsHttps || http.Connection.LocalPort <= 0 ||
            http.Connection.LocalPort != section.GetValue<int>("AuthorityPort") ||
            section["GatewayCertificateSha256"] is not { Length: 64 } pin)
            return false;

        var certificate = await http.Connection.GetClientCertificateAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        return certificate is not null && certificate.NotBefore.ToUniversalTime() <= now && certificate.NotAfter.ToUniversalTime() > now &&
            string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadId(HttpContext http, string header, out Guid id) =>
        Guid.TryParseExact(http.Request.Headers[header].ToString(), "D", out id) && id != Guid.Empty;
}
