using NetRatel.Client.Service.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetRatel.Client.Service.RemoteDesktop;

internal static class RemoteDesktopUserHelperConstants
{
    public const string PipeName = "netratel-remote-desktop-user-helper";
    public const string FullPipePath = @"\\.\pipe\netratel-remote-desktop-user-helper";
    public const string TaskName = "NetRatel.RemoteDesktop.UserHelper";
    public const string RunValueName = "NetRatel.RemoteDesktop.UserHelper";
    private const string RegistrationCommand = "--register-remote-desktop-helper-task";
    private const string LegacyServiceOverride = "NETRATEL_REMOTE_DESKTOP_POC_ENABLED=";

    internal static string[] WithoutLegacyServiceOverride(string[] values) =>
        values.Where(value => !value.StartsWith(LegacyServiceOverride, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static readonly string[] RetiredCommands =
    [
        RegistrationCommand,
        "--remote-desktop-user-helper",
        "--remote-desktop-helper",
        "--remote-desktop-diagnostics",
        "--remote-support-console-helper",
        "--remote-support-session-inventory",
        "--remote-support-helper-fix",
        "--remote-support-firewall-fix",
        "--remote-support-enable-software-sas",
        "--sas-self-test"
    ];
}

[SupportedOSPlatform("windows")]
internal sealed class RemoteDesktopUserHelperTask
{
    private const string ClientServiceKey = @"SYSTEM\CurrentControlSet\Services\NetRatel.Client";
    private const uint ErrorFileNotFound = 0x80070002;
    private const uint SchedulerUnknownObject = 0x8004130F;
    private readonly string _commandLauncherPath;
    private readonly string _hiddenLauncherPath;

    private RemoteDesktopUserHelperTask()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
        {
            programData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NetRatel");
        }

        var launcherDirectory = Path.Combine(programData, "NetRatel", "remote-desktop");
        _commandLauncherPath = Path.Combine(launcherDirectory, "netratel-remote-desktop-user-helper.cmd");
        _hiddenLauncherPath = Path.Combine(launcherDirectory, "netratel-remote-desktop-user-helper.vbs");
    }

    /// <summary>
    /// Idempotent migration from the pre-release desktop POC. Only its exact task,
    /// Run value, launchers, command-line-identified helpers and owned firewall rules are retired.
    /// Never stop the NetRatel.Client Windows service or other agent processes.
    /// </summary>
    public static async Task RetireLegacyPocAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        var helper = new RemoteDesktopUserHelperTask();
        try { RetireLegacyServiceOverride(); }
        catch (Exception error)
        {
            LogManager.WriteLog($"[RemoteDesktop] Unable to retire the POC service override ({error.GetType().Name}).");
        }
        try { UnregisterLegacyTask(); }
        catch (Exception ex) { LogManager.WriteLog($"[RemoteDesktop] Unable to retire POC task: {ex.Message}"); }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue(RemoteDesktopUserHelperConstants.RunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { LogManager.WriteLog($"[RemoteDesktop] Unable to retire POC Run value: {ex.Message}"); }

        foreach (var launcher in new[] { helper._commandLauncherPath, helper._hiddenLauncherPath })
        {
            try { File.Delete(launcher); }
            catch (Exception ex) { LogManager.WriteLog($"[RemoteDesktop] Unable to retire POC launcher: {ex.Message}"); }
        }

        // A previous release's helper executable can remain resident after an update.
        // Query the command line and installation path before terminating a process;
        // executable names alone would also match the live service and terminal host.
        try
        {
            var startInfo = BuildLegacyHelperCleanupStartInfo();
            var result = await BoundedProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(15),
                "retire obsolete remote desktop POC helpers", ct).ConfigureAwait(false);
            if (result.ExitCode != 0)
                LogManager.WriteLog($"[RemoteDesktop] POC helper cleanup returned exit={result.ExitCode}: {TrimForLog(result.Error)}");
            else
                LogManager.WriteLog($"[RemoteDesktop] Legacy POC retirement complete: {TrimForLog(result.Output)}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { LogManager.WriteLog($"[RemoteDesktop] POC helper process cleanup unavailable: {ex.Message}"); }
    }

    private static void RetireLegacyServiceOverride()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ClientServiceKey, writable: true);
        if (key?.GetValue("Environment") is not string[] values) return;
        var retained = RemoteDesktopUserHelperConstants.WithoutLegacyServiceOverride(values);
        if (retained.Length == values.Length) return;
        if (retained.Length == 0) key.DeleteValue("Environment", throwOnMissingValue: false);
        else key.SetValue("Environment", retained, RegistryValueKind.MultiString);
        LogManager.WriteLog("[RemoteDesktop] Retired the obsolete POC override from the Client service environment.");
    }

