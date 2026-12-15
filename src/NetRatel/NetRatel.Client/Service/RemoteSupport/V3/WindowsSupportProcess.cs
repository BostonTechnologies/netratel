using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetRatel.Client.Service.ComputerUse;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportProcess : IDisposable
{
    private readonly SafeFileHandle _job;

    private WindowsSupportProcess(Process process, SafeFileHandle job)
    {
        Process = process;
        _job = job;
    }

    public Process Process { get; }

    public static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier logonSid)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(logonSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, security);
    }

    public static WindowsSupportProcess Launch(string executable, SafeAccessTokenHandle token, string pipeName, bool computerUse = false)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var limits = new ExtendedJobLimits
            {
                Basic = new BasicJobLimits { Flags = 0x2000 } // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedJobLimits>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            var entryPoint = computerUse ? ComputerUseHost.HelperCommand : RemoteSupportV3Host.HelperCommand;
            var command = new StringBuilder($"\"{executable}\" {entryPoint} {pipeName}");
            if (!CreateEnvironmentBlock(out var environment, token, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                // The service and command line use the same console-subsystem image.
                const uint suspendedWithoutConsole = 0x00000004 | 0x00000400 | 0x08000000;
                if (!CreateProcessAsUser(token, executable, command, IntPtr.Zero, IntPtr.Zero, false,
                        suspendedWithoutConsole, environment, Environment.SystemDirectory, ref startup, out var child))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                using var process = new SafeProcessHandle(child.Process, true);
                using var thread = new SafeWaitHandle(child.Thread, true);
                if (!AssignProcessToJobObject(job, process) || ResumeThread(thread) == uint.MaxValue)
                {
                    var error = Marshal.GetLastWin32Error();
                    TerminateProcess(process, 1);
                    throw new Win32Exception(error);
                }
                try { return new(Process.GetProcessById(checked((int)child.ProcessId)), job); }
                catch (ArgumentException exception)
                {
                    throw new IOException("The launched Remote Support helper exited before it could be observed.", exception);
                }
            }
            finally
            {
                DestroyEnvironmentBlock(environment);
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public bool IsExpectedPeer(NamedPipeServerStream pipe, int sessionId) =>
        ComputerUsePipeSecurity.GetVerifiedHelper(pipe) is { } peer &&
        peer.ProcessId == Process.Id && peer.SessionId == sessionId;

    public void Dispose()
    {
        _job.Dispose();
        Process.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        internal long PerProcessTime, PerJobTime;
        internal uint Flags;
        internal UIntPtr MinWorkingSet, MaxWorkingSet;
        internal uint ActiveLimit;
        internal UIntPtr Affinity;
        internal uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedJobLimits
    {
        internal BasicJobLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal uint Size;
        internal string? Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, WidthInCharacters, HeightInCharacters, Fill, Flags;
        internal ushort Show, Reserved2Length;
        internal IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedJobLimits info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token,
        [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInfo process);
}
