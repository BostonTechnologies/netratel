using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.API.Gateway;

internal sealed record GatewayCapabilityReadRoute(GatewayCapability Capability, bool AllowHead = false);

internal sealed record GatewayCapabilityPostRoute(GatewayCapability Capability, int MaximumBodyBytes = 16 * 1024,
    int? MemoryBufferBytes = null);

internal sealed record GatewayFileMutationRoute(long? MaximumUploadBytes = null);

internal sealed record GatewayBrowserTerminalRouteMetadata(int? MaximumBodyBytes = null, bool AllowWebSocket = false, bool Streaming = false);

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
    internal Guid ReplicaId => replicaId;
    internal Guid InstanceId => instanceId;
    internal bool IsPrivateIngress(HttpContext http) => http.Connection.LocalPort == privatePort;
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(3);
    private static readonly ForwarderRequestConfig ForwarderConfig = new()
    {
        ActivityTimeout = TimeSpan.FromSeconds(45),
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };
    private static readonly ForwarderRequestConfig WebSocketConfig = new()
    {
        ActivityTimeout = TimeSpan.FromMinutes(6),
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionExact
    };
    private readonly SemaphoreSlim _forwards = new(48);
    private readonly SemaphoreSlim _streams = new(48);

    public static bool Handles(HttpContext http) => CapabilityFor(http) is not null;

    internal async Task<GatewayCapabilityLease?> FindLocalTerminalAsync(ClientKey client, CancellationToken ct)
    {
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(LookupBudget);
        try
        {
            var owner = await findOwner(client, GatewayCapability.Terminal, lookup.Token).ConfigureAwait(false);
            return owner is { Capability: GatewayCapability.Terminal } && owner.Owner.Client == client &&
                owner.ReplicaId == replicaId && owner.InstanceId == instanceId ? owner : null;
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && failure is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Browser terminal owner lookup failed ({FailureType}).", failure.GetType().Name);
            return null;
        }
    }

    private static GatewayCapability? CapabilityFor(HttpContext http)
    {
        if (GetPostRoute(http) is { } post) return post.Capability;
        if (GetFileMutationRoute(http) is not null) return GatewayCapability.File;
        if (GetBrowserRoute(http) is not null) return GatewayCapability.Terminal;
        return http.GetEndpoint()?.Metadata.GetMetadata<GatewayCapabilityReadRoute>() is { } route &&
            (HttpMethods.IsGet(http.Request.Method) || route.AllowHead && HttpMethods.IsHead(http.Request.Method))
            ? route.Capability : null;
    }

    private static GatewayCapabilityPostRoute? GetPostRoute(HttpContext http) => HttpMethods.IsPost(http.Request.Method)
        ? http.GetEndpoint()?.Metadata.GetMetadata<GatewayCapabilityPostRoute>() : null;

    private static GatewayFileMutationRoute? GetFileMutationRoute(HttpContext http) =>
        HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method)
            ? http.GetEndpoint()?.Metadata.GetMetadata<GatewayFileMutationRoute>() : null;

    private static GatewayBrowserTerminalRouteMetadata? GetBrowserRoute(HttpContext http)
    {
        var route = http.GetEndpoint()?.Metadata.GetMetadata<GatewayBrowserTerminalRouteMetadata>();
        if (route is null) return null;
        if (http.WebSockets.IsWebSocketRequest) return route.AllowWebSocket ? route : null;
        return HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsPost(http.Request.Method) ? route : null;
    }

    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Connection.LocalPort != privatePort)
            http.Request.Headers.Remove(FenceHeader);
        else if (http.Connection.ClientCertificate is null || http.Request.Headers[FenceHeader].Count != 1)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var post = GetPostRoute(http);
        var bodyLimit = post?.MaximumBodyBytes ??
            (HttpMethods.IsPost(http.Request.Method) ? GetBrowserRoute(http)?.MaximumBodyBytes : null);
        if (bodyLimit is { } maximumBodyBytes)
        {
            if (maximumBodyBytes <= 0 || http.Request.ContentLength > maximumBodyBytes)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
                bodySize.MaxRequestBodySize = maximumBodyBytes;
            // Endpoint binding consumes the JSON before policy admission. Keep
            // only explicitly routed bounded requests available for the owner hop.
            http.Request.EnableBuffering(post?.MemoryBufferBytes ?? maximumBodyBytes, maximumBodyBytes);
        }
        else if (GetFileMutationRoute(http)?.MaximumUploadBytes is { } uploadLimit)
        {
            if (http.Request.ContentLength > uploadLimit)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
                bodySize.MaxRequestBodySize = uploadLimit;
        }

        await next(http).ConfigureAwait(false);
    }

    // The endpoint calls this after its target and operation authorization and before its accepted audit.
    public async Task<GatewayCapabilityRouteResolution> ResolveAsync(HttpContext http, ClientKey target,
        GatewayCapability capability, Func<IResult> unavailable, CancellationToken cancellationToken,
        Guid? expectedRegistration = null, Func<IResult>? stale = null, Func<IResult>? forwardingFailed = null)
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
        var streamingUpload = GetFileMutationRoute(http) is not null && HttpMethods.IsPut(http.Request.Method);
        var slots = streamingUpload ? _streams : _forwards;
        if (!peers.TryGetValue(owner.ReplicaId, out var peer) || !slots.Wait(0))
            return new(Response: unavailable());

        try
        {
            if (GetPostRoute(http) is not null || HttpMethods.IsPost(http.Request.Method) && GetBrowserRoute(http)?.MaximumBodyBytes is not null)
                http.Request.Body.Position = 0;
            var result = await forwarder.SendAsync(http, peer.Address.AbsoluteUri, peer.Transport, ForwarderConfig,
                new OwnerTransform(FormatFence(owner)), cancellationToken).ConfigureAwait(false);
            if (result == ForwarderError.None || http.Response.HasStarted || cancellationToken.IsCancellationRequested)
                return new(Response: Results.Empty);
            logger.LogWarning("Gateway capability forwarding failed ({Capability}, {ForwarderError}).", capability, result);
            if (streamingUpload && IsBodyLimitFailure(http.GetForwarderErrorFeature()?.Exception))
                return new(Response: Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
            return new(Response: (forwardingFailed ?? unavailable)());
        }
        finally
        {
            slots.Release();
        }
    }

    // The supplied session must come from the trusted browser-session directory,
    // not from request parameters. Existing sessions stay on their original process.
    public async Task<GatewayCapabilityRouteResolution> ResolveBrowserSessionAsync(HttpContext http,
        GatewayBrowserTerminalRoute session, Func<IResult> unavailable, CancellationToken cancellationToken)
    {
        if (GetBrowserRoute(http) is not { } browserRoute || session.Generation <= 0 || session.ReplicaId == Guid.Empty ||
            session.InstanceId == Guid.Empty || string.IsNullOrEmpty(session.SessionId) ||
            !string.Equals(http.Request.RouteValues["sessionId"]?.ToString(), session.SessionId, StringComparison.Ordinal))
            return new(Response: unavailable());

        var privateIngress = http.Connection.LocalPort == privatePort;
        var local = session.ReplicaId == replicaId && session.InstanceId == instanceId;
        var fence = FormatBrowserFence(session);
        if (privateIngress)
            return local && http.Connection.ClientCertificate is not null && http.Request.Headers[FenceHeader].Count == 1 &&
                string.Equals(http.Request.Headers[FenceHeader][0], fence, StringComparison.Ordinal)
                ? new() : new(Response: unavailable());
        if (local) return new();
        var slots = browserRoute.Streaming || http.WebSockets.IsWebSocketRequest ? _streams : _forwards;
        if (!peers.TryGetValue(session.ReplicaId, out var peer) || !slots.Wait(0))
            return new(Response: Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        try
        {
            if (HttpMethods.IsPost(http.Request.Method) && browserRoute.MaximumBodyBytes is not null)
                http.Request.Body.Position = 0;
            var config = http.WebSockets.IsWebSocketRequest ? WebSocketConfig : ForwarderConfig;
            var result = await forwarder.SendAsync(http, peer.Address.AbsoluteUri, peer.Transport, config,
                new OwnerTransform(fence), cancellationToken).ConfigureAwait(false);
            if (result == ForwarderError.None || http.Response.HasStarted || cancellationToken.IsCancellationRequested)
                return new(Response: Results.Empty);
            logger.LogWarning("Browser terminal forwarding failed ({ForwarderError}).", result);
            return new(Response: Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        }
        finally { slots.Release(); }
    }

    private static bool IsBodyLimitFailure(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }) return true;
        }
        return false;
    }

    internal static string FormatBrowserFence(GatewayBrowserTerminalRoute session) => string.Create(CultureInfo.InvariantCulture,
        $"browser/{session.ReplicaId:D}/{session.InstanceId:D}/{session.Client.TenantId}/{session.Client.AgentId:D}/{session.SessionId}/{session.Generation}");

    internal static string FormatFence(GatewayCapabilityLease owner) => string.Create(CultureInfo.InvariantCulture,
        $"{owner.ReplicaId:D}/{owner.InstanceId:D}/{owner.Owner.Client.TenantId}/{owner.Owner.Client.AgentId:D}/{(short)owner.Capability}/{owner.Owner.ConnectionId:D}/{owner.Owner.Epoch}/{owner.RegistrationId:D}/{owner.Generation}");

    public void Dispose()
    {
        foreach (var (_, transport) in peers.Values) transport.Dispose();
        // The gates use only managed state. An aborting relay can release a
        // slot after its transport closes during process shutdown.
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
