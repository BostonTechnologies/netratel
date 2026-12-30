using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Shells;
using NetRatel.Client.Service.Terminal;
using NetRatel.Shared.Contracts.Execution;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Shared.Service.Shells;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class UnprivilegedExecutionTests
{
    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Unprivileged_service_keeps_ordinary_jobs_without_offering_saved_accounts()
    {
        var service = Environment.GetEnvironmentVariable("NETRATEL_TEST_SERVICE_UID");
        var target = Environment.GetEnvironmentVariable("NETRATEL_TEST_EXECUTION_USER");
        Assert.SkipUnless(OperatingSystem.IsLinux() && service is not null && target is not null,
            "Run as the non-root service in a disposable Linux account fixture.");
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "netratel-run-as")));
        var ct = TestContext.Current.CancellationToken;
        var runner = new ExternalShellRunner();
        var command = new ExecShellCommandPayload { Command = "id -u", Preferred = ShellExecutor.Bash, TimeoutSeconds = 10 };
        var ordinary = await runner.RunShellCommandAsync(command, ct);
        Assert.True(ordinary.Success);
        Assert.NotEqual("0", service);
        Assert.Equal(service, Assert.Single(ordinary.Output).Trim());

        var profile = new RunAsCredential
        {
            ProfileId = Guid.NewGuid().ToString("D"), Username = target!,
            Mode = RunAsCredential.Types.Mode.UnixPrivilegedLocal
        };
        Assert.True(NativeExecutionAccounts.IsValid(profile));
        Assert.Empty(NativeExecutionAccounts.Capabilities);
        var terminal = new TerminalHostFactory(new());
        Assert.Empty(terminal.ExecutionAccountModes);
        var open = new NetRatel.Client.Service.Terminal.Terminal.TerminalOpenPayload { ShellType = "bash" };
        Assert.Throws<InvalidOperationException>(() => terminal.CreateCandidates(open, profile));

        var observer = new ExternalShellRunner.ExecutionObserver(
            () => throw new Xunit.Sdk.XunitException("A saved-account process was started."),
            (_, _) => throw new Xunit.Sdk.XunitException("A refused launch produced output.")) { Credential = profile };
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunShellCommandAsync(command, ct, observer));
    }
}
