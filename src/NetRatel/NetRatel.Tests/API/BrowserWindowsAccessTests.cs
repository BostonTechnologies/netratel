using System.Text;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class BrowserWindowsAccessTests
{
    [Fact]
    public void Device_exclusions_override_every_source_and_legacy_policy_is_off()
    {
        var client = Guid.NewGuid();
        var group = Guid.NewGuid();
        var policy = new ManagedAccessPolicy { Enabled = true, Groups = [group], Tags = ["office"] };
        Assert.False(ManagedAccessPolicy.Read(null).Allows(client, ["office"], [group]));
        Assert.True(policy.Allows(client, ["Office"], []));
        Assert.True(policy.Allows(client, [], [group]));
        Assert.False(policy.Allows(client, [], []));
        Assert.True((policy with { Include = [client] }).Allows(client, [], []));
        Assert.False((policy with { AllDevices = true, Exclude = [client] }).Allows(client, ["office"], [group]));
    }

    [Fact]
    public async Task Unavailable_windows_metadata_only_blocks_sign_in_and_preserves_caller_cancellation()
    {
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger<WindowsAccess>.Instance;
        var result = await WindowsAccess.PreviewAsync(_ => throw new TimeoutException(), false, log, TestContext.Current.CancellationToken);
        Assert.Equal("windows_readiness_unavailable", result.Blocker);
        Assert.Empty(result.Credentials);
        Assert.False(result.Discover);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsAccess.PreviewAsync(token => Task.FromCanceled<WindowsReadiness>(token), true, log, stop.Token));
    }

    [Fact]
    public void Profile_selection_binds_id_and_mapping_revision_without_fallback()
    {
        var id = Guid.NewGuid();
        var check = new WindowsReadiness(null, [new(id, "Windows lab", 2)]);
        Assert.True(WindowsAccess.Eligible(check, id, 2));
        Assert.True(WindowsAccess.Eligible(check, null, null));
        Assert.False(WindowsAccess.Eligible(check with { RequireSaved = true }, null, null));
        Assert.True(WindowsAccess.Eligible(check with { RequireSaved = true }, id, 2));
        Assert.False(WindowsAccess.Eligible(check, id, null));
        Assert.False(WindowsAccess.Eligible(check, null, 2));
        Assert.False(WindowsAccess.Eligible(check, id, 1));
        Assert.False(WindowsAccess.Eligible(check, Guid.NewGuid(), 2));
    }

    [Fact]
    public async Task Provider_fields_preserve_unicode_and_delimiters_and_reject_oversized_frames()
    {
        var ct = TestContext.Current.CancellationToken;
        var encoded = GuacamoleSession.Encode("connect", "a,;.🌍", "é");
        Assert.Equal("7.connect,5.a,;.🌍,1.é;", encoded);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(encoded + "9999999.x;"));
        using var reader = new StreamReader(stream);
        Assert.Equal(["connect", "a,;.🌍", "é"], await GuacamoleSession.InstructionAsync(reader, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => GuacamoleSession.InstructionAsync(reader, ct));
    }

    [Theory]
    [InlineData(@"EXAMPLE\user", "EXAMPLE", "user")]
    [InlineData("user@lab.example", null, "user@lab.example")]
    [InlineData("user", null, "user")]
    public void Manual_account_formats_are_preserved(string input, string? domain, string account)
    {
        var fields = new GuacamoleSession.Login { Username = input, Password = "fixture" };
        fields.Validate();
        Assert.Equal(domain, fields.Domain);
        Assert.Equal(account, fields.Username);
    }
}

public sealed partial class RemoteSupportV3GatewayTests
{
    [Fact]
    public async Task Browser_windows_leases_reject_replay_other_login_and_cross_tenant_and_stop_immediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 1);
        var actor = new RemoteSupportV3Operator("operator", "login");
        var owner = Guid.NewGuid();
        var request = new RemoteSupportV3OpenRequest(Guid.NewGuid(), 0, 0, "test")
            { AccessMode = RemoteSupportV3AccessMode.ManagedWindowsSignIn };
        await using var db = new OrchestratorDbContext(options);
        var row = await RemoteSupportLifecycleStore.ReserveWindowsAsync(db, client, agent, actor, request,
            DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromMinutes(1), ct);
        Assert.NotNull(row);
        Assert.Null(row.TargetWindowsSessionId);
        var key = new RemoteSupportSessionKey(client.TenantId, client.AgentId, row.Id);
        async Task<RemoteSupportSessionRecord?> Change(RemoteSupportSessionKey target, RemoteSupportV3Operator login,
            Guid lease, string action)
        {
            await using var context = new OrchestratorDbContext(options);
            return await RemoteSupportLifecycleStore.ChangeWindowsAsync(context, target, login, lease, action, ct);
        }
        Assert.Null(await Change(key with { TenantId = TenantId + 1 }, actor, owner, "claim"));
        Assert.Null(await Change(key, actor with { LoginSession = "other" }, owner, "claim"));
        Assert.NotNull(await Change(key, actor, owner, "claim"));
        Assert.Null(await Change(key, actor, owner, "claim"));
        Assert.Null(await Change(key, actor, Guid.NewGuid(), "renew"));
        Assert.NotNull(await Change(key, actor, owner, "connected"));
        Assert.NotNull(await Change(key, actor, owner, "renew"));
        Assert.NotNull(await Change(key, actor, owner, "stopped"));
        Assert.Null(await Change(key, actor, owner, "renew"));
        Assert.Equal(4, await db.RemoteSupportAuditEvents.CountAsync(a => a.RemoteSupportSessionId == row.Id, ct));
    }
}
