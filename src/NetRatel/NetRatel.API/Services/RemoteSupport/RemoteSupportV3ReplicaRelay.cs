using System.Net;
using Microsoft.AspNetCore.Http.Features;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed record RemoteSupportV3ReplicaRoute(bool Agent = false, bool Media = false, bool Voice = false);

internal sealed class RemoteSupportV3ReplicaRelay(RemoteSupportV3ReplicaPeers peers, RemoteSupportV3EdgeDirectory directory,
    RemoteSupportV3Admission admission, IHttpForwarder forwarder, ILogger<RemoteSupportV3ReplicaRelay> logger) : IDisposable
{
    private long _failures;
    private long _lastSuccess;
    internal long Failures => Interlocked.Read(ref _failures);
    internal long LastSuccess => Interlocked.Read(ref _lastSuccess);
    private const string PeerInstanceHeader = "X-NetRatel-Support-Peer-Instance";
    private readonly IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> _mediaTransports = peers.CreateTransports();
    private readonly IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> _priorityTransports = peers.CreateTransports();
    private readonly IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> _voiceTransports = peers.CreateTransports();
    // Agent and browser plus one attachment authenticating during teardown.
    // The owner still permits exactly one live generation.
    private readonly RelayBudget _voice = new(48, 12, 3);
    private readonly RelayBudget _media = new(128, 64, 3);
    private readonly RelayBudget _priority = new(48, 12, 6);
    private static readonly ForwarderRequestConfig ForwarderConfig = new()
    {
        ActivityTimeout = TimeSpan.FromMinutes(6),
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };
    private static readonly ForwarderRequestConfig WebSocketConfig = new()
    {
        ActivityTimeout = TimeSpan.FromMinutes(6),
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        var privateIngress = http.Connection.LocalPort == peers.Port;
        if (http.GetEndpoint()?.Metadata.GetMetadata<RemoteSupportV3ReplicaRoute>() is not { } route)
        {
            if (privateIngress) http.Response.StatusCode = StatusCodes.Status404NotFound;
            else await next(http).ConfigureAwait(false);
            return;
        }

        if (privateIngress && http.Request.Headers[PeerInstanceHeader] != peers.Instance.ToString("D"))
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        http.Request.Headers.Remove(PeerInstanceHeader);

        var client = GetClient(http, route.Agent);
        var voice = route.Voice || http.WebSockets.IsWebSocketRequest && http.Request.Query["voice"] == "1" &&
            http.Request.Path.Value?.EndsWith("/control", StringComparison.Ordinal) == true;
        var media = route.Media ||
            http.WebSockets.IsWebSocketRequest && http.Request.Path.Value?.EndsWith("/viewer", StringComparison.Ordinal) == true;
        var plane = new KeyValuePair<string, object?>("plane", voice ? "voice" : media ? "media" : "priority");
        using var slot = (voice ? _voice : media ? _media : _priority).TryAcquire(client);
        if (slot is null)
        {
            RemoteSupportV3Diagnostics.Admission.Add(1, plane, new KeyValuePair<string, object?>("outcome", "capacity"));
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var ct = http.RequestAborted;
        RemoteSupportV3EdgeLocation? location;
        try
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            if (!route.Agent && (await admission.ReadLoginAsync(http).ConfigureAwait(false) is not { } login ||
                !await admission.IsAuthorizedAsync(login, client, lookup.Token).ConfigureAwait(false)))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!client.IsValid)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            location = await directory.FindAsync(client, lookup.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && failure is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Remote Support replica lookup failed ({FailureType}).", failure.GetType().Name);
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (location?.Instance == peers.Instance && location.Replica == peers.Replica ||
            location is null && !route.Agent && !privateIngress)
        {
            await next(http).ConfigureAwait(false);
            return;
        }
        var transports = voice ? _voiceTransports : media ? _mediaTransports : _priorityTransports;
        if (privateIngress || location is null || !transports.TryGetValue(location.Replica, out var peer))
        {
            RemoteSupportV3Diagnostics.Admission.Add(1, plane, new KeyValuePair<string, object?>("outcome", "peer_unavailable"));
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = route.Agent ? null : 4096;

        RemoteSupportV3Diagnostics.Admission.Add(1, plane, new KeyValuePair<string, object?>("outcome", "forwarded"));
        RemoteSupportV3Diagnostics.ActiveReplicaForwards.Add(1, plane);
        try
        {
            var config = http.WebSockets.IsWebSocketRequest ? WebSocketConfig : ForwarderConfig;
            var result = await forwarder.SendAsync(http, peer.Address.AbsoluteUri, peer.Transport, config,
                new PeerTransform(location.Instance), ct).ConfigureAwait(false);
            if (result == ForwarderError.None && http.Response.StatusCode < 400)
                Interlocked.Exchange(ref _lastSuccess, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            else if (!ct.IsCancellationRequested)
                Interlocked.Increment(ref _failures);
            if (result != ForwarderError.None && !ct.IsCancellationRequested)
                logger.LogInformation("Remote Support forwarding ended for replica {Replica}, presence epoch {Epoch}: {ForwarderError}.",
                    location.Replica, location.Agent.ConnectionEpoch, result);
        }
        finally { RemoteSupportV3Diagnostics.ActiveReplicaForwards.Add(-1, plane); }
    }

    private static ClientKey GetClient(HttpContext http, bool agent)
    {
        if (agent)
            return AgentGatewayIdentityResolver.TryResolve(http.User, out var identity, out _) && identity is not null
                ? new(identity.TenantId, identity.AgentId) : default;

        return int.TryParse(http.Request.RouteValues["tenantId"]?.ToString(), out var tenant) &&
               Guid.TryParse(http.Request.RouteValues["agentId"]?.ToString(), out var id) ? new(tenant, id) : default;
    }

    public void Dispose()
    {
        foreach (var (_, transport) in _mediaTransports.Values.Concat(_priorityTransports.Values).Concat(_voiceTransports.Values)) transport.Dispose();
    }

    private sealed class PeerTransform(Guid instance) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage request,
            string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(context, request, destinationPrefix, cancellationToken).ConfigureAwait(false);
            request.Headers.Host = null;
            request.Headers.Remove("Forwarded");
            request.Headers.Remove("X-Forwarded-For");
            request.Headers.Remove("X-Forwarded-Host");
            request.Headers.Remove("X-Forwarded-Proto");
            request.Headers.Remove("X-Forwarded-Prefix");
            request.Headers.TryAddWithoutValidation(PeerInstanceHeader, instance.ToString("D"));
        }
    }

    private sealed class RelayBudget(int globalLimit, int tenantLimit, int agentLimit)
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, int> _tenants = [];
        private readonly Dictionary<ClientKey, int> _agents = [];
        private int _active;

        public IDisposable? TryAcquire(ClientKey client)
        {
            lock (_gate)
            {
                var tenant = _tenants.GetValueOrDefault(client.TenantId);
                var agent = _agents.GetValueOrDefault(client);
                if (_active >= globalLimit || tenant >= tenantLimit || agent >= agentLimit) return null;
                _active++;
                _tenants[client.TenantId] = tenant + 1;
                _agents[client] = agent + 1;
                return new Slot(this, client);
            }
        }

        private void Release(ClientKey client)
        {
            lock (_gate)
            {
                _active--;
                Decrement(_tenants, client.TenantId);
                Decrement(_agents, client);
            }
        }

        private static void Decrement<TKey>(Dictionary<TKey, int> entries, TKey key) where TKey : notnull
        {
            if (entries[key] == 1) entries.Remove(key);
            else entries[key]--;
        }

        private sealed class Slot(RelayBudget budget, ClientKey client) : IDisposable
        {
            public void Dispose() => budget.Release(client);
        }
    }
}
