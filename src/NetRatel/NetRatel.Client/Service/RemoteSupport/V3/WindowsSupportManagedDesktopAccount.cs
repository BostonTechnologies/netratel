using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using NetRatel.Client.Service.Updates;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal static class WindowsSupportManagedDesktopAccount
{
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\NetRatel.Client";
    private const string AccountValue = "ManagedDesktopAccountSid";

    public static SecurityIdentifier? Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceKey);
            return key is not null && IsProtected(key) &&
                key.GetValue(AccountValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string sid
                ? ParseAccountSid(sid) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    public static int Configure(string account)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Console.Error.WriteLine("An elevated Windows administrator must designate the managed desktop account.");
            return 2;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: true);
            if (key is null || !IsProtected(key))
            {
                Console.Error.WriteLine("The installed NetRatel.Client service settings are missing or unprotected.");
                return 2;
            }

            if (account == "--clear")
            {
                key.DeleteValue(AccountValue, throwOnMissingValue: false);
                Console.WriteLine("Managed desktop account designation cleared.");
                return 0;
            }

            var sid = account.StartsWith("S-", StringComparison.OrdinalIgnoreCase)
                ? ParseAccountSid(account)
                : ParseAccountSid(new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value);
            if (sid is null)
            {
                Console.Error.WriteLine("Specify the dedicated Windows account by name or SID.");
                return 2;
            }

            key.SetValue(AccountValue, sid.Value, RegistryValueKind.String);
            Console.WriteLine("Managed desktop account designated. Complete enrollment in Fleet.");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or IdentityNotMappedException)
        {
            Console.Error.WriteLine("The managed desktop account could not be saved in the protected Client settings.");
            return 2;
        }
    }

    private static SecurityIdentifier? ParseAccountSid(string value)
    {
        if (value.Length is 0 or > 184) return null;
        try
        {
            var sid = new SecurityIdentifier(value);
            return sid.IsAccountSid() ? sid : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static bool IsProtected(RegistryKey key)
    {
        var acl = key.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        bool Trusted(string? sid) => ProtectedUpdateState.IsTrustedWindowsSid(sid, null, null);
        if (!Trusted(acl.GetOwner(typeof(SecurityIdentifier))?.Value) ||
            new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null)
            return false;

        const RegistryRights writes = RegistryRights.SetValue | RegistryRights.CreateSubKey | RegistryRights.Delete |
            RegistryRights.ChangePermissions | RegistryRights.TakeOwnership | (RegistryRights)0x50000000;
        foreach (RegistryAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.RegistryRights & writes) != 0 && !Trusted(rule.IdentityReference.Value))
                return false;
        return true;
    }
}
