using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportTarget
{
    private const int TokenLogonSid = 28;
    private const int InsufficientBuffer = 122;
    private readonly byte[] _instanceNonce = RandomNumberGenerator.GetBytes(32);

    public IReadOnlyList<RemoteSupportV3WindowsTarget> Enumerate(SecurityIdentifier? managedDesktopAccount = null)
    {
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var result = new List<RemoteSupportV3WindowsTarget>();
            var size = Marshal.SizeOf<SessionInfo>();
            for (var index = 0; index < count && result.Count < RemoteSupportV3Protocol.MaximumTargets; index++)
            {
                var session = Marshal.PtrToStructure<SessionInfo>(IntPtr.Add(buffer, index * size));
                if (session.Id <= 0 || session.State != 0) continue;

                using var token = OpenActiveToken(session.Id);
                var logon = token is null ? null : ReadLogon(token);
                if (logon is null) continue;

                var user = QueryText(session.Id, 5);
                var domain = QueryText(session.Id, 7);
                var label = !string.IsNullOrWhiteSpace(domain) ? $@"{domain}\{user}" : user;
                var managed = managedDesktopAccount?.Equals(logon.UserSid) == true;
                result.Add(new()
                {
                    SessionId = session.Id,
                    Label = RemoteSupportV3Protocol.ValidText(label, RemoteSupportV3Protocol.MaximumLabelLength)
                        ? label! : $"Windows session {session.Id}",
                    LogonFingerprint = Fingerprint(session.Id, logon),
                    ManagedDesktopEligible = managed,
                    ManagedDesktopAccountFingerprint = managed
                        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logon.UserSid.Value))) : string.Empty
                });
            }

            result.Sort((left, right) => left.SessionId.CompareTo(right.SessionId));
            return result;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    public SafeAccessTokenHandle? OpenMatchingToken(RemoteSupportV3WindowsTarget target, out SecurityIdentifier? logonSid) =>
        OpenMatchingToken(target, out logonSid, out _);

    public SafeAccessTokenHandle? OpenMatchingToken(RemoteSupportV3WindowsTarget target,
        out SecurityIdentifier? logonSid, out bool logonChanged, SecurityIdentifier? requiredAccount = null)
    {
        logonSid = null;
        logonChanged = false;
        var token = OpenActiveToken(target.SessionId);
        if (token is null) return null;

        var logon = ReadLogon(token);
        if (logon is not null && (requiredAccount is null || requiredAccount.Equals(logon.UserSid)) &&
            string.Equals(Fingerprint(target.SessionId, logon), target.LogonFingerprint, StringComparison.Ordinal))
        {
            logonSid = logon.LogonSid;
            return token;
        }

        logonChanged = logon is not null;
        token.Dispose();
        return null;
    }

    // A failed token query alone can also indicate lock, UAC or an RDP transition.
    // Require either a different logon fingerprint or absence from a complete WTS inventory.
    internal bool HasLogonEnded(RemoteSupportV3WindowsTarget target)
    {
        using var token = OpenMatchingToken(target, out _, out var changed);
        if (changed || token is not null) return changed;
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count)) return false;
        try
        {
            var size = Marshal.SizeOf<SessionInfo>();
            for (var i = 0; i < count; i++)
                if (Marshal.PtrToStructure<SessionInfo>(IntPtr.Add(buffer, i * size)).Id == target.SessionId)
                    return false;
            return count > 0;
        }
        finally { WTSFreeMemory(buffer); }
    }

    private string Fingerprint(int sessionId, LogonIdentity logon) =>
        Convert.ToHexString(HMACSHA256.HashData(_instanceNonce,
            Encoding.UTF8.GetBytes($"{sessionId}:{logon.UserSid.Value}:{logon.LogonSid.Value}")));

    internal static LogonIdentity? ReadLogon(SafeAccessTokenHandle token)
    {
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        if (identity.IsSystem || identity.User is not { } user) return null;

        return QueryLogonSid(token) is { } sid ? new(user, sid) : null;
    }

    private static SecurityIdentifier? QueryLogonSid(SafeAccessTokenHandle token)
    {
        // WindowsIdentity.Groups excludes SE_GROUP_LOGON_ID entries.
        var headerSize = Marshal.SizeOf<TokenLogonGroup>();
        if (GetTokenInformation(token, TokenLogonSid, IntPtr.Zero, 0, out var required) ||
            Marshal.GetLastWin32Error() != InsufficientBuffer || required < headerSize || required > 1024)
            return null;

        var buffer = Marshal.AllocHGlobal(required);
        try
        {
            if (!GetTokenInformation(token, TokenLogonSid, buffer, required, out var written) || written < headerSize)
                return null;

            var group = Marshal.PtrToStructure<TokenLogonGroup>(buffer);
            if (group.GroupCount != 1 || group.Sid == IntPtr.Zero) return null;

            var sid = new SecurityIdentifier(group.Sid);
            return sid.Value.StartsWith("S-1-5-5-", StringComparison.Ordinal) ? sid : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static SafeAccessTokenHandle? OpenActiveToken(int sessionId)
    {
        // WTSConnectState is authoritative for selection. The user helper separately
        // verifies the current input desktop, since a connected session can be locked.
        if (sessionId <= 0 || !WTSQuerySessionInformation(IntPtr.Zero, sessionId, 8, out var buffer, out var bytes))
            return null;
        try
        {
            return bytes >= sizeof(int) && Marshal.ReadInt32(buffer) == 0 &&
                WTSQueryUserToken(sessionId, out var token) ? token : null;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static string? QueryText(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytes))
            return null;
        try
        {
            return bytes > 0 && bytes <= 1024 ? Marshal.PtrToStringUni(buffer)?.Trim() : null;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    internal sealed record LogonIdentity(SecurityIdentifier UserSid, SecurityIdentifier LogonSid);

    // TOKEN_GROUPS with space for one SID_AND_ATTRIBUTES entry.
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenLogonGroup
    {
        internal uint GroupCount;
        internal IntPtr Sid;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        internal int Id;
        internal IntPtr Name;
        internal int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr value, out int bytes);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(int sessionId, out SafeAccessTokenHandle token);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pointer);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        IntPtr buffer, int bufferLength, out int returnLength);
}