    private static void UnregisterLegacyTask()
    {
        object? serviceObject = null;
        object? folderObject = null;
        object? taskObject = null;
        object? instancesObject = null;
        try
        {
            var serviceType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("Task Scheduler COM service is unavailable.");
            serviceObject = Activator.CreateInstance(serviceType)
                ?? throw new InvalidOperationException("Unable to create Task Scheduler COM service.");
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            try { taskObject = folder.GetTask(RemoteDesktopUserHelperConstants.TaskName); }
            catch (COMException ex) when (unchecked((uint)ex.HResult) is ErrorFileNotFound or SchedulerUnknownObject) { return; }

            dynamic task = taskObject!;
            instancesObject = task.GetInstances(0);
            dynamic instances = instancesObject;
            for (var index = 1; index <= (int)instances.Count; index++)
            {
                object? instanceObject = null;
                try
                {
                    instanceObject = instances.Item(index);
                    dynamic instance = instanceObject;
                    instance.Stop();
                }
                finally { ReleaseComObject(instanceObject); }
            }

            folder.DeleteTask(RemoteDesktopUserHelperConstants.TaskName, 0);
        }
        finally
        {
            ReleaseComObject(instancesObject);
            ReleaseComObject(taskObject);
            ReleaseComObject(folderObject);
            ReleaseComObject(serviceObject);
        }
    }

    internal static ProcessStartInfo BuildLegacyHelperCleanupStartInfo()
    {
        // System.Management is deliberately not required by the installer: Windows
        // PowerShell's built-in CIM provider identifies only the obsolete helper mode.
        const string script = """
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:ProgramFiles 'NetRatel\Client\versions\'
$helpers = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'NetRatel.Client.exe'" |
    Where-Object {
        $_.ExecutablePath -and
        $_.ExecutablePath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and
        $_.CommandLine -match '(?i)(?:^|\s)--(?:remote-desktop-user-helper|remote-desktop-helper|remote-support-console-helper)(?:\s|$)'
    })
foreach ($helper in $helpers) { Stop-Process -Id $helper.ProcessId -Force -ErrorAction Stop }
$retiredRules = 0
$names = @('NetRatel Client Remote Support (WebRTC UDP)', 'NetRatel Client Remote Support (WebRTC TCP)')
foreach ($rule in (Get-NetFirewallRule -PolicyStore PersistentStore -Direction Inbound -Action Allow |
    Where-Object { $_.DisplayName -in $names })) {
    $program = ($rule | Get-NetFirewallApplicationFilter).Program
    if (!$program) { continue }
    $expanded = [Environment]::ExpandEnvironmentVariables($program)
    if (![System.IO.Path]::IsPathRooted($expanded)) { continue }
    $fullPath = [System.IO.Path]::GetFullPath($expanded)
    if ($fullPath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and
        [System.IO.Path]::GetFileName($fullPath) -ieq 'NetRatel.Client.exe') {
        $rule | Remove-NetFirewallRule
        $retiredRules++
    }
}
Write-Output ('stopped=' + $helpers.Count + ' firewallRulesRemoved=' + $retiredRules)
""";
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return startInfo;
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.ReleaseComObject(value);
        }
    }

    private static string TrimForLog(string value)
    {
        value = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return value.Length <= 300 ? value : value[..300];
    }
}
