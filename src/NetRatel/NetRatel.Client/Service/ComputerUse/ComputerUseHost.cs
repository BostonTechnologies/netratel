using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.ComputerUse;

internal sealed record ComputerUseBinding(
    Func<ComputerUseCommand, CancellationToken, Task<ComputerUseResult>>? Execute,
    Func<CancellationToken, Task>? Revoke,
    string? Unavailable = null)
{
    internal void Advertise(AgentControlHello hello)
    {
        if (Execute is not null && Revoke is not null && Unavailable is null)
        {
            hello.Capabilities.Add(ComputerUseContract.Capability);
            hello.Capabilities.Add(ComputerUseContract.LogonCapability);
        }
        else if (Unavailable is not null) hello.Capabilities.Add(Unavailable);
    }
}

internal static partial class ComputerUseHost
{
    internal const string HelperCommand = "--computer-use-helper-v2";

    internal static ComputerUseBinding Bind(IConfiguration configuration, bool serviceMode, int tenantId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
            return new(null, null, ComputerUseContract.Unsupported);
        try
        {
            var settings = configuration.GetSection("ComputerUse").Get<ComputerUseOptions>();
            if (!serviceMode || settings is not { Enabled: true })
                return new(null, null, ComputerUseContract.Disabled);
            return BindInstalled(settings, tenantId);
        }
        catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or
            UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            ComputerUseDiagnostics.Record("computer_use_startup_refused", error);
            return new(null, null, ComputerUseContract.HelperUnavailable);
        }
    }
}
