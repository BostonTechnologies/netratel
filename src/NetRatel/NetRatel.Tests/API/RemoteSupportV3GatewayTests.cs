using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using Akka.Actor;
using Akka.Hosting;
using Google.Protobuf;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Akka.RemoteSupport;
using NetRatel.API.Endpoints;
using NetRatel.API.Gateway;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.ServiceDefaults;
using NetRatel.Application.Events;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Client.Service.RemoteSupport.V3;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Events;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed partial class RemoteSupportV3GatewayTests(PostgreSqlPersistenceFixture fixture)
{
    private const int TenantId = 41;
    private const string Origin = "https://remote-support.example";
    private const string OperatorSession = "operator-test-session";
    private static readonly byte[] TestJpeg =
    [
        0xff, 0xd8, 0xff, 0xc0, 0x00, 0x11, 0x08, 0x00, 0x10, 0x00, 0x20, 0x03,
        0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        0xff, 0xda, 0x00, 0x0c, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3f, 0x00,
        0x16, 0xff, 0x00, 0xff, 0xd9
    ];

    [Fact]
    public async Task TenantAdministrationCanTerminateAnotherLoginWithoutDisclosingSessionPayloads()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        using var system = ActorSystem.Create("remote-support-administration");
        await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl);
        var authority = app.Services.GetRequiredService<IRemoteSupportV3Authority>();
        var opened = await authority.OpenAsync(new(client.TenantId, client.AgentId, Guid.NewGuid(),
            new("fixture-owner", "original-login"), agent, new(2, new string('A', 64), 1), "private request text"), ct);
        var session = Assert.IsType<RemoteSupportV3Session>(opened.Session);
        var path = $"/api/v2/tenants/{client.TenantId}/remote-support/v3/sessions";
        using var http = app.GetTestClient();
        var request = new RemoteSupportV3TerminateRequest(Guid.NewGuid());
        http.DefaultRequestHeaders.Add("X-Test-Login", "support-only");
        using (var denied = await http.PostAsJsonAsync($"{path}/{session.Key.RemoteSupportSessionId:D}/terminate", request, ct))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        http.DefaultRequestHeaders.Remove("X-Test-Login");
        http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
        using (var otherTenant = await http.GetAsync(path.Replace($"/{client.TenantId}/", $"/{client.TenantId + 1}/"), ct))
            Assert.Equal(HttpStatusCode.Forbidden, otherTenant.StatusCode);

        using var inventory = await http.GetAsync($"{path}?state=awaitingconsent&agentId={client.AgentId:D}", ct);
        inventory.EnsureSuccessStatusCode();
        var active = Assert.Single((await inventory.Content.ReadFromJsonAsync<RemoteSupportV3SessionAdministrationEntry[]>(ct))!);
        Assert.Equal(session.Key.RemoteSupportSessionId, active.SessionId);
        var body = await inventory.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("private request text", body);
        Assert.DoesNotContain("original-login", body);
        Assert.DoesNotContain(session.Target.LogonFingerprint, body);

        var terminate = $"{path}/{active.SessionId:D}/terminate";
        using (var stopped = await http.PostAsJsonAsync(terminate, request, ct))
            Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        using (var replay = await http.PostAsJsonAsync(terminate, request, ct))
            Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        Assert.Empty((await http.GetFromJsonAsync<RemoteSupportV3SessionAdministrationEntry[]>(path, ct))!);
        var ended = Assert.Single((await http.GetFromJsonAsync<RemoteSupportV3SessionAdministrationEntry[]>(
            $"{path}?history=true&sessionId={active.SessionId:D}", ct))!);
        Assert.Equal("administrator_stop", ended.ReasonCode);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var cutoff = DateTimeOffset.UtcNow.Subtract(RemoteSupportV3Session.MetadataRetention);
        Assert.Equal(0, await RemoteSupportV3MetadataRetention.TrimBatchAsync(db, cutoff, ct));
        await db.RemoteSupportSessions.Where(row => row.Id == active.SessionId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.TerminalAtUtc, cutoff.AddDays(-1)), ct);
        Assert.Equal(1, await RemoteSupportV3MetadataRetention.TrimBatchAsync(db, cutoff, ct));
        Assert.Equal(0, await RemoteSupportV3MetadataRetention.TrimBatchAsync(db, cutoff, ct));
        var retained = await db.RemoteSupportSessions.AsNoTracking().SingleAsync(row => row.Id == active.SessionId, ct);
        Assert.Null(retained.V3LogonFingerprint);
        Assert.Null(retained.V3RequestReason);
        Assert.Equal("administrator_stop", retained.TerminalReasonCode);
        var audit = await db.RemoteSupportAuditEvents.SingleAsync(row => row.RemoteSupportSessionId == active.SessionId &&
            row.RequestId == request.RequestId, ct);
        Assert.Equal("administrator", audit.ActorKind);
        Assert.Null(await app.Services.GetRequiredService<IRemoteSupportV3LifecycleStore>().GetAsync(session.Key, ct));
    }

    [Fact]
    public async Task Tenant_extensions_override_defaults_per_mode_and_reset_without_changing_grants_or_other_tenants()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        using var system = ActorSystem.Create("remote-support-tenant-extensions");
        await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.Add(new Tenant { Id = TenantId + 1, Name = "Second tenant" });
            await db.SaveChangesAsync(ct);
        }
        using var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
        var path = $"/api/v2/tenants/{TenantId}/remote-support/settings";
        var initial = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        Assert.Equal(new RemoteSupportExtensionSettings(), initial.Extensions);
        Assert.Equal(new RemoteSupportExtensionSettings
        {
            AttendedVoice = false, AttendedPaste = false, ManagedDesktopPaste = false, WindowsPaste = false, WindowsMicrophone = false
        }, initial.ExtensionDefaults);

        var admission = app.Services.GetRequiredService<RemoteSupportV3Admission>();
        var grants = Assert.IsType<TestOperatorAccess>(app.Services.GetRequiredService<IEffectiveAccessService>());
        grants.AllowPaste = grants.AllowVoice = true;
        using var edge = new RemoteSupportV3ControlEdge(client, agent, ct, paste: true, voice: true, microphone: true);
        var login = new RemoteSupportV3Login(new("test-operator", OperatorSession),
            new(new ClaimsIdentity([new Claim("sub", "test-operator")], "Oidc")), DateTimeOffset.UtcNow.AddMinutes(5));
        Task<bool> Allowed(RemoteSupportV3AccessMode mode, string permission) => admission.ExtensionAsync(login, edge, mode, permission, ct);
        const RemoteSupportV3AccessMode attended = RemoteSupportV3AccessMode.Attended;
        const RemoteSupportV3AccessMode desktop = RemoteSupportV3AccessMode.ManagedDesktop;
        const RemoteSupportV3AccessMode windows = RemoteSupportV3AccessMode.ManagedWindowsSignIn;
        Assert.False(await Allowed(attended, NetRatelPermissions.RemoteSupportPaste));
        app.Configuration[$"RemoteSupport:Extensions:{TenantId}:Attended:Paste"] = "true";
        Assert.True(await Allowed(attended, NetRatelPermissions.RemoteSupportPaste));

        var update = new UpdateRemoteSupportSettings(null, initial.TenantMode, initial.TenantMode)
        {
            ExpectedTenantVersion = initial.TenantVersion,
            Extensions = new() { AttendedPaste = false, AttendedVoice = true, ManagedDesktopPaste = true, WindowsPaste = false, WindowsMicrophone = true }
        };
        using (var invalid = await http.PutAsJsonAsync(path, update with { ExpectedTenantVersion = null }, ct))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var device = await http.PutAsJsonAsync(path, update with { AgentId = client.AgentId }, ct))
            Assert.Equal(HttpStatusCode.BadRequest, device.StatusCode);
        using (var challenge = await http.PutAsJsonAsync(path, update, ct))
            Assert.Equal(HttpStatusCode.PreconditionRequired, challenge.StatusCode);
        http.DefaultRequestHeaders.Add("X-Test-Step-Up", "mfa");
        using (var saved = await http.PutAsJsonAsync(path, update, ct))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using (var stale = await http.PutAsJsonAsync(path, update with { Extensions = new() }, ct))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var current = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        Assert.Equal(update.Extensions, current.Extensions);
        Assert.True(current.ExtensionDefaults.AttendedPaste);
        Assert.False(current.ManagedAccess.Enabled);
        var other = (await http.GetFromJsonAsync<RemoteSupportSettings>($"/api/v2/tenants/{TenantId + 1}/remote-support/settings", ct))!;
        Assert.Equal(initial.Extensions, other.Extensions);
        Assert.Equal(initial.ExtensionDefaults, other.ExtensionDefaults);
        Assert.False(await Allowed(attended, NetRatelPermissions.RemoteSupportPaste));
        Assert.True(await Allowed(attended, NetRatelPermissions.RemoteSupportVoice));
        Assert.True(await Allowed(desktop, NetRatelPermissions.RemoteSupportPaste));
        Assert.False(await Allowed(windows, NetRatelPermissions.RemoteSupportPaste));
        Assert.False(await Allowed(windows, NetRatelPermissions.ManagedMicrophone));
        grants.AllowMicrophone = true;
        Assert.True(await Allowed(windows, NetRatelPermissions.ManagedMicrophone));
        Assert.False(await Allowed(desktop, NetRatelPermissions.ManagedMicrophone));
        Assert.False(await Allowed(windows, NetRatelPermissions.RemoteSupportVoice));
        using (var reset = await http.PutAsJsonAsync(path, update with { Extensions = new(), ExpectedTenantVersion = current.TenantVersion }, ct))
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.True(await Allowed(attended, NetRatelPermissions.RemoteSupportPaste));
        Assert.False(await Allowed(attended, NetRatelPermissions.RemoteSupportVoice));
        Assert.False(await Allowed(windows, NetRatelPermissions.ManagedMicrophone));
    }

    [Fact]
    public async Task All_devices_and_selected_devices_apply_the_saved_tenant_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var otherAgentId = Guid.NewGuid();
        using var system = ActorSystem.Create("remote-support-v3-selected-devices");
        await using var app = await BuildAppAsync(client, new(Guid.NewGuid(), 3), system, ct, RemoteSupportAccessMode.Disabled);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var selected = await db.Agents.SingleAsync(agent => agent.Id == client.AgentId, ct);
            selected.Name = client.AgentId.ToString("D");
            selected.DeviceInfoJson = """{"hostName":"fixture-desktop"}""";
            db.Agents.Add(new Agent
            {
                Id = otherAgentId, TenantId = client.TenantId, FriendlyName = "Fixture spare",
                DeviceInfoJson = """{"hostName":"fixture-spare-01"}""", RemoteSupportMode = RemoteSupportAccessMode.Disabled
            });
            await db.SaveChangesAsync(ct);
        }

        using var http = app.GetTestClient();
        var path = $"/api/v2/tenants/{client.TenantId}/remote-support/settings";
        http.DefaultRequestHeaders.Add("X-Test-Login", "other-operator");
        using (var denied = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(null, RemoteSupportAccessMode.AllDevicesAttendedControl, RemoteSupportAccessMode.Disabled), ct))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        http.DefaultRequestHeaders.Remove("X-Test-Login");
        http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);

        using (var all = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(null, RemoteSupportAccessMode.AllDevicesAttendedControl, RemoteSupportAccessMode.Disabled), ct))
            Assert.Equal(HttpStatusCode.NoContent, all.StatusCode);
        var policy = app.Services.GetRequiredService<IRemoteSupportV3PolicySource>();
        Assert.True((await policy.ReadAsync(client.TenantId, client.AgentId, ct)).AllowsControl);
        Assert.True((await policy.ReadAsync(client.TenantId, otherAgentId, ct)).AllowsControl);

        using (var invalid = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(client.AgentId, RemoteSupportAccessMode.SelectedDevicesOnly, null), ct))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // The administrator lacks API MFA claims. Only a fresh, token-bound Web challenge can save policy.
        var initial = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        var enable = new UpdateRemoteSupportSettings(null, initial.TenantMode, initial.TenantMode)
        {
            ExpectedTenantVersion = initial.TenantVersion,
            ManagedAccess = new() { Enabled = true, Include = [client.AgentId], RequireSavedCredential = true }
        };
        using (var other = app.GetTestClient())
        {
            other.DefaultRequestHeaders.Add("X-Test-Login", "other-operator");
            other.DefaultRequestHeaders.Add("X-Test-Step-Up", "mfa");
            using var denied = await other.PutAsJsonAsync(path, enable, ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.True(initial.ManagedVerificationRequired);
        Assert.False(initial.LocalReauthentication);
        using (var unverified = await http.PutAsJsonAsync(path, enable, ct))
            Assert.Equal(HttpStatusCode.PreconditionRequired, unverified.StatusCode);
        var proof = app.Services.GetRequiredService<ManagedPolicyProof>();
        const string token = "synthetic-operator-access";
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        foreach (var invalidProof in new[] { "invalid", proof.Issue("different-token", DateTimeOffset.UtcNow.AddMinutes(5)),
                     proof.Issue(token, DateTimeOffset.UtcNow.AddSeconds(-1)) })
        {
            http.DefaultRequestHeaders.Add(ManagedPolicyProof.Header, invalidProof);
            using var rejected = await http.PutAsJsonAsync(path, enable, ct);
            Assert.Equal(HttpStatusCode.PreconditionRequired, rejected.StatusCode);
            http.DefaultRequestHeaders.Remove(ManagedPolicyProof.Header);
        }
        http.DefaultRequestHeaders.Add(ManagedPolicyProof.Header, proof.Issue(token, DateTimeOffset.UtcNow.AddMinutes(5)));
        using (var enabled = await http.PutAsJsonAsync(path, enable, ct))
            Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        using (var staleUpdate = await http.PutAsJsonAsync(path, enable, ct))
            Assert.Equal(HttpStatusCode.Conflict, staleUpdate.StatusCode);
        var allSettings = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        Assert.False(allSettings.ManagedVerificationRequired);
        Assert.True(allSettings.ManagedAccess.Enabled);
        Assert.True(allSettings.ManagedAccess.RequireSavedCredential);
        Assert.Equal(client.AgentId, Assert.Single(allSettings.ManagedAccess.Include));
        Assert.False(allSettings.ManagedAccess.Allows(otherAgentId, [], []));
        var selection = new RemoteSupportDeviceSelection(RemoteSupportAccessMode.AttendedControl, [client.AgentId], allSettings.TenantVersion);
        var setSelection = new UpdateRemoteSupportSettings(null, RemoteSupportAccessMode.SelectedDevicesOnly, allSettings.TenantMode)
        {
            Selection = selection
        };
        using (var unknown = await http.PutAsJsonAsync(path, setSelection with
        {
            Selection = selection with { AgentIds = [Guid.NewGuid()] }
        }, ct))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var selected = await http.PutAsJsonAsync(path, setSelection, ct))
            Assert.Equal(HttpStatusCode.NoContent, selected.StatusCode);

        var settings = (await http.GetFromJsonAsync<RemoteSupportSettings>($"{path}?agentId={client.AgentId:D}", ct))!;
        Assert.Equal(RemoteSupportAccessMode.SelectedDevicesOnly, settings.TenantMode);
        Assert.Equal(client.AgentId, Assert.Single(settings.SelectedAgentIds));
        var target = Assert.Single(settings.Devices);
        Assert.Equal(client.AgentId, target.AgentId);
        Assert.Equal("fixture-desktop", target.Name);
        Assert.Equal(RemoteSupportAccessMode.AttendedControl, target.EffectiveMode);
        var hostMatches = (await http.GetFromJsonAsync<RemoteSupportSettings>($"{path}?search=FIXTURE-DESK", ct))!;
        Assert.Equal(target, Assert.Single(hostMatches.Devices));
        var friendlyMatches = (await http.GetFromJsonAsync<RemoteSupportSettings>($"{path}?search=fixture%20spare", ct))!;
        Assert.Equal("Fixture spare (fixture-spare-01)", Assert.Single(friendlyMatches.Devices).Name);

        Assert.True((await policy.ReadAsync(client.TenantId, client.AgentId, ct)).AllowsControl);
        Assert.False((await policy.ReadAsync(client.TenantId, otherAgentId, ct)).AllowsView);

        using (var additional = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(otherAgentId, RemoteSupportAccessMode.ViewOnly, RemoteSupportAccessMode.Disabled), ct))
            Assert.Equal(HttpStatusCode.NoContent, additional.StatusCode);
        var mixed = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        using (var extensionsOnly = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(null, mixed.TenantMode, mixed.TenantMode)
            {
                ExpectedTenantVersion = mixed.TenantVersion, Extensions = new() { AttendedVoice = true }
            }, ct))
            Assert.Equal(HttpStatusCode.NoContent, extensionsOnly.StatusCode);
        var withExtensions = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        using (var limited = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(null, mixed.TenantMode, mixed.TenantMode)
            {
                ExpectedTenantVersion = withExtensions.TenantVersion, SessionLimits = new(20, 60)
            }, ct))
            Assert.Equal(HttpStatusCode.NoContent, limited.StatusCode);
        Assert.True((await policy.ReadAsync(client.TenantId, client.AgentId, ct)).AllowsControl);
        Assert.False((await policy.ReadAsync(client.TenantId, otherAgentId, ct)).AllowsControl);
        var limitedSettings = (await http.GetFromJsonAsync<RemoteSupportSettings>(path, ct))!;
        Assert.True(limitedSettings.Extensions?.AttendedVoice);
        Assert.Equal(new RemoteSupportSessionLimits(20, 60), limitedSettings.SessionLimits);

        var replaceSelection = setSelection with
        {
            ExpectedMode = settings.TenantMode,
            Selection = new(RemoteSupportAccessMode.ViewOnly, [otherAgentId], limitedSettings.TenantVersion)
        };
        using (var replaced = await http.PutAsJsonAsync(path, replaceSelection, ct))
            Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        using (var stale = await http.PutAsJsonAsync(path, replaceSelection, ct))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.False((await policy.ReadAsync(client.TenantId, client.AgentId, ct)).AllowsView);
        var otherPolicy = await policy.ReadAsync(client.TenantId, otherAgentId, ct);
        Assert.True(otherPolicy.AllowsView);
        Assert.False(otherPolicy.AllowsControl);

        using (var disabled = await http.PutAsJsonAsync(path,
            new UpdateRemoteSupportSettings(null, RemoteSupportAccessMode.Disabled, RemoteSupportAccessMode.SelectedDevicesOnly), ct))
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.False((await policy.ReadAsync(client.TenantId, otherAgentId, ct)).AllowsView);
    }

    [Fact]
    public async Task AuthenticatedViewerRecoversConsentAndMediaAndLocalStopEndsTheRoute()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        var system = ActorSystem.Create("remote-support-v3-transport-test");
        try
        {
            await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.Disabled);
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
            var settingsPath = $"/api/v2/tenants/{client.TenantId}/remote-support/settings";
            var settings = (await http.GetFromJsonAsync<RemoteSupportSettings>(settingsPath, ct))!;
            Assert.True(settings.HttpsConfigured);
            Assert.Equal(RemoteSupportAccessMode.Disabled, settings.TenantMode);
            Assert.Equal(RemoteSupportSessionLimits.Default, settings.SessionLimits);
            Assert.Equal(RemoteSupportAccessMode.Disabled, Assert.Single(settings.Devices).EffectiveMode);
            var update = new UpdateRemoteSupportSettings(null, RemoteSupportAccessMode.AttendedControl, settings.TenantMode)
            {
                ExpectedTenantVersion = settings.TenantVersion,
                SessionLimits = new(20, 45)
            };
            using (var invalid = await http.PutAsJsonAsync(settingsPath, update with { SessionLimits = new(1, 120) }, ct))
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var enabled = await http.PutAsJsonAsync(settingsPath, update, ct))
                Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
            using (var staleLimits = await http.PutAsJsonAsync(settingsPath, update with
            {
                ExpectedMode = update.Mode, SessionLimits = new(10, 45)
            }, ct))
                Assert.Equal(HttpStatusCode.Conflict, staleLimits.StatusCode);
            Assert.Equal(update.SessionLimits, (await http.GetFromJsonAsync<RemoteSupportSettings>(settingsPath, ct))!.SessionLimits);
            var path = RemoteSupportV3Protocol.AgentPath(client.TenantId, client.AgentId);
            var presence = Assert.IsType<TestPresence>(app.Services.GetRequiredService<IClientPresenceRouter>());
            presence.Capabilities = [RemoteSupportV3Readiness.Capability(RemoteSupportV3Readiness.IntegrityFailed),
                RemoteSupportV3ManagedSignInHostStatus.Capability(RemoteSupportV3ManagedSignInHostStatus.NlaRequired)];
            var blocked = await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct);
            Assert.Equal(new RemoteSupportV3Availability(false, RemoteSupportV3Readiness.IntegrityFailed),
                new(blocked!.Available, blocked.UnavailableReason));
            Assert.Empty(blocked.Targets);
            Assert.Equal("0.1.7-beta.30", blocked.ClientVersion);
            Assert.True(blocked.CanManagePolicy);
            Assert.Equal(RemoteSupportV3ManagedSignInHostStatus.NlaRequired, blocked.ManagedSignInHostStatus);
            Assert.Collection(blocked.UnavailableModes,
                mode => Assert.Equal(new(RemoteSupportV3AccessMode.ManagedDesktop, RemoteSupportV3Readiness.IntegrityFailed), mode),
                mode => Assert.Equal(new(RemoteSupportV3AccessMode.ManagedWindowsSignIn, RemoteSupportV3Readiness.ManagedSignInProviderUnavailable), mode));
            using (var supportOperator = app.GetTestClient())
            {
                supportOperator.DefaultRequestHeaders.Add("X-Test-Login", "support-operator-without-settings");
                var operatorInventory = (await supportOperator.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct))!;
                Assert.False(operatorInventory.CanManagePolicy);
                Assert.Null(operatorInventory.ManagedSignInHostStatus);
                Assert.Empty(operatorInventory.UnavailableModes);
            }
            presence.Capabilities = [];
            presence.AgentVersion = "0.1.7-beta.13";
            var old = await http.GetFromJsonAsync<RemoteSupportV3Availability>($"{path}/capabilities", ct);
            Assert.Equal(new RemoteSupportV3Availability(false, RemoteSupportV3Readiness.UnsupportedClientVersion), old);
            presence.AgentVersion = "0.1.7-beta.30";
            presence.Capabilities = [RemoteSupportV3Protocol.ViewCapability];
            http.DefaultRequestHeaders.Add("Origin", "https://other.example");
            var wrongOrigin = await http.GetFromJsonAsync<RemoteSupportV3Availability>($"{path}/capabilities", ct);
            Assert.Equal(new RemoteSupportV3Availability(false, "viewer_origin_mismatch"), wrongOrigin);
            http.DefaultRequestHeaders.Remove("Origin");

            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
            using var commands = control.Connect(cancellationToken: ct);
            var hello = new RemoteSupportV3Presence
            {
                Version = 3, ConnectionId = agent.ConnectionId.ToString("D"), ConnectionEpoch = 3, ForegroundInput = true,
                BrowserRdp = true, RdpCertificateSha256 = ""
            };
            // Simulate a stalled presence lookup, then recover on the very same Client epoch.
            using (var interrupted = control.Connect(cancellationToken: ct))
            {
                presence.FailNextRead = true;
                await interrupted.RequestStream.WriteAsync(new() { Hello = hello }, ct);
                var error = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => interrupted.ResponseStream.MoveNext(ct));
                Assert.Equal(Grpc.Core.StatusCode.Unavailable, error.StatusCode);
                Assert.True(RemoteSupportV3ControlWriter.CanReconnect(error));
            }
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl { Hello = hello }, ct);
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Inventory = new()
                {
                    Generation = 4,
                    Targets = { new RemoteSupportV3WindowsTarget { SessionId = 2, Label = "Synthetic desktop", LogonFingerprint = new string('A', 64) } }
                }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            Assert.True(commands.ResponseStream.Current.Accepted);

            var inventory = Assert.IsType<RemoteSupportV3InventoryResponse>(
                await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct));
            Assert.True(inventory.Available);
            Assert.Equal(2, Assert.Single(inventory.Targets).WindowsSessionId);
            var viewerInstance = Guid.NewGuid();
            using var response = await http.PostAsJsonAsync($"{path}/sessions",
                new RemoteSupportV3OpenRequest(Guid.NewGuid(), 2, inventory.Generation, "Verify the synthetic display", viewerInstance), ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var opened = Assert.IsType<RemoteSupportV3SessionView>(
                await response.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct));
            Assert.Equal("AwaitingConsent", opened.State);
            Assert.Equal(TimeSpan.FromMinutes(20), opened.ExpiresAtUtc - opened.CreatedAtUtc);
            Assert.Equal(TimeSpan.FromSeconds(45), opened.ConsentDeadlineUtc - opened.CreatedAtUtc);
            Assert.False(opened.ControlAvailable);
            Assert.Equal(RemoteSupportV3Readiness.ControlSessionNotReady, opened.ControlUnavailableReason);
            var sessionPath = $"{path}/sessions/{opened.Id:D}";
            using (var limited = await http.PutAsJsonAsync(settingsPath,
                new UpdateRemoteSupportSettings(client.AgentId, RemoteSupportAccessMode.ViewOnly, null), ct))
                Assert.Equal(HttpStatusCode.NoContent, limited.StatusCode);
            Assert.Equal(RemoteSupportV3Readiness.ControlPolicyDisabled,
                (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.ControlUnavailableReason);
            using (var stale = await http.PutAsJsonAsync(settingsPath,
                new UpdateRemoteSupportSettings(client.AgentId, null, RemoteSupportAccessMode.Disabled), ct))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var inherited = await http.PutAsJsonAsync(settingsPath,
                new UpdateRemoteSupportSettings(client.AgentId, null, RemoteSupportAccessMode.ViewOnly), ct))
                Assert.Equal(HttpStatusCode.NoContent, inherited.StatusCode);
            presence.Capabilities = [];
            Assert.Equal(RemoteSupportV3Readiness.MissingClientReadiness,
                (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.ControlUnavailableReason);
            presence.Capabilities = [RemoteSupportV3Protocol.ViewCapability];
            using (var events = await http.GetAsync($"{sessionPath}/events", HttpCompletionOption.ResponseHeadersRead, ct))
            using (var stream = new StreamReader(await events.Content.ReadAsStreamAsync(ct)))
            {
                Assert.Contains(RemoteSupportV3Readiness.ControlSessionNotReady, (await stream.ReadLineAsync(ct))!);
            }
            using var missingInstance = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
            Assert.Equal(HttpStatusCode.NotFound, missingInstance.StatusCode);
            http.DefaultRequestHeaders.Add("X-NetRatel-Viewer-Instance", viewerInstance.ToString("D"));
            using var ticketResponse = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
            var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(
                await ticketResponse.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct));

            var ws = app.GetTestServer().CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers.Origin = Origin;
                request.Headers["X-Test-Login"] = OperatorSession;
            };
            var viewerUri = new Uri($"ws://localhost{sessionPath}/viewer");
            using var initialViewer = await ws.ConnectAsync(viewerUri, ct);
            await AttachAsync(initialViewer, ticket, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            var consent = Assert.IsType<RemoteSupportV3ConsentRequest>(commands.ResponseStream.Current.Request);
            Assert.Equal(2, consent.Target.SessionId);
            Assert.Equal(4, consent.InventoryGeneration);
            Assert.InRange(consent.LifetimeSeconds, 1180u, 1200u);
            Assert.InRange(consent.ConsentTimeoutSeconds, 25u, 45u);
            Assert.Equal("Synthetic Support", consent.Organization);
            Assert.Equal("AwaitingConsent", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);
            await CloseViewerAsync(initialViewer, ct);
            var detached = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!;
            Assert.Equal("AwaitingConsent", detached.State);
            Assert.Equal(opened.ConsentDeadlineUtc, detached.ConsentDeadlineUtc);
            Assert.NotNull(detached.ReconnectDeadlineUtc);

            using var reissued = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
            using var viewer = await ws.ConnectAsync(viewerUri, ct);
            await AttachAsync(viewer, (await reissued.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct))!, ct);
            var pending = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!;
            Assert.Equal("AwaitingConsent", pending.State);
            Assert.Null(pending.ReconnectDeadlineUtc);

            var status = new RemoteSupportV3AgentStatus { SessionId = consent.SessionId };
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.AllowView }
            }, ct);
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.Ready }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            var grant = Assert.IsType<RemoteSupportV3MediaGrant>(commands.ResponseStream.Current.Media);

            var media = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(channel);
            using var snapshots = media.Connect(cancellationToken: ct);
            await snapshots.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
            {
                Hello = new() { Presence = hello, Route = grant }
            }, ct);
            Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            var credit = snapshots.ResponseStream.Current;
            Assert.Equal(1, credit.Sequence);
            Assert.Equal(grant.RouteEpoch, credit.RouteEpoch);

            var jpeg = TestJpeg;
            await WriteSnapshotAsync(snapshots, grant, 1, jpeg, ct);
            await ReadSnapshotAsync(viewer, jpeg, ct);
            Assert.Equal("AwaitingFirstFrame", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);
            using var beforeRender = await http.PostAsync($"{sessionPath}/control-ticket", null, ct);
            Assert.Equal(HttpStatusCode.Conflict, beforeRender.StatusCode);

            var paused = RemoteSupportV3ViewerFlow.ResumeMessage(1);
            "NRP3"u8.CopyTo(paused);
            await viewer.SendAsync(paused.AsMemory(), WebSocketMessageType.Binary, true, ct);
            var resume = RemoteSupportV3ViewerFlow.ResumeMessage(2);
            await viewer.SendAsync(resume.AsMemory(), WebSocketMessageType.Binary, true, ct);
            Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            Assert.Equal(2, snapshots.ResponseStream.Current.Sequence);
            await WriteSnapshotAsync(snapshots, grant, 2, jpeg, ct);
            var marker = new byte[resume.Length];
            await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(viewer, marker, ct);
            Assert.Equal(resume, marker);
            var frame = await ReadSnapshotAsync(viewer, jpeg, ct);
            await AcknowledgeAsync(viewer, frame, ct);
            Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            Assert.Equal(3, snapshots.ResponseStream.Current.Sequence);
            var viewing = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!;
            Assert.Equal("Viewing", viewing.State);
            Assert.True(viewing.ControlAvailable);
            Assert.Null(viewing.ControlUnavailableReason);
            async Task RenderAsync(long sequence)
            {
                await WriteSnapshotAsync(snapshots, grant, sequence, jpeg, ct);
                await AcknowledgeAsync(viewer, await ReadSnapshotAsync(viewer, jpeg, ct), ct);
                Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            }
            await AssertAttendedControlAsync(app, http, ws, sessionPath, client, channel, commands, hello, RenderAsync, ct);
            Assert.Equal("Viewing", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);

            await CloseViewerAsync(viewer, ct);
            var suspended = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!;
            Assert.Equal("Suspended", suspended.State);
            Assert.Equal(opened.ExpiresAtUtc, suspended.ExpiresAtUtc);
            Assert.NotNull(suspended.ReconnectDeadlineUtc);
            using var retiredMedia = media.Connect(cancellationToken: ct);
            var retiredRoute = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () =>
            {
                await retiredMedia.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
                {
                    Hello = new() { Presence = hello, Route = grant }
                }, ct);
                await retiredMedia.ResponseStream.MoveNext(ct);
            });
            Assert.Equal(Grpc.Core.StatusCode.Aborted, retiredRoute.StatusCode);
            using var replacementTicket = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
            using var replacementViewer = await ws.ConnectAsync(viewerUri, ct);
            await AttachAsync(replacementViewer, (await replacementTicket.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct))!, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            var nextGrant = Assert.IsType<RemoteSupportV3MediaGrant>(commands.ResponseStream.Current.Media);
            Assert.Equal(grant.RouteEpoch + 1, nextGrant.RouteEpoch);
            using var replacementMedia = media.Connect(cancellationToken: ct);
            await replacementMedia.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
            {
                Hello = new() { Presence = hello, Route = nextGrant }
            }, ct);
            Assert.True(await replacementMedia.ResponseStream.MoveNext(ct));
            Assert.Equal(1, replacementMedia.ResponseStream.Current.Sequence);
            await WriteSnapshotAsync(replacementMedia, nextGrant, 1, jpeg, ct);
            frame = await ReadSnapshotAsync(replacementViewer, jpeg, ct);
            Assert.Equal("AwaitingFirstFrame", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);
            await AcknowledgeAsync(replacementViewer, frame, ct);
            Assert.True(await replacementMedia.ResponseStream.MoveNext(ct));
            Assert.Equal("Viewing", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);

            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.Stop }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            Assert.Equal(consent.SessionId, commands.ResponseStream.Current.StopSessionId);
            var stopped = Assert.IsType<RemoteSupportV3SessionView>(await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct));
            Assert.Equal("Ended", stopped.State);
            Assert.Equal("local_stop", stopped.ReasonCode);

            var history = await http.GetFromJsonAsync<RemoteSupportV3HistoryEntry[]>($"{path}/history?search={opened.Id:D}", ct);
            var entry = Assert.Single(history!);
            Assert.Equal(opened.Id, entry.Id);
            Assert.Equal("local_stop", entry.Outcome);
            var sameTime = $"{path}/history?search={opened.Id:D}&before={entry.StartedAtUtc.UtcDateTime:O}";
            Assert.Empty((await http.GetFromJsonAsync<RemoteSupportV3HistoryEntry[]>($"{sameTime}&beforeId={entry.Id:D}", ct))!);
            Assert.Single((await http.GetFromJsonAsync<RemoteSupportV3HistoryEntry[]>($"{sameTime}&beforeId=ffffffff-ffff-ffff-ffff-ffffffffffff", ct))!);
            using var incomplete = await http.GetAsync(sameTime, ct);
            Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
            Assert.NotNull(stopped.EndedAtUtc);
            Assert.Equal(entry.EndedAtUtc, stopped.EndedAtUtc);
            using var otherTenant = await http.GetAsync($"{RemoteSupportV3Protocol.AgentPath(client.TenantId + 1, client.AgentId)}/history", ct);
            Assert.Equal(HttpStatusCode.Forbidden, otherTenant.StatusCode);
        }
        finally { await system.Terminate(); }
    }

    [Fact]
    public async Task ManagedDesktopRequiresSeparateEnrollmentAndRevokesItsExactGatewayView()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 13);
        var system = ActorSystem.Create("managed-desktop-enrollment-test");
        try
        {
            await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.Disabled);
            var access = Assert.IsType<TestOperatorAccess>(app.Services.GetRequiredService<IEffectiveAccessService>());
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
            var instance = Guid.NewGuid();
            http.DefaultRequestHeaders.Add("X-NetRatel-Viewer-Instance", instance.ToString("D"));
            var path = RemoteSupportV3Protocol.AgentPath(client.TenantId, client.AgentId);
            var enrollmentPath = path + "/managed-desktop-enrollment";
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var gateway = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
            using var control = gateway.Connect(cancellationToken: ct);
            var inventory = new RemoteSupportV3WindowsInventory { Generation = 1 };
            inventory.Targets.Add(new RemoteSupportV3WindowsTarget
            {
                SessionId = 2, Label = "Dedicated test desktop", LogonFingerprint = new string('A', 64),
                ManagedDesktopEligible = true, ManagedDesktopAccountFingerprint = new string('C', 64)
            });
            inventory.Targets.Add(new RemoteSupportV3WindowsTarget { SessionId = 3, Label = "Other test desktop", LogonFingerprint = new string('B', 64) });
            var hello = new RemoteSupportV3Presence
            {
                Version = 3, ConnectionId = agent.ConnectionId.ToString("D"),
                ConnectionEpoch = (ulong)agent.ConnectionEpoch, ManagedDesktop = true, ForegroundInput = true
            };
            await control.RequestStream.WriteAsync(new() { Hello = hello }, ct);
            await PublishInventoryAsync();
            var enrollmentRequest = new RemoteSupportV3EnrollDesktopRequest(2, inventory.Generation,
                "TEST-APPROVAL", true, DateTimeOffset.UtcNow.AddHours(1), null)
            {
                ExpectedLogonFingerprint = inventory.Targets[0].LogonFingerprint, AllowAllDisplays = true
            };
            using (var denied = await http.PutAsJsonAsync(enrollmentPath, enrollmentRequest, ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            http.DefaultRequestHeaders.Add("X-Test-Step-Up", "mfa");
            access.AllowManagedDesktop = true;
            using (var unenrolled = await http.PostAsJsonAsync(path + "/sessions", OpenRequest(2), ct))
                Assert.Equal(HttpStatusCode.Conflict, unenrolled.StatusCode);
            access.AllowManagedDesktop = false;
            using (var otherAccount = await http.PutAsJsonAsync(enrollmentPath, enrollmentRequest with { WindowsSessionId = 3 }, ct))
                Assert.Equal(HttpStatusCode.Conflict, otherAccount.StatusCode);
            using (var created = await http.PutAsJsonAsync(enrollmentPath, enrollmentRequest, ct))
            {
                Assert.Equal(HttpStatusCode.OK, created.StatusCode);
                var enrollment = Assert.IsType<RemoteSupportV3DesktopEnrollmentView>(
                    await created.Content.ReadFromJsonAsync<RemoteSupportV3DesktopEnrollmentView>(ct));
                Assert.True(enrollment.AccountBound);
                Assert.Equal(enrollmentRequest.CustomerApprovalReference, enrollment.CustomerApprovalReference);

                access.AllowManagedDesktop = true;
                using (var loginWithoutMfa = app.GetTestClient())
                {
                    loginWithoutMfa.DefaultRequestHeaders.Add("X-Test-Login", "support-operator-without-settings");
                    var inventoryWithoutMfa = (await loginWithoutMfa.GetFromJsonAsync<RemoteSupportV3InventoryResponse>(path + "/inventory", ct))!;
                    Assert.Null(inventoryWithoutMfa.ManagedDesktop);
                    Assert.True(inventoryWithoutMfa.CanRequestManagedStepUp);
                    Assert.Equal(new(RemoteSupportV3AccessMode.ManagedDesktop, RemoteSupportV3Readiness.ManagedStepUpRequired),
                        Assert.Single(inventoryWithoutMfa.UnavailableModes));
                }

                // A changed account cannot inherit enrollment. The same account can open a fresh logon.
                inventory.Generation++;
                inventory.Targets[0].LogonFingerprint = new string('D', 64);
                inventory.Targets[0].ManagedDesktopAccountFingerprint = new string('E', 64);
                await PublishInventoryAsync();
                access.AllowManagedDesktop = true;
                using (var differentAccount = await http.PostAsJsonAsync(path + "/sessions", OpenRequest(2), ct))
                    Assert.Equal(HttpStatusCode.Conflict, differentAccount.StatusCode);
                using (var staleApproval = await http.PutAsJsonAsync(enrollmentPath,
                    enrollmentRequest with { ExpectedEnrollmentId = enrollment.Id, InventoryGeneration = inventory.Generation }, ct))
                    Assert.Equal(HttpStatusCode.Conflict, staleApproval.StatusCode);
                inventory.Generation++;
                inventory.Targets[0].ManagedDesktopAccountFingerprint = new string('C', 64);
                await PublishInventoryAsync();
                using (var priorLogon = await http.PostAsJsonAsync(path + "/sessions",
                    OpenRequest(2) with { ExpectedLogonFingerprint = enrollmentRequest.ExpectedLogonFingerprint }, ct))
                    Assert.Equal(HttpStatusCode.Conflict, priorLogon.StatusCode);

                access.AllowManagedDesktop = false;
                access.AllowManagedDesktopControl = true;
                using (var controlOnly = await http.PostAsJsonAsync(path + "/sessions", OpenRequest(2), ct))
                    Assert.Equal(HttpStatusCode.Conflict, controlOnly.StatusCode);
                access.AllowManagedDesktopControl = false;
                access.AllowManagedDesktop = true;
                using (var otherLogon = await http.PostAsJsonAsync(path + "/sessions", OpenRequest(3), ct))
                    Assert.Equal(HttpStatusCode.Conflict, otherLogon.StatusCode);
                using var opened = await http.PostAsJsonAsync(path + "/sessions", OpenRequest(2), ct);
                Assert.Equal(HttpStatusCode.Accepted, opened.StatusCode);
                var session = Assert.IsType<RemoteSupportV3SessionView>(
                    await opened.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct));
                Assert.Equal(RemoteSupportV3AccessMode.ManagedDesktop, session.AccessMode);
                Assert.Equal("Preparing", session.State);
                var reservedInventory = (await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>(path + "/inventory", ct))!;
                Assert.Null(reservedInventory.ManagedDesktop);
                Assert.Contains(new RemoteSupportV3UnavailableMode(RemoteSupportV3AccessMode.ManagedDesktop, "target_busy"),
                    reservedInventory.UnavailableModes);
                var sessionPath = $"{path}/sessions/{session.Id:D}";
                using var ticket = await http.PostAsync(sessionPath + "/viewer-ticket", null, ct);
                var ws = app.GetTestServer().CreateWebSocketClient();
                ws.ConfigureRequest = request =>
                {
                    request.Headers.Origin = Origin;
                    request.Headers["X-Test-Login"] = OperatorSession;
                    request.Headers["X-Test-Step-Up"] = "mfa";
                };
                using var viewer = await ws.ConnectAsync(new Uri($"ws://localhost{sessionPath}/viewer"), ct);
                await AttachAsync(viewer, (await ticket.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct))!, ct);
                Assert.True(await control.ResponseStream.MoveNext(ct));
                var request = Assert.IsType<RemoteSupportV3ConsentRequest>(control.ResponseStream.Current.Request);
                Assert.Equal(enrollment.Id.ToString("D"), request.ManagedDesktopEnrollmentId);
                Assert.Equal(new string('D', 64), request.Target.LogonFingerprint);
                Assert.True(request.ManagedDesktopAllDisplays);
                await control.RequestStream.WriteAsync(new()
                {
                    Status = new() { SessionId = request.SessionId, Stage = RemoteSupportV3AgentStage.ManagedReady }
                }, ct);
                Assert.True(await control.ResponseStream.MoveNext(ct));
                var grant = Assert.IsType<RemoteSupportV3MediaGrant>(control.ResponseStream.Current.Media);
                var media = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(channel);
                using var snapshots = media.Connect(cancellationToken: ct);
                await snapshots.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Route = grant } }, ct);
                Assert.True(await snapshots.ResponseStream.MoveNext(ct));
                await WriteSnapshotAsync(snapshots, grant, 1, TestJpeg, ct);
                await AcknowledgeAsync(viewer, await ReadSnapshotAsync(viewer, TestJpeg, ct), ct);
                Assert.True(await snapshots.ResponseStream.MoveNext(ct));
                using (var viewOnly = await http.PostAsync(sessionPath + "/control-ticket", null, ct))
                    Assert.Equal(HttpStatusCode.Forbidden, viewOnly.StatusCode);
                access.AllowManagedDesktopControl = true;
                using (var controlTicket = await http.PostAsync(sessionPath + "/control-ticket", null, ct))
                    Assert.Equal(HttpStatusCode.OK, controlTicket.StatusCode);

                using var revoked = await http.DeleteAsync($"{enrollmentPath}?expectedEnrollmentId={enrollment.Id:D}", ct);
                Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
                Assert.True(await control.ResponseStream.MoveNext(ct));
                Assert.Equal(request.SessionId, control.ResponseStream.Current.StopSessionId);
                await PublishInventoryAsync();
                var after = await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>(path + "/inventory", ct);
                Assert.False(after!.Available);
                Assert.Null(after.ManagedDesktop);
            }

            RemoteSupportV3OpenRequest OpenRequest(int session) =>
                new(Guid.NewGuid(), session, inventory.Generation, "Verify managed access", instance)
                {
                    AccessMode = RemoteSupportV3AccessMode.ManagedDesktop,
                    ExpectedLogonFingerprint = inventory.Targets.FirstOrDefault(target => target.SessionId == session)?.LogonFingerprint
                };

            async Task PublishInventoryAsync()
            {
                await control.RequestStream.WriteAsync(new() { Inventory = inventory }, ct);
                Assert.True(await control.ResponseStream.MoveNext(ct));
                Assert.True(control.ResponseStream.Current.Accepted);
            }
        }
        finally { await system.Terminate(); }
    }

    [Fact]
    public async Task TwentyRequestsReleaseTheTargetAndAReplacementControlStreamUsesTheSamePresence()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 9);
        var system = ActorSystem.Create("remote-support-v3-repeated-requests");
        try
        {
            await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl);
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
            var instance = Guid.NewGuid();
            http.DefaultRequestHeaders.Add("X-NetRatel-Viewer-Instance", instance.ToString("D"));
            var path = RemoteSupportV3Protocol.AgentPath(client.TenantId, client.AgentId);
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
            var ws = app.GetTestServer().CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers.Origin = Origin;
                request.Headers["X-Test-Login"] = OperatorSession;
            };

            const long generation = 4;
            Task PublishInventoryAsync(Grpc.Core.AsyncDuplexStreamingCall<RemoteSupportV3AgentControl,
                RemoteSupportV3GatewayControl> stream) =>
                stream.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
                {
                    Inventory = new()
                    {
                        Generation = generation,
                        Targets = { new RemoteSupportV3WindowsTarget { SessionId = 2, Label = "Synthetic desktop", LogonFingerprint = new string('A', 64) } }
                    }
                }, ct);

            async Task<Grpc.Core.AsyncDuplexStreamingCall<RemoteSupportV3AgentControl, RemoteSupportV3GatewayControl>> ConnectAsync()
            {
                var stream = control.Connect(cancellationToken: ct);
                await stream.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
                {
                    Hello = new() { Version = 3, ConnectionId = agent.ConnectionId.ToString("D"), ConnectionEpoch = (ulong)agent.ConnectionEpoch }
                }, ct);
                await PublishInventoryAsync(stream);
                Assert.True(await stream.ResponseStream.MoveNext(ct));
                Assert.True(stream.ResponseStream.Current.Accepted);
                return stream;
            }

            var commands = await ConnectAsync();
            try
            {
                for (var cycle = 0; cycle < 20; cycle++)
                {
                    using var opened = await http.PostAsJsonAsync($"{path}/sessions",
                        new RemoteSupportV3OpenRequest(Guid.NewGuid(), 2, generation, "Verify repeatable cleanup", instance), ct);
                    Assert.Equal(HttpStatusCode.Accepted, opened.StatusCode);
                    var session = (await opened.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct))!;
                    Assert.Equal(RemoteSupportV3Readiness.ClientInputUnsupported, session.ControlUnavailableReason);
                    var sessionPath = $"{path}/sessions/{session.Id:D}";
                    using var ticket = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
                    using var viewer = await ws.ConnectAsync(new Uri($"ws://localhost{sessionPath}/viewer"), ct);
                    await AttachAsync(viewer, (await ticket.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct))!, ct);
                    Assert.True(await commands.ResponseStream.MoveNext(ct));
                    var request = Assert.IsType<RemoteSupportV3ConsentRequest>(commands.ResponseStream.Current.Request);
                    Assert.Equal(session.Id.ToString("D"), request.SessionId);

                    if (cycle == 10)
                    {
                        commands.Dispose();
                        await ExpectTerminalAsync(http, sessionPath, "control_gateway_disconnected", ct);
                        commands = await ConnectAsync();
                        continue;
                    }

                    if (cycle == 4)
                    {
                        await SendStatusAsync(RemoteSupportV3AgentStage.AllowView);
                        await SendStatusAsync(RemoteSupportV3AgentStage.Ready);
                        Assert.True(await commands.ResponseStream.MoveNext(ct));
                        var grant = Assert.IsType<RemoteSupportV3MediaGrant>(commands.ResponseStream.Current.Media);
                        var media = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(channel);
                        using var viewing = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        using var snapshots = media.Connect(cancellationToken: viewing.Token);
                        await snapshots.RequestStream.WriteAsync(new()
                        {
                            Hello = new()
                            {
                                Presence = new() { Version = 3, ConnectionId = agent.ConnectionId.ToString("D"), ConnectionEpoch = (ulong)agent.ConnectionEpoch },
                                Route = grant
                            }
                        }, ct);
                        using var closedPipe = new MemoryStream();
                        var helperExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var watchTarget = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var watcher = watchTarget.Task.WaitAsync(viewing.Token);
                        var capture = RemoteSupportV3MediaClient.RunCaptureStreamAsync(grant.RouteEpoch, closedPipe, () => true,
                            async () => await snapshots.ResponseStream.MoveNext(viewing.Token) ? snapshots.ResponseStream.Current : null,
                            _ => throw new InvalidOperationException("The closed capture pipe cannot produce a frame."), viewing.Token);
                        var completion = RemoteSupportV3ViewLifetime.CompleteAsync(helperExit.Task, capture, watcher, watcher,
                            () => helperExit.Task.IsCompletedSuccessfully ? helperExit.Task.Result : null, viewing, _ => { });

                        await Assert.ThrowsAsync<EndOfStreamException>(() => capture);
                        helperExit.SetResult(WindowsSupportViewPipe.DesktopUnavailableExitCode);
                        var outcome = await completion.WaitAsync(ct);
                        Assert.Equal(RemoteSupportV3ViewEndReason.DesktopUnavailable, outcome.Reason);
                        await SendStatusAsync(RemoteSupportV3AgentStage.CaptureFailed, outcome.Reason);
                        await ExpectTerminalAsync(http, sessionPath, "windows_desktop_unavailable", ct);
                    }
                    else if (cycle % 3 == 0)
                    {
                        await SendStatusAsync(RemoteSupportV3AgentStage.DenyView);
                        await ExpectTerminalAsync(http, sessionPath, "local_denial", ct);
                    }
                    else
                    {
                        if (cycle % 3 == 1) await SendStatusAsync(RemoteSupportV3AgentStage.AllowView);
                        using var stopped = await http.PostAsync($"{sessionPath}/stop", null, ct);
                        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
                        await ExpectTerminalAsync(http, sessionPath, "operator_stop", ct);
                    }

                    Assert.True(await commands.ResponseStream.MoveNext(ct));
                    Assert.Equal(request.SessionId, commands.ResponseStream.Current.StopSessionId);
                    if (cycle == 4)
                    {
                        await PublishInventoryAsync(commands);
                        Assert.True(await commands.ResponseStream.MoveNext(ct));
                        Assert.True(commands.ResponseStream.Current.Accepted);
                        var inventory = await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct);
                        Assert.True(inventory!.Available);
                        Assert.Equal(generation, inventory.Generation);
                    }

                    Task SendStatusAsync(RemoteSupportV3AgentStage stage,
                        RemoteSupportV3ViewEndReason reason = RemoteSupportV3ViewEndReason.Unspecified) =>
                        commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
                        {
                            Status = new() { SessionId = request.SessionId, Stage = stage, EndReason = reason }
                        }, ct);
                }
            }
            finally { commands.Dispose(); }
        }
        finally { await system.Terminate(); }
    }

    private static async Task ExpectTerminalAsync(HttpClient http, string path, string reason, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(30));
        do
        {
            var session = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(path, ct))!;
            if (session.State is "Ended" or "Denied" or "Failed" or "Expired")
            {
                Assert.Equal(reason, session.ReasonCode);
                return;
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private static async Task AttachAsync(WebSocket viewer, RemoteSupportV3ViewerTicket ticket, CancellationToken ct)
    {
        await viewer.SendAsync(WebEncoders.Base64UrlDecode(ticket.Ticket).AsMemory(), WebSocketMessageType.Binary, true, ct);
        var confirmed = new byte[4];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(viewer, confirmed, ct);
        Assert.Equal("NRH3"u8.ToArray(), confirmed);
    }

    private static async Task CloseViewerAsync(WebSocket viewer, CancellationToken ct)
    {
        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Transport intentionally closed", ct);
        Assert.Equal(WebSocketMessageType.Close, (await viewer.ReceiveAsync(new byte[16].AsMemory(), ct)).MessageType);
    }

    private static Task WriteSnapshotAsync(Grpc.Core.AsyncDuplexStreamingCall<RemoteSupportV3AgentMedia, RemoteSupportV3RenderCredit> snapshots,
        RemoteSupportV3MediaGrant grant, long sequence, byte[] jpeg, CancellationToken ct) =>
        snapshots.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
        {
            Frame = new()
            {
                Sequence = sequence, RouteEpoch = grant.RouteEpoch, DisplayGeneration = 1, CapturedUnixMs = 1,
                Width = 32, Height = 16, Jpeg = ByteString.CopyFrom(jpeg)
            }
        }, ct);

    private static async Task<byte[]> ReadSnapshotAsync(WebSocket viewer, byte[] jpeg, CancellationToken ct)
    {
        var frame = new byte[RemoteSupportV3Protocol.FrameHeaderBytes + jpeg.Length];
        var length = await RemoteSupportV3MediaWire.ReadViewerMessageAsync(viewer, frame, ct);
        if (length == 16 && frame.AsSpan(0, 4).SequenceEqual("NRT3"u8))
            length = await RemoteSupportV3MediaWire.ReadViewerMessageAsync(viewer, frame, ct);
        Assert.Equal(frame.Length, length);
        Assert.Equal(jpeg, frame[RemoteSupportV3Protocol.FrameHeaderBytes..]);
        return frame;
    }

    private static ValueTask AcknowledgeAsync(WebSocket viewer, byte[] frame, CancellationToken ct)
    {
        var ack = new byte[RemoteSupportV3Protocol.AckBytes];
        "NRA3"u8.CopyTo(ack);
        frame.AsSpan(20, sizeof(long)).CopyTo(ack.AsSpan(4));
        frame.AsSpan(12, sizeof(long)).CopyTo(ack.AsSpan(12));
        frame.AsSpan(44, sizeof(long)).CopyTo(ack.AsSpan(20));
        return viewer.SendAsync(ack.AsMemory(), WebSocketMessageType.Binary, true, ct);
    }

    private static async Task AssertAttendedControlAsync(WebApplication app, HttpClient http, WebSocketClient ws,
        string path, ClientKey client, GrpcChannel channel,
        Grpc.Core.AsyncDuplexStreamingCall<RemoteSupportV3AgentControl, RemoteSupportV3GatewayControl> lifecycle,
        RemoteSupportV3Presence presence, Func<long, Task> render, CancellationToken ct)
    {
        var access = Assert.IsType<TestOperatorAccess>(app.Services.GetRequiredService<IEffectiveAccessService>());
        access.AllowControl = false;
        var viewOnly = (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(path, ct))!;
        Assert.False(viewOnly.ControlAvailable);
        Assert.Equal(RemoteSupportV3Readiness.ControlPermissionRequired, viewOnly.ControlUnavailableReason);
        using var forbidden = await http.PostAsync(path + "/control-ticket", null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        access.AllowControl = true;

        using var response = await http.PostAsync(path + "/control-ticket", null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(await response.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct));
        using var browser = await ws.ConnectAsync(new Uri($"ws://localhost{path}/control"), ct);
        var proof = WebEncoders.Base64UrlDecode(ticket.Ticket);
        await browser.SendAsync(proof.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        var offer = Assert.IsType<RemoteSupportV3InputOffer>(lifecycle.ResponseStream.Current.InputOffer);
        var input = new AgentRemoteSupportV3InputGateway.AgentRemoteSupportV3InputGatewayClient(channel);

        var hello = new RemoteSupportV3InputHello
        {
            Presence = presence, ControllerId = offer.ControllerId, SessionId = offer.SessionId,
            RouteEpoch = offer.RouteEpoch, LocallyApproved = true, AttachGrant = offer.AttachGrant
        };
        using (var stale = input.Connect(cancellationToken: ct))
        {
            var wrongRoute = hello.Clone();
            wrongRoute.RouteEpoch++;
            await stale.RequestStream.WriteAsync(new() { Hello = wrongRoute }, ct);
            var refusal = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => stale.ResponseStream.MoveNext(ct));
            Assert.Equal(Grpc.Core.StatusCode.PermissionDenied, refusal.StatusCode);
        }

        using var controller = input.Connect(cancellationToken: ct);
        await controller.RequestStream.WriteAsync(new() { Hello = hello }, ct);
        var approval = new byte[8];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browser, approval, ct);
        Assert.Equal("NRC3"u8.ToArray(), approval[..4]);
        Assert.InRange(BinaryPrimitives.ReadUInt32LittleEndian(approval.AsSpan(4)), 1u, 300_000u);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var supportSessionId = Guid.ParseExact(offer.SessionId, "D");
        async Task<RemoteSupportV3Controller?> GrantAsync() =>
            (await scope.ServiceProvider.GetRequiredService<IRemoteSupportV3LifecycleStore>().GetAsync(
                new(client.TenantId, client.AgentId, supportSessionId), ct))?.Controller;
        var grant = Assert.IsType<RemoteSupportV3Controller>(await GrantAsync());
        var packet = new byte[RemoteSupportV3ControlProtocol.EventBytes];
        var acknowledged = new byte[sizeof(long)];
        async Task ExchangeAsync(long sequence, RemoteSupportV3InputKind kind, long frame = 0, ushort code = 0)
        {
            BinaryPrimitives.WriteInt64LittleEndian(packet, sequence);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8), frame);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(16), frame == 0 ? 0 : 1);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(34), code);
            packet[36] = (byte)kind;
            await browser.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct);
            Assert.True(await controller.ResponseStream.MoveNext(ct));
            Assert.Equal(packet, controller.ResponseStream.Current.Input.ToByteArray());
            await controller.RequestStream.WriteAsync(new() { AcknowledgedSequence = sequence }, ct);
            await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browser, acknowledged, ct);
            Assert.Equal(sequence, BinaryPrimitives.ReadInt64LittleEndian(acknowledged));
        }

        await render(3);
        await ExchangeAsync(1, RemoteSupportV3InputKind.Activate, 3);
        await ExchangeAsync(2, RemoteSupportV3InputKind.KeyDown, 3, 0x1e);
        await ExchangeAsync(3, RemoteSupportV3InputKind.Pause);
        Assert.Equal(grant, await GrantAsync());
        await render(4);
        await ExchangeAsync(4, RemoteSupportV3InputKind.Activate, 4);
        await ExchangeAsync(5, RemoteSupportV3InputKind.KeyDown, 4, 0x30);
        Assert.Equal(grant, await GrantAsync());

        await browser.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.False(await controller.ResponseStream.MoveNext(ct));
        Assert.Equal(WebSocketMessageType.Close, (await browser.ReceiveAsync(acknowledged.AsMemory(), ct)).MessageType);
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        Assert.Equal(offer.ControllerId, lifecycle.ResponseStream.Current.StopControllerId);

        var transitions = await db.RemoteSupportAuditEvents.Where(row => row.RemoteSupportSessionId == supportSessionId &&
                row.EventType.StartsWith("control_")).OrderBy(row => row.LifecycleRevision).Select(row => row.EventType).ToArrayAsync(ct);
        Assert.Equal(["control_requested", "control_granted", "control_released"], transitions);
    }

    private async Task<WebApplication> BuildAppAsync(ClientKey client, RemoteSupportV3Agent agent, ActorSystem system,
        CancellationToken ct, RemoteSupportAccessMode initialAccess, string? sharedDatabase = null, ReplicaListener? replica = null,
        string? signInCertificatePin = null)
    {
        var connection = sharedDatabase ?? await fixture.CreateOrchestratorDatabaseAsync(ct);
        var builder = WebApplication.CreateBuilder();
        if (replica is null) builder.WebHost.UseTestServer();
        else
        {
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.ListenLocalhost(replica.HttpPort, listener => listener.Protocols = HttpProtocols.Http1);
                kestrel.ListenLocalhost(replica.GrpcPort, listener => listener.Protocols = HttpProtocols.Http2);
                replica.Peers.Listen(kestrel, replica.HttpPort, replica.GrpcPort);
            });
            builder.Services.AddSingleton(_ => replica.Peers);
            builder.Services.AddSingleton<RemoteSupportV3EdgeDirectory>();
            builder.Services.AddSingleton<RemoteSupportV3ReplicaRelay>();
            builder.Services.AddHttpForwarder();
        }
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddDbContext<NetRatelIdentityDbContext>(options => options.UseInMemoryDatabase(client.AgentId.ToString("N")));
        builder.Configuration["Branding:OrganizationName"] = "Synthetic Support";
        builder.Configuration["Branding:SiteUrl"] = Origin;
        if (signInCertificatePin is not null)
        {
            builder.Configuration["RemoteSupport:ManagedWindowsSignIn:Enabled"] = "true";
            builder.Configuration["RemoteSupport:ManagedWindowsSignIn:AuthorityPort"] = "9443";
            builder.Configuration["RemoteSupport:ManagedWindowsSignIn:GatewayCertificateSha256"] = signInCertificatePin;
        }
        builder.Services.Configure<DeploymentBrandingOptions>(builder.Configuration.GetSection(DeploymentBrandingOptions.SectionName));
        builder.Services.AddScoped<IDeploymentBrandingService, DeploymentBrandingService>();
        builder.Services.AddNetRatelRemoteSupportLifecycle();
        builder.Services.AddSingleton(system);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IEffectiveAccessService, TestOperatorAccess>();
        builder.Services.AddSingleton<IClientPresenceRouter>(new TestPresence(client, agent));
        builder.Services.AddSingleton<ManagedPolicyProof>();
        builder.Services.AddSingleton<RemoteSupportV3Admission>();
        builder.Services.AddSingleton<RemoteSupportV3Runtime>();
        builder.Services.AddSingleton<RemoteSupportV3RdpTunnels>();
        builder.Services.AddSingleton<RemoteSupportV3Relay>();
        builder.Services.AddSingleton<RemoteSupportV3ControlRelay>();
        builder.Services.AddSingleton<RemoteSupportVoiceRelay>();
        builder.Services.AddScoped<IEventRecorder, OutboxEventRecorder>();
        builder.Services.AddSingleton<ICorrelationContext, SettingsCorrelation>();
        builder.Services.AddSingleton<IRemoteSupportV3Authority>(services =>
        {
            var store = services.GetRequiredService<RemoteSupportLifecycleStore>();
            var policy = services.GetRequiredService<IRemoteSupportV3PolicySource>();
            var props = RemoteSupportSessionActor.V3Props(store, policy, TimeSpan.FromSeconds(3), false);
            var router = system.ActorOf(RemoteSupportSessionRouterActor.V3Props(null, props));
            return new AkkaRemoteSupportV3Authority(new FixedRegion(router), store, TimeSpan.FromSeconds(3));
        });
        builder.Services.AddGrpc();
        builder.Services.AddAuthentication("FixtureCookie").AddCookie("FixtureCookie", options =>
        {
            options.Events.OnRedirectToAccessDenied = denied =>
            {
                denied.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("AgentGatewayAccess", policy => policy.RequireClaim("role", "agent"));
            options.AddPolicy("RemoteSupportOperator", policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(AgentRemoteSupportV3Endpoints.AuthorizationPolicy, policy => policy.RequireAuthenticatedUser());
            options.AddPolicy("InstanceAdministrator", policy => policy.RequireClaim("sid", OperatorSession));
            options.AddPolicy("InteractiveAccount", policy => policy.RequireAuthenticatedUser());
        });

        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            if (!await db.Agents.AnyAsync(entry => entry.Id == client.AgentId, ct))
            {
                db.Tenants.Add(new Tenant { Id = client.TenantId, Name = "Synthetic tenant", RemoteSupportMode = initialAccess });
                db.Agents.Add(new Agent { Id = client.AgentId, TenantId = client.TenantId });
                await db.SaveChangesAsync(ct);
            }
        }
        app.Use(async (http, next) =>
        {
            var subject = client.AgentId.ToString("D");
            if (http.Request.Path.Value!.StartsWith("/netratel.gateway.v1.", StringComparison.Ordinal))
                http.User = new(new ClaimsIdentity(
                [
                    new("role", "agent"), new("sub", subject), new("agent_id", subject),
                    new("tenant_id", client.TenantId.ToString()), new("scope", "netratel:connect")
                ], "TestAgent"));
            else if (http.Request.Headers.TryGetValue("X-Test-Login", out var login))
            {
                var identity = new ClaimsIdentity(
                [
                    new("sub", "test-operator"), new("iss", Origin), new("sid", login.ToString()),
                    new("exp", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString())
                ], "Oidc");
                if (http.Request.Headers["X-Test-Step-Up"] == "mfa")
                {
                    identity.AddClaim(new("amr", "mfa"));
                    identity.AddClaim(new("auth_time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()));
                }
                http.User = new(identity);
            }
            await next();
        });
        app.UseWebSockets();
        app.UseAuthorization();
        if (replica is not null) app.Use(app.Services.GetRequiredService<RemoteSupportV3ReplicaRelay>().InvokeAsync);
        app.MapAgentRemoteSupportV3Endpoints();
        app.MapRemoteSupportSessionAdministration();
        app.MapRemoteSupportSettingsEndpoints();
        app.MapGrpcService<AgentRemoteSupportV3ControlGatewayService>().RequireAuthorization("AgentGatewayAccess");
        app.MapGrpcService<AgentRemoteSupportV3RdpGatewayService>().RequireAuthorization("AgentGatewayAccess")
            .WithMetadata(new RemoteSupportV3ReplicaRoute(Agent: true, Media: true));
        app.MapRdpTransport();
        app.MapGrpcService<AgentRemoteSupportV3MediaGatewayService>().RequireAuthorization("AgentGatewayAccess")
            .WithMetadata(new RemoteSupportV3ReplicaRoute(Agent: true, Media: true));
        app.MapGrpcService<AgentRemoteSupportV3VoiceGatewayService>().RequireAuthorization("AgentGatewayAccess")
            .WithMetadata(new RemoteSupportV3ReplicaRoute(Agent: true, Voice: true));
        app.MapGrpcService<AgentRemoteSupportV3InputGatewayService>().RequireAuthorization("AgentGatewayAccess")
            .WithMetadata(new RemoteSupportV3ReplicaRoute(Agent: true));
        await app.StartAsync(ct);
        return app;
    }

    private sealed class FixedRegion(IActorRef router) : IRequiredActor<RemoteSupportV3Region>
    {
        public IActorRef ActorRef => router;
        public Task<IActorRef> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(router);
    }

    private sealed class SettingsCorrelation : ICorrelationContext
    {
        public string? Current => "remote-support-test";
        public string GetOrCreate() => "remote-support-test";
    }

    private sealed class TestOperatorAccess : IEffectiveAccessService
    {
        public bool AllowControl { get; set; } = true;
        public bool AllowVoice { get; set; }
        public bool AllowMicrophone { get; set; }
        public bool AllowPaste { get; set; }
        public Task<bool> HasExplicitClientGrantAsync(ClaimsPrincipal principal, string permission, int tenantId, Guid client,
            CancellationToken ct) => Task.FromResult((AllowVoice && permission == NetRatelPermissions.RemoteSupportVoice ||
                AllowMicrophone && permission == NetRatelPermissions.ManagedMicrophone ||
                AllowPaste && permission == NetRatelPermissions.RemoteSupportPaste) &&
                principal.HasClaim("sub", "test-operator") && tenantId == TenantId);
        public bool AllowManagedDesktop { get; set; }
        public bool AllowManagedDesktopControl { get; set; }

        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(principal.HasClaim("sub", "test-operator") && tenantId == TenantId &&
                (permission == NetRatelPermissions.RemoteSupport || permission == NetRatelPermissions.RemoteSupportControl && AllowControl ||
                    permission == NetRatelPermissions.TenantAdministration && principal.HasClaim("sid", OperatorSession) ||
                    permission == NetRatelPermissions.RemoteSupportManagedDesktop && AllowManagedDesktop ||
                    permission == NetRatelPermissions.RemoteSupportManagedDesktopControl && AllowManagedDesktopControl));

        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestPresence(ClientKey client, RemoteSupportV3Agent agent) : IClientPresenceRouter
    {
        public string[] Capabilities { get; set; } = [RemoteSupportV3Protocol.ViewCapability];
        public string AgentVersion { get; set; } = "0.1.7-beta.30";

        public bool FailNextRead { get; set; }

        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey key, CancellationToken cancellationToken)
        {
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new TimeoutException("Synthetic presence deadline");
            }
            return Task.FromResult(new ClientPresenceSnapshot(key, key == client ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline,
                agent.ConnectionEpoch, agent.ConnectionId, 0, DateTimeOffset.UtcNow, AgentVersion, Capabilities, null, "test", true));
        }

        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
