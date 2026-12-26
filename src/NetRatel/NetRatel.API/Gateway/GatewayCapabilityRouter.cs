using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.API.Gateway;

internal sealed record GatewayCapabilityReadRoute(GatewayCapability Capability, bool AllowHead = false);

internal sealed record GatewayTerminalPostRoute(int MaximumBodyBytes = 16 * 1024);

internal readonly record struct GatewayCapabilityRouteResolution(GatewayCapabilityLease? Lease = null, IResult? Response = null)
{
    public Guid? RegistrationId => Lease?.RegistrationId;
}

internal sealed class GatewayCapabilityRouter(
    Guid replicaId,
    Guid instanceId,
    int privatePort,
    IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> peers,
    Func<ClientKey, GatewayCapability, CancellationToken, Task<GatewayCapabilityLease?>> findOwner,
    IHttpForwarder forwarder,
    ILogger<GatewayCapabilityRouter> logger) : IDisposable
{
    internal const string FenceHeader = "X-NetRatel-Gateway-Peer-Fence";
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(3);
    private static readonly ForwarderRequestConfig ForwarderConfig = new()
    {
        ActivityTimeout = TimeSpan.FromSeconds(45),
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };
    private readonly SemaphoreSlim _forwards = new(48);

    public static bool Handles(HttpContext http) => CapabilityFor(http) is not null;

    private static GatewayCapability? CapabilityFor(HttpContext http)
    {
        if (GetTerminalPostRoute(http) is not null) return GatewayCapability.Terminal;
        return http.GetEndpoint()?.Metadata.GetMetadata<GatewayCapabilityReadRoute>() is { } route &&
            (HttpMethods.IsGet(http.Request.Method) || route.AllowHead && HttpMethods.IsHead(http.Request.Method))
            ? route.Capability : null;
    }

    private static GatewayTerminalPostRoute? GetTerminalPostRoute(HttpContext http) => HttpMethods.IsPost(http.Request.Method)
        ? http.GetEndpoint()?.Metadata.GetMetadata<GatewayTerminalPostRoute>() : null;

    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Connection.LocalPort != privatePort)
            http.Request.Headers.Remove(FenceHeader);
        else if (http.Connection.ClientCertificate is null || http.Request.Headers[FenceHeader].Count != 1)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (GetTerminalPostRoute(http) is { MaximumBodyBytes: var bodyLimit })
        {
            if (http.Request.ContentLength > bodyLimit)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
                bodySize.MaxRequestBodySize = bodyLimit;
            // Endpoint binding consumes the JSON before policy admission. Keep
            // only explicitly routed terminal requests available for the owner hop.
            http.Request.EnableBuffering(bodyLimit, bodyLimit);
        }

        await next(http).ConfigureAwait(false);
    }

    // The endpoint calls this after its target and operation authorization and before its accepted audit.
    public async Task<GatewayCapabilityRouteResolution> ResolveAsync(HttpContext http, ClientKey target,
        GatewayCapability capability, Func<IResult> unavailable, CancellationToken cancellationToken,
        Guid? expectedRegistration = null, Func<IResult>? stale = null)
    {
        if (CapabilityFor(http) != capability)
            return new(Response: unavailable());

        var privateIngress = http.Connection.LocalPort == privatePort;
        var suppliedFence = http.Request.Headers[FenceHeader];
        GatewayCapabilityLease? owner;
        try
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookup.CancelAfter(LookupBudget);
            owner = await findOwner(target, capability, lookup.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested &&
            failure is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Gateway capability owner lookup failed ({Capability}, {FailureType}).",
                capability, failure.GetType().Name);
            return new(Response: unavailable());
        }

        if (owner is null || owner.Owner.Client != target || owner.Capability != capability)
            return new(Response: unavailable());

        if (expectedRegistration is { } expected && owner.RegistrationId != expected)
            return new(Response: (stale ?? unavailable)());

        var local = owner.ReplicaId == replicaId && owner.InstanceId == instanceId;
        if (privateIngress)
        {
            // Private ingress is a terminal hop. Re-resolve all lease coordinates before dispatch.
            return local && http.Connection.ClientCertificate is not null && suppliedFence.Count == 1 &&
                string.Equals(suppliedFence[0], FormatFence(owner), StringComparison.Ordinal)
                ? new(Lease: owner)
                : new(Response: unavailable());
        }

        if (local) return new(Lease: owner);
        if (!peers.TryGetValue(owner.ReplicaId, out var peer) || !_forwards.Wait(0))
            return new(Response: unavailable());

        try
        {
            if (GetTerminalPostRoute(http) is not null) http.Request.Body.Position = 0;
            var result = await forwarder.SendAsync(http, peer.Address.AbsoluteUri, peer.Transport, ForwarderConfig,
                new OwnerTransform(FormatFence(owner)), cancellationToken).ConfigureAwait(false);
            if (result == ForwarderError.None || http.Response.HasStarted || cancellationToken.IsCancellationRequested)
                return new(Response: Results.Empty);
            logger.LogWarning("Gateway capability forwarding failed ({Capability}, {ForwarderError}).", capability, result);
            return new(Response: unavailable());
        }
        finally
        {
            _forwards.Release();
        }
    }

    internal static string FormatFence(GatewayCapabilityLease owner) => string.Create(CultureInfo.InvariantCulture,
        $"{owner.ReplicaId:D}/{owner.InstanceId:D}/{owner.Owner.Client.TenantId}/{owner.Owner.Client.AgentId:D}/{(short)owner.Capability}/{owner.Owner.ConnectionId:D}/{owner.Owner.Epoch}/{owner.RegistrationId:D}/{owner.Generation}");

    public void Dispose()
    {
        foreach (var (_, transport) in peers.Values) transport.Dispose();
        _forwards.Dispose();
    }

    private sealed class OwnerTransform(string fence) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage request,
            string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(context, request, destinationPrefix, cancellationToken).ConfigureAwait(false);
            request.Headers.Host = null;
            foreach (var header in request.Headers.Select(pair => pair.Key).Where(IsProxyHeader).ToArray())
                request.Headers.Remove(header);
            request.Headers.Remove(FenceHeader);
            request.Headers.TryAddWithoutValidation(FenceHeader, fence);
        }

        private static bool IsProxyHeader(string header) =>
            header.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
            header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            header.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase);
    }
}
