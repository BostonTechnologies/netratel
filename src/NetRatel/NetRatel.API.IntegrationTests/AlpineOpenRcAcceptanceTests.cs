using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Gateway;
using NetRatel.API.Services;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.Shared.Contracts.Sensors;
using Xunit;

// Opt-in Linux Docker test. Uses a verified published archive, a disposable
// database, the normal grant/enrollment endpoints and real gateway heartbeats.
// This is a container restart, not a Proxmox guest or host reboot.
[Trait("category", "manual-integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed partial class AlpineOpenRcAcceptanceTests(ApiFactory fixture)
{
    private const string Host = "alpine-fleet.example.test";
    private const string Runtime = "linux-musl-x64";

    [Fact]
    public Task FreshAlpineServiceEnrollsOnceAndRejoinsAfterServiceAndContainerRestart() =>
        ExercisePublishedClientAsync(Scenario.Sensors);

    [Fact]
    public Task PreSensorClientKeepsPresenceWithoutAdvertisingProbes() =>
        ExercisePublishedClientAsync(Scenario.Legacy);

    [Fact]
    public Task EnrolledAlpineClientMovesFilesWithoutReplacingExistingDestinations() =>
        ExercisePublishedClientAsync(Scenario.FileMove);

    private enum Scenario { Sensors, Legacy, FileMove }

    private async Task ExercisePublishedClientAsync(Scenario scenario)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        var archive = Required("ARCHIVE");
        var version = Required("VERSION");
        await using (var file = File.OpenRead(archive))
            Assert.Equal(Required("SHA256"), Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)));
        var bridge = IPAddress.Parse((await Docker(["network", "inspect", "bridge",
            "--format", "{{(index .IPAM.Config 0).Gateway}}"], ct)).Trim());
        var container = "netratel-openrc-" + Guid.NewGuid().ToString("N");
        var port = AvailablePort();
        var grpcPort = AvailablePort();
        await using var api = fixture.CreateRuntimeSibling(new Dictionary<string, string?>
        {
            ["NetRatel_HTTP_PORT"] = port.ToString(),
            ["NetRatelAkka:GatewayGrpcPort"] = grpcPort.ToString(),
            ["NetRatelAkka:ActorSystemName"] = "Alpine" + Guid.NewGuid().ToString("N"),
            ["Branding:SiteUrl"] = $"https://{Host}", ["Branding:GatewayUrl"] = $"https://{Host}"
        });
        using var certificate = IssueCertificate(bridge);
        api.UseKestrel(options => options.Listen(bridge, 443, endpoint =>
        {
            endpoint.Protocols = HttpProtocols.Http1AndHttp2;
            endpoint.UseHttps(certificate);
        }));
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenant = new Tenant { Name = "OpenRC " + Guid.NewGuid().ToString("N") };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        // Schema installation must precede the very first Client connection.
        Assert.False(await db.AgentTokenEvents.AnyAsync(row => row.TenantId == tenant.Id, ct));
        var root = Directory.CreateTempSubdirectory("openrc-");
        try
        {
            var zip = Path.Combine(root.FullName, "client.zip");
            await ClientReleaseArchiveAdapter.NormalizeAsync(archive, zip, Runtime, version, Required("SOURCE"), ct);
            await using (var file = File.OpenRead(zip))
            {
                var upload = new FormFile(file, 0, file.Length, "file", "client.zip")
                    { Headers = new HeaderDictionary(), ContentType = "application/zip" };
                await scope.ServiceProvider.GetRequiredService<IClientArtifactsService>()
                    .UploadAsync(upload, Runtime, version, null, "integration-fixture", ct);
            }
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { certificate }
            };
            using var admin = new HttpClient(handler) { BaseAddress = new Uri($"https://{bridge}") };
            using var login = await admin.PostAsJsonAsync("/api/v2/local-auth/login", new
            {
                Email = ApiFactory.LocalAdministratorEmail, Password = ApiFactory.LocalAdministratorPassword,
                RememberMe = false
            }, ct);
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
            using var response = await admin.PostAsJsonAsync("/api/v1/client-install-links",
                new ClientInstallLinkCreateRequest(tenant.Id, Runtime, version, 10, 1, true, true, Guid.NewGuid().ToString("D")), ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var link = await response.Content.ReadFromJsonAsync<ClientInstallLinkResult>(ct);
            Assert.NotNull(link);
            await Docker(["run", "--rm", "--init", "-d", "--name", container,
                "--add-host", $"{Host}:{bridge}", "--tmpfs", "/run",
                "--mount", "type=bind,src=/etc/ssl/certs/ca-certificates.crt,dst=/tmp/ca.pem,readonly",
                "-e", "SSL_CERT_FILE=/tmp/ca.pem", "alpine:3.22", "sleep", "600"], ct);
            try
            {
                // Grant and CA arrive over stdin. Neither is a Docker argument or logged.
                await Docker(["exec", "-i", container, "sh", "-es"], ct, $$"""
                    apk add --no-cache openrc
                    openrc default
                    test ! -e /bin/bash
                    test ! -e /usr/bin/python3
                    mkdir -p /usr/local/share/ca-certificates
                    cat > /usr/local/share/ca-certificates/fixture.crt <<'CERT'
                    {{certificate.ExportCertificatePem()}}
                    CERT
                    cat /tmp/ca.pem /usr/local/share/ca-certificates/fixture.crt > /tmp/combined.pem
                    export SSL_CERT_FILE=/tmp/combined.pem
                    cat /usr/local/share/ca-certificates/fixture.crt >> /etc/ssl/certs/ca-certificates.crt
                    # BusyBox wget consults http_proxy even for local TLS URLs.
                    unset http_proxy
                    export NO_PROXY={{Host}} no_proxy={{Host}}
                    {{link.InstallCommand}}
                    test -L /etc/runlevels/default/netratel-client
                    rc-service netratel-client status
                    """ + "\n");
                var presence = scope.ServiceProvider.GetRequiredService<IClientPresenceRouter>();
                async Task<ClientPresenceSnapshot> ConnectedAfter(long epoch)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(70));
                    using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    while (true)
                    {
                        var id = await db.Agents.Where(a => a.TenantId == tenant.Id).Select(a => a.Id)
                            .SingleOrDefaultAsync(budget.Token);
                        if (id != Guid.Empty)
                        {
                            var snapshot = await presence.GetSnapshotAsync(new(tenant.Id, id), budget.Token);
                            if (snapshot is { Status: ClientPresenceStatus.Online, IsAuthoritative: true, LastAcceptedSequence: > 0 }
                                && snapshot.ConnectionEpoch > epoch) return snapshot;
                        }
                        await interval.WaitForNextTickAsync(budget.Token);
                    }
                }
                var first = await ConnectedAfter(0);
                Assert.StartsWith(version, first.AgentVersion);
                Assert.True(await db.AgentTokenEvents.AsNoTracking().AnyAsync(row => row.TenantId == tenant.Id &&
                    row.AgentId == first.Client.AgentId && row.EventType == "TokenIssued", ct));
                if (scenario == Scenario.FileMove)
                {
                    var files = scope.ServiceProvider.GetRequiredService<IAgentFileGatewaySessionRegistry>();
                    await VerifyFileMoveAsync(admin, container, first, files, ct);
                    return;
                }
                if (scenario == Scenario.Sensors)
                {
                    using var sensorDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sensorDeadline.CancelAfter(TimeSpan.FromMinutes(3));
                    await VerifyDistributedSensorAsync(admin, container, first.Client, sensorDeadline.Token);
                }
                else
                {
                    await Docker(["exec", container, "rc-service", "netratel-client", "restart"], ct);
                }
                var restarted = await ConnectedAfter(first.ConnectionEpoch!.Value);
                Assert.Equal(first.Client, restarted.Client);
                await Docker(["restart", container], ct);
                await Docker(["exec", container, "openrc", "default"], ct);
                var booted = await ConnectedAfter(restarted.ConnectionEpoch!.Value);
                Assert.Equal(first.Client, booted.Client);
                if (scenario == Scenario.Legacy)
                {
                    var route = $"/api/v2/tenants/{tenant.Id}/sensors/clients?search={first.Client.AgentId:D}";
                    var legacy = Assert.Single((await admin.GetFromJsonAsync<SensorClientOption[]>(route, ct))!);
                    Assert.Equal(first.Client.AgentId, legacy.AgentId);
                    Assert.False(legacy.Available);
                    Assert.Equal(0u, legacy.SupportedKinds);
                }
                Assert.Equal(1, await db.ClientInstallGrants.AsNoTracking().Where(g => g.Id == link.Id)
                    .Select(g => g.EnrollmentCode.Uses).SingleAsync(ct));
            }
            finally { await Docker(["stop", "-t", "3", container], CancellationToken.None); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyFileMoveAsync(HttpClient admin, string container, ClientPresenceSnapshot presence,
        IAgentFileGatewaySessionRegistry files, CancellationToken ct)
    {
        var client = presence.Client;
        var route = $"/api/v2/agents/{client.TenantId}/{client.AgentId:D}/filesystem";
        // Presence and the file gateway register independently. Wait for the enrolled epoch before dispatch.
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ready.CancelAfter(TimeSpan.FromSeconds(30));
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var enrolledEpoch = checked((ulong)presence.ConnectionEpoch!.Value);
        GatewayFileGatewayAvailability? session;
        while ((session = files.GetAvailability(client)) is null || session.ConnectionEpoch != enrolledEpoch)
            await interval.WaitForNextTickAsync(ready.Token);
        Assert.Contains("file-move-entry-v1", session.NegotiatedCapabilities);

        const string source = "/tmp/source.txt";
        const string destination = "/tmp/destination.txt";
        await Docker(["exec", container, "sh", "-ec", "printf original > /tmp/source.txt"], ct);
        admin.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        var move = new GatewayFileSystemMutationRequest("move", [new(source, destination)]);
        using var moved = await admin.PostAsJsonAsync(route + "/entries", move, ct);
        moved.EnsureSuccessStatusCode();
        var result = Assert.Single((await moved.Content.ReadFromJsonAsync<GatewayFileSystemMutationResponse>(ct))!.Items);
        Assert.Equal("completed", result.Outcome);
        Assert.Equal(1, result.AffectedEntries);
        await Docker(["exec", container, "sh", "-ec", "test ! -e /tmp/source.txt && printf second > /tmp/source.txt"], ct);
        using var refused = await admin.PostAsJsonAsync(route + "/entries", move, ct);
        refused.EnsureSuccessStatusCode();
        var collision = Assert.Single((await refused.Content.ReadFromJsonAsync<GatewayFileSystemMutationResponse>(ct))!.Items);
        Assert.Equal("failed", collision.Outcome);
        Assert.Equal("destination_already_exists", collision.Code);
        Assert.Equal("original", await Docker(["exec", container, "cat", destination], ct));
        Assert.Equal("second", await Docker(["exec", container, "cat", source], ct));
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable("NETRATEL_ALPINE_" + name) ??
        throw new InvalidOperationException("Set NETRATEL_ALPINE_" + name + " from the verified release.");

    private static int AvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static X509Certificate2 IssueCertificate(IPAddress bridge)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        names.AddIpAddress(bridge);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    }

    private static async Task<string> Docker(string[] args, CancellationToken ct, string? input = null)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardInput = input is not null, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            process.StandardInput.Close();
        }
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.True(process.ExitCode == 0, input is null ? await errors : "Alpine installation did not complete.");
        return await output;
    }
}
