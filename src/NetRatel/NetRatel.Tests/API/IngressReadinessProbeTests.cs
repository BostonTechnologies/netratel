using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints;
using NetRatel.API.Services.ClusterOperations;
using NetRatel.Shared.Contracts;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class IngressReadinessProbeTests
{
    [Fact]
    public void ReadinessRequiresAFreshLocalObservationWithUsableDatabase()
    {
        var now = DateTimeOffset.UtcNow;
        const string ownId = "api-local";
        var observed = new ReplicaSample(ownId, "incarnation", now, "test", null, null, 60, true, true, 1, 3, 2,
            null, "Disabled", null, 0, 0, 0, null, 2, 800, null, 30, 0, null, null, null, null, null, null, null, null,
            new(null, null, null, 0, 0, 0, 0, 1, 2, 0, 8, 128));
        var peer = observed with { Id = "api-peer" };
        var snapshot = new ClusterSnapshot(1, now, "lab", true, 2, null, ownId, [], [observed, peer], null, []);

        Assert.True(ClusterMonitor.IsIngressReady(snapshot, now, true));
        Assert.False(ClusterMonitor.IsIngressReady(null, now, true));
        Assert.False(ClusterMonitor.IsIngressReady(snapshot, now, false));
        Assert.False(ClusterMonitor.IsIngressReady(snapshot with { Replicas = [peer] }, now, true));
        Assert.False(ClusterMonitor.IsIngressReady(snapshot with { Replicas = [observed with { Ready = false }, peer] }, now, true));
        Assert.False(ClusterMonitor.IsIngressReady(snapshot with { Replicas = [observed with { DatabaseConnected = false }, peer] }, now, true));
        Assert.False(ClusterMonitor.IsIngressReady(snapshot with { Replicas = [observed with { At = now.AddSeconds(-31) }, peer] }, now, true));
    }

    [Theory]
    [InlineData(9230, "127.0.0.1", "GET", "/internal/ingress/ready", true, 200, 1)]
    [InlineData(9230, "::ffff:127.0.0.1", "GET", "/internal/ingress/ready", false, 503, 1)]
    [InlineData(9230, "127.0.0.2", "GET", "/internal/ingress/ready", true, 404, 0)]
    [InlineData(9230, "127.0.0.1", "POST", "/internal/ingress/ready", true, 404, 0)]
    [InlineData(9230, "127.0.0.1", "GET", "/health/ready", true, 404, 0)]
    [InlineData(9222, "127.0.0.1", "GET", "/internal/ingress/ready", true, 418, 0)]
    public async Task ProbeIsBoundToTheDedicatedListenerAndTransportPeer(int port, string peer, string method,
        string path, bool ready, int expectedStatus, int expectedReads)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IngressReadiness:Port"] = "9230",
            ["IngressReadiness:ProxyAddresses:0"] = "127.0.0.1"
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        var reads = 0;
        IngressReadinessProbe.Read(configuration)!.Use(app, () =>
        {
            reads++;
            return ready;
        });
        app.Run(context =>
        {
            context.Response.StatusCode = 418;
            return Task.CompletedTask;
        });
        var request = new DefaultHttpContext();
        request.Connection.LocalPort = port;
        request.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        request.Request.Path = path;
        request.Request.Method = method;

        await app.Build()(request);

        Assert.Equal(expectedStatus, request.Response.StatusCode);
        Assert.Equal(expectedReads, reads);
        if (expectedReads > 0) Assert.Equal("no-store", request.Response.Headers.CacheControl.ToString());
    }
}
