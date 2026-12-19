using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.RemoteSupport;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class RemoteSupportV3GatewayTests
{
    [Fact(Timeout = 90_000)]
    [Trait("category", "manual-integration")]
    public async Task Three_separate_ingresses_forward_media_and_input_and_fence_the_old_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        using var system = ActorSystem.Create("remote-support-replica-ingress");
        var replicas = CreateReplicaListeners();
        await using var owner = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl, database, replicas[0]);
        await using var browserEdge = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl, database, replicas[1]);
        await using var agentEdge = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl, database, replicas[2]);
        using var lifecycleChannel = GrpcChannel.ForAddress($"http://localhost:{replicas[0].GrpcPort}");
        using var dataChannel = GrpcChannel.ForAddress($"http://localhost:{replicas[2].GrpcPort}");
        using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{replicas[1].HttpPort}") };
        http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
        http.DefaultRequestHeaders.Add("Origin", Origin);
        var path = RemoteSupportV3Protocol.AgentPath(client.TenantId, client.AgentId);

        // An administrator on a different replica enables both features without any environment configuration.
        using var admin = new HttpClient { BaseAddress = new Uri($"http://localhost:{replicas[2].HttpPort}") };
        admin.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
        var settingsPath = $"/api/v2/tenants/{TenantId}/remote-support/settings";
        var settings = (await admin.GetFromJsonAsync<RemoteSupportSettings>(settingsPath, ct))!;
        using var enabled = await admin.PutAsJsonAsync(settingsPath, new UpdateRemoteSupportSettings(null, settings.TenantMode, settings.TenantMode)
        {
            ExpectedTenantVersion = settings.TenantVersion,
            Extensions = new() { AttendedVoice = true, AttendedPaste = true }
        }, ct);
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);

        using var lifecycle = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(lifecycleChannel)
            .Connect(cancellationToken: ct);
        var hello = new RemoteSupportV3Presence
        {
            Version = 3, ConnectionId = agent.ConnectionId.ToString("D"), ConnectionEpoch = 3, ForegroundInput = true, VoiceVersion = 1, PasteVersion = 1
        };
        var inventory = new RemoteSupportV3WindowsInventory
        {
            Generation = 1,
            Targets = { new RemoteSupportV3WindowsTarget { SessionId = 2, Label = "Synthetic desktop", LogonFingerprint = new string('A', 64) } }
        };
        await RegisterAsync(lifecycle, hello, inventory, ct);

        using (var wrongTenant = await http.GetAsync(RemoteSupportV3Protocol.AgentPath(client.TenantId + 1, client.AgentId) + "/inventory", ct))
            Assert.Equal(HttpStatusCode.Forbidden, wrongTenant.StatusCode);
        using (var invalidTarget = await http.GetAsync(RemoteSupportV3Protocol.AgentPath(client.TenantId, Guid.Empty) + "/inventory", ct))
            Assert.Equal(HttpStatusCode.Forbidden, invalidTarget.StatusCode);
        var listing = Assert.IsType<RemoteSupportV3InventoryResponse>(
            await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct));
        Assert.True(listing.Available);
        var viewerInstance = Guid.NewGuid();
        http.DefaultRequestHeaders.Add("X-NetRatel-Viewer-Instance", viewerInstance.ToString("D"));
        using var opened = await http.PostAsJsonAsync($"{path}/sessions",
            new RemoteSupportV3OpenRequest(Guid.NewGuid(), 2, listing.Generation, "Verify private forwarding", viewerInstance), ct);
        Assert.Equal(HttpStatusCode.Accepted, opened.StatusCode);
        var session = Assert.IsType<RemoteSupportV3SessionView>(await opened.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct));
        var sessionPath = $"{path}/sessions/{session.Id:D}";
        using var viewer = await ConnectBrowserAsync(http, sessionPath, "viewer", ct);
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        var consent = Assert.IsType<RemoteSupportV3ConsentRequest>(lifecycle.ResponseStream.Current.Request);
        Assert.Equal(session.Id.ToString("D"), consent.SessionId);
        await lifecycle.RequestStream.WriteAsync(new()
            { Status = new() { SessionId = consent.SessionId, Stage = RemoteSupportV3AgentStage.AllowView } }, ct);
        await lifecycle.RequestStream.WriteAsync(new()
            { Status = new() { SessionId = consent.SessionId, Stage = RemoteSupportV3AgentStage.Ready } }, ct);
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        var grant = Assert.IsType<RemoteSupportV3MediaGrant>(lifecycle.ResponseStream.Current.Media);
        var media = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(dataChannel);
        using (var stale = media.Connect(cancellationToken: ct))
        {
            var retired = grant.Clone();
            retired.RouteEpoch--;
            if (retired.RouteEpoch == 0) retired.RouteEpoch = grant.RouteEpoch + 1;
            await stale.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Route = retired } }, ct);
            var rejected = await Assert.ThrowsAsync<RpcException>(() => stale.ResponseStream.MoveNext(ct));
            Assert.Equal(StatusCode.PermissionDenied, rejected.StatusCode);
        }

        using var snapshots = media.Connect(cancellationToken: ct);
        await snapshots.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Route = grant } }, ct);
        Assert.True(await snapshots.ResponseStream.MoveNext(ct));
        Assert.Equal(grant.RouteEpoch, snapshots.ResponseStream.Current.RouteEpoch);
        await WriteSnapshotAsync(snapshots, grant, 1, TestJpeg, ct);
        var frame = await ReadSnapshotAsync(viewer, TestJpeg, ct);
        // Withhold render credit while trying to request control at another ingress.
        using (var noRender = await http.PostAsync($"{sessionPath}/control-ticket", null, ct))
            Assert.Equal(HttpStatusCode.Conflict, noRender.StatusCode);
        await AcknowledgeAsync(viewer, frame, ct);
        Assert.True(await snapshots.ResponseStream.MoveNext(ct));

        // View-only voice crosses separate browser and agent ingress replicas.
        var grants = Assert.IsType<TestOperatorAccess>(owner.Services.GetRequiredService<IEffectiveAccessService>());
        using (var denied = await http.PostAsync($"{sessionPath}/control-ticket?voice=1", null, ct))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        grants.AllowVoice = true;
        using var browserVoice = await ConnectBrowserAsync(http, sessionPath, "control", ct, "?voice=1");
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        var invite = Assert.IsType<RemoteSupportV3VoiceOffer>(lifecycle.ResponseStream.Current.VoiceOffer);
        Assert.True(VoiceFormat.Negotiate(new((int)invite.Version, invite.SampleRate, invite.Channels, invite.SampleBits, invite.FrameMs)));
        var voice = new AgentRemoteSupportV3VoiceGateway.AgentRemoteSupportV3VoiceGatewayClient(dataChannel);
        using var audio = voice.Connect(cancellationToken: ct);
        await audio.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Offer = invite } }, ct);
        await audio.RequestStream.WriteAsync(new() { Data = Google.Protobuf.ByteString.CopyFrom(new byte[] { 2 }) }, ct);
        var signal = new byte[1];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserVoice, signal, ct);
        Assert.Equal(2, signal[0]);
        await browserVoice.SendAsync(new byte[] { 4 }.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.True(await audio.ResponseStream.MoveNext(ct));
        Assert.Equal(4, audio.ResponseStream.Current.Data[0]);
        await audio.RequestStream.WriteAsync(new() { Data = Google.Protobuf.ByteString.CopyFrom(new byte[] { 5 }) }, ct);
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserVoice, signal, ct);
        Assert.Equal(5, signal[0]);
        var sound = RemoteSupportVoiceTests.Frame(1, DateTimeOffset.UtcNow);
        await browserVoice.SendAsync(sound.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.True(await audio.ResponseStream.MoveNext(ct));
        Assert.Equal(sound, audio.ResponseStream.Current.Data.ToByteArray());
        await audio.RequestStream.WriteAsync(new() { Data = Google.Protobuf.ByteString.CopyFrom(sound) }, ct);
        var heard = new byte[VoiceFrames.Size];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserVoice, heard, ct);
        Assert.Equal(sound, heard);

        grants.AllowPaste = true;
        using var browserInput = await ConnectBrowserAsync(http, sessionPath, "control", ct, "?inputResults=1&paste=1");
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        var offer = Assert.IsType<RemoteSupportV3InputOffer>(lifecycle.ResponseStream.Current.InputOffer);
        using var controller = new AgentRemoteSupportV3InputGateway.AgentRemoteSupportV3InputGatewayClient(dataChannel)
            .Connect(cancellationToken: ct);
        await controller.RequestStream.WriteAsync(new()
        {
            Hello = new()
            {
                Presence = hello, SessionId = consent.SessionId, ControllerId = offer.ControllerId,
                RouteEpoch = offer.RouteEpoch, AttachGrant = offer.AttachGrant, LocallyApproved = true
            }
        }, ct);
        Assert.True(offer.Paste);
        var approval = new byte[25];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserInput, approval, ct);
        Assert.Equal("NRC3"u8.ToArray(), approval[..4]);
        Assert.Equal(1, approval[24]);
        var ack = new byte[8];

        await WriteSnapshotAsync(snapshots, grant, 2, TestJpeg, ct);
        await AcknowledgeAsync(viewer, await ReadSnapshotAsync(viewer, TestJpeg, ct), ct);
        Assert.True(await snapshots.ResponseStream.MoveNext(ct));
        var packet = new byte[RemoteSupportV3ControlProtocol.EventBytes];
        BinaryPrimitives.WriteInt64LittleEndian(packet, 1);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8), 2);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(16), 1);
        packet[^1] = (byte)RemoteSupportV3InputKind.Activate;
        await browserInput.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.True(await controller.ResponseStream.MoveNext(ct));
        Assert.Equal(packet, controller.ResponseStream.Current.Input.ToByteArray());
        await controller.RequestStream.WriteAsync(new() { AcknowledgedSequence = 1 }, ct);
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserInput, ack, ct);
        Assert.Equal(1, BinaryPrimitives.ReadInt64LittleEndian(ack));

        BinaryPrimitives.WriteInt64LittleEndian(packet, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(34), 0x1e);
        packet[^1] = (byte)RemoteSupportV3InputKind.KeyDown;
        await browserInput.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Assert.True(await controller.ResponseStream.MoveNext(ct));
        Assert.Equal(packet, controller.ResponseStream.Current.Input.ToByteArray());
        await controller.RequestStream.WriteAsync(new() { AcknowledgedSequence = 2 }, ct);
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserInput, ack, ct);
        Assert.Equal(2, BinaryPrimitives.ReadInt64LittleEndian(ack));

        // Exercise the largest allowed request across WSS and the gRPC owner edge.
        var text = new byte[RemoteSupportPaste.MaximumPacketBytes];
        packet.CopyTo(text, 0);
        BinaryPrimitives.WriteInt64LittleEndian(text, 3);
        BinaryPrimitives.WriteInt32LittleEndian(text.AsSpan(24), RemoteSupportPaste.MaximumBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(text.AsSpan(34), 1);
        text[36] = (byte)RemoteSupportV3InputKind.Paste;
        BinaryPrimitives.WriteInt64LittleEndian(text.AsSpan(37), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        text.AsSpan(RemoteSupportPaste.HeaderBytes).Fill(65);
        await browserInput.SendAsync(text.AsMemory(0, 4096), WebSocketMessageType.Binary, false, ct);
        await browserInput.SendAsync(text.AsMemory(4096), WebSocketMessageType.Binary, true, ct);
        Assert.True(await controller.ResponseStream.MoveNext(ct));
        Assert.True(text.AsSpan().SequenceEqual(controller.ResponseStream.Current.Input.Span));
        await controller.RequestStream.WriteAsync(new()
        {
            Result = new() { Sequence = 3, Outcome = RemoteSupportV3InputOutcome.ChordUncertain }
        }, ct);
        var pasteAck = new byte[9];
        await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(browserInput, pasteAck, ct);
        Assert.Equal(3, BinaryPrimitives.ReadInt64LittleEndian(pasteAck));
        Assert.Equal((byte)RemoteSupportV3InputOutcome.ChordUncertain, pasteAck[8]);

        grants.AllowVoice = false;
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        Assert.Equal(invite.Generation, lifecycle.ResponseStream.Current.StopVoice);
        using (var late = voice.Connect(cancellationToken: ct))
        {
            await late.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Offer = invite } }, ct);
            var denied = await Assert.ThrowsAsync<RpcException>(() => late.ResponseStream.MoveNext(ct));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        }

        // Keep the viewer slow while access is revoked on the owner.
        await WriteSnapshotAsync(snapshots, grant, 3, TestJpeg, ct);
        _ = await ReadSnapshotAsync(viewer, TestJpeg, ct);
        var permission = Assert.IsType<TestOperatorAccess>(owner.Services.GetRequiredService<IEffectiveAccessService>());
        permission.AllowControl = false;
        Assert.Equal(WebSocketMessageType.Close, (await browserInput.ReceiveAsync(ack.AsMemory(), ct)).MessageType);
        Assert.Equal("input_revoked", browserInput.CloseStatusDescription);
        await browserInput.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, ct);
        Assert.True(await lifecycle.ResponseStream.MoveNext(ct));
        Assert.Equal(offer.ControllerId, lifecycle.ResponseStream.Current.StopControllerId);

        // Simulate an owner that cannot renew its directory lease. A late
        // inventory heartbeat from that owner must fail rather than revive it.
        await using (var connection = new NpgsqlConnection(database))
        {
            await connection.OpenAsync(ct);
            await using var expire = new NpgsqlCommand("""
                UPDATE "RemoteSupportV3Edges" SET "ExpiresAt" = statement_timestamp()
                WHERE "TenantId" = @tenant AND "AgentId" = @agent
                """, connection);
            expire.Parameters.AddWithValue("tenant", client.TenantId);
            expire.Parameters.AddWithValue("agent", client.AgentId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync(ct));
        }
        await lifecycle.RequestStream.WriteAsync(new() { Inventory = inventory }, ct);
        var leaseFailure = await Assert.ThrowsAsync<RpcException>(() => lifecycle.ResponseStream.MoveNext(ct));
        Assert.Equal(StatusCode.Aborted, leaseFailure.StatusCode);
        using (var drain = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            drain.CancelAfter(TimeSpan.FromSeconds(10));
            await owner.StopAsync(drain.Token);
        }

        using var replacement = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(dataChannel)
            .Connect(cancellationToken: ct);
        await RegisterAsync(replacement, hello, inventory, ct);
        using var replay = media.Connect(cancellationToken: ct);
        await replay.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Route = grant } }, ct);
        var fenced = await Assert.ThrowsAsync<RpcException>(() => replay.ResponseStream.MoveNext(ct));
        Assert.Equal(StatusCode.PermissionDenied, fenced.StatusCode);
        var ready = Assert.IsType<RemoteSupportV3InventoryResponse>(
            await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct));
        Assert.True(ready.Available);
        using (var retiredControl = await http.PostAsync($"{sessionPath}/control-ticket", null, ct))
            Assert.Equal(HttpStatusCode.NotFound, retiredControl.StatusCode);

        // Wait for the old owner's durable view cleanup before reusing the
        // Windows target. The replacement must obtain fresh consent and credit.
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cleanup.CancelAfter(TimeSpan.FromSeconds(8));
        using var check = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while ((await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, cleanup.Token))?.State
               is not ("Failed" or "Ended" or "Expired"))
            Assert.True(await check.WaitForNextTickAsync(cleanup.Token));

        var freshInstance = Guid.NewGuid();
        http.DefaultRequestHeaders.Remove("X-NetRatel-Viewer-Instance");
        http.DefaultRequestHeaders.Add("X-NetRatel-Viewer-Instance", freshInstance.ToString("D"));
        using var reopened = await http.PostAsJsonAsync($"{path}/sessions",
            new RemoteSupportV3OpenRequest(Guid.NewGuid(), 2, ready.Generation, "Verify replacement owner", freshInstance), ct);
        Assert.Equal(HttpStatusCode.Accepted, reopened.StatusCode);
        var fresh = Assert.IsType<RemoteSupportV3SessionView>(await reopened.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct));
        Assert.NotEqual(session.Id, fresh.Id);
        var freshPath = $"{path}/sessions/{fresh.Id:D}";
        using var freshViewer = await ConnectBrowserAsync(http, freshPath, "viewer", ct);
        Assert.True(await replacement.ResponseStream.MoveNext(ct));
        var freshConsent = Assert.IsType<RemoteSupportV3ConsentRequest>(replacement.ResponseStream.Current.Request);
        Assert.Equal(fresh.Id.ToString("D"), freshConsent.SessionId);
        await replacement.RequestStream.WriteAsync(new()
            { Status = new() { SessionId = freshConsent.SessionId, Stage = RemoteSupportV3AgentStage.AllowView } }, ct);
        await replacement.RequestStream.WriteAsync(new()
            { Status = new() { SessionId = freshConsent.SessionId, Stage = RemoteSupportV3AgentStage.Ready } }, ct);
        Assert.True(await replacement.ResponseStream.MoveNext(ct));
        var freshGrant = Assert.IsType<RemoteSupportV3MediaGrant>(replacement.ResponseStream.Current.Media);
        using var freshDataChannel = GrpcChannel.ForAddress($"http://localhost:{replicas[1].GrpcPort}");
        using var freshMedia = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(freshDataChannel)
            .Connect(cancellationToken: ct);
        await freshMedia.RequestStream.WriteAsync(new() { Hello = new() { Presence = hello, Route = freshGrant } }, ct);
        Assert.True(await freshMedia.ResponseStream.MoveNext(ct));
        await WriteSnapshotAsync(freshMedia, freshGrant, 1, TestJpeg, ct);
        var freshFrame = await ReadSnapshotAsync(freshViewer, TestJpeg, ct);
        using (var beforeRender = await http.PostAsync($"{freshPath}/control-ticket", null, ct))
            Assert.Equal(HttpStatusCode.Conflict, beforeRender.StatusCode);
        await AcknowledgeAsync(freshViewer, freshFrame, ct);
        Assert.True(await freshMedia.ResponseStream.MoveNext(ct));
        using var afterRender = await http.PostAsync($"{freshPath}/control-ticket", null, ct);
        Assert.Equal(HttpStatusCode.OK, afterRender.StatusCode);
    }

    private static async Task RegisterAsync(AsyncDuplexStreamingCall<RemoteSupportV3AgentControl, RemoteSupportV3GatewayControl> call,
        RemoteSupportV3Presence hello, RemoteSupportV3WindowsInventory inventory, CancellationToken ct)
    {
        await call.RequestStream.WriteAsync(new() { Hello = hello }, ct);
        await call.RequestStream.WriteAsync(new() { Inventory = inventory }, ct);
        Assert.True(await call.ResponseStream.MoveNext(ct));
        Assert.True(call.ResponseStream.Current.Accepted);
    }

    private static async Task<ClientWebSocket> ConnectBrowserAsync(HttpClient http, string session, string path, CancellationToken ct, string query = "")
    {
        using var response = await http.PostAsync($"{session}/{path}-ticket{query}", null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(await response.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct));
        var browser = new ClientWebSocket();
        try
        {
            browser.Options.SetRequestHeader("Origin", Origin);
            browser.Options.SetRequestHeader("X-Test-Login", OperatorSession);
            await browser.ConnectAsync(new Uri($"ws://localhost:{http.BaseAddress!.Port}{session}/{path}{query}"), ct);
            if (path == "viewer") await AttachAsync(browser, ticket, ct);
            else await browser.SendAsync(WebEncoders.Base64UrlDecode(ticket.Ticket).AsMemory(), WebSocketMessageType.Binary, true, ct);
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    private static ReplicaListener[] CreateReplicaListeners()
    {
        var sockets = Enumerable.Range(0, 9).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        var temporary = Directory.CreateTempSubdirectory("netratel-replica-test-");
        var config = new Dictionary<string, string?> { ["RemoteSupport:ReplicaRelay:Enabled"] = "true" };
        var password = Guid.NewGuid().ToString("N");
        config["RemoteSupport:ReplicaRelay:CertificatePassword"] = password;
        try
        {
            foreach (var socket in sockets) socket.Start();
            var ports = sockets.Select(socket => ((IPEndPoint)socket.LocalEndpoint).Port).ToArray();
            var ids = new Guid[3];
            for (var i = 0; i < ids.Length; i++)
            {
                ids[i] = Guid.NewGuid();
                using var key = ECDsa.Create();
                var request = new CertificateRequest($"CN=fixture-{i}", key, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, critical: true));
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
                File.WriteAllBytes(Path.Combine(temporary.FullName, $"{i}.pfx"), certificate.Export(X509ContentType.Pkcs12, password));
                config[$"RemoteSupport:ReplicaRelay:Peers:{ids[i]:D}:Address"] = $"https://localhost:{ports[3 * i]}";
                config[$"RemoteSupport:ReplicaRelay:Peers:{ids[i]:D}:CertificateSha256"] = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            }
            return ids.Select((id, i) =>
            {
                config["RemoteSupport:ReplicaRelay:Port"] = ports[3 * i].ToString();
                config["RemoteSupport:ReplicaRelay:ReplicaId"] = id.ToString("D");
                config["RemoteSupport:ReplicaRelay:CertificatePath"] = Path.Combine(temporary.FullName, $"{i}.pfx");
                var peers = RemoteSupportV3ReplicaPeers.Read(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
                return new ReplicaListener(Assert.IsType<RemoteSupportV3ReplicaPeers>(peers), ports[3 * i + 1], ports[3 * i + 2]);
            }).ToArray();
        }
        finally
        {
            foreach (var socket in sockets) socket.Stop();
            temporary.Delete(recursive: true);
        }
    }

    private sealed record ReplicaListener(RemoteSupportV3ReplicaPeers Peers, int HttpPort, int GrpcPort);
}
