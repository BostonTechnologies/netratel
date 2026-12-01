using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using NetRatel.Client.Service.Updates;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class WindowsSupportPackage
{
    private const string ExecutableName = "NetRatel.Client.exe";
    private const string ManifestName = "netratel-client-manifest.json";
    private const int MaximumManifestBytes = 16 * 1024;
    private static readonly AssemblyMetadataAttribute[] Metadata =
        typeof(WindowsSupportPackage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();

    [SupportedOSPlatform("windows")]
    public static FileStream? OpenVerified(string? executable, out string readiness)
    {
        readiness = RemoteSupportV3Readiness.MissingHelper;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) return null;

        var version = Metadata.Single(attribute => attribute.Key == "ProductVersion").Value!;
        var source = Metadata.FirstOrDefault(attribute => attribute.Key == "SourceRevisionId")?.Value;
        var directory = Path.GetDirectoryName(executable)!;
        var versions = Path.GetDirectoryName(directory);
        readiness = RemoteSupportV3Readiness.UnsafeInstall;
        if (!Path.IsPathFullyQualified(executable) || executable.Length < 3 || executable[1] != ':' ||
            executable.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetFileName(executable), ExecutableName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(versions), "versions", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(directory), version, StringComparison.Ordinal))
            return null;

        FileStream? image = null;
        try
        {
            var manifestPath = Path.Combine(directory, ManifestName);
            if (!ProtectedUpdateState.IsProtectedFile(executable, protectContainingDirectory: true)) return null;
            readiness = RemoteSupportV3Readiness.IntegrityFailed;
            if (!ProtectedUpdateState.IsProtectedFile(manifestPath)) return null;
            using var manifest = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            image = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (manifest.Length > MaximumManifestBytes || !MatchesManifest(manifest, image, version, source))
                return null;

            readiness = RemoteSupportV3Readiness.Ready;
            var verified = image;
            image = null;
            return verified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            return null;
        }
        finally { image?.Dispose(); }
    }

    [SupportedOSPlatform("windows")]
    internal static bool AllowDesktopExecution(FileStream verifiedImage)
    {
        try
        {
            // Already installed Clients can be upgraded by an older updater. Give the desktop
            // token access to the verified public image only. Keep the rest of the tree private.
            var acl = verifiedImage.GetAccessControl();
            var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            const FileSystemRights access = FileSystemRights.ReadAndExecute;
            if (acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference.Equals(users) && rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & access) == access))
                return true;

            // The verification handle prevents replacement while the read-only grant is applied.
            var image = new FileInfo(verifiedImage.Name);
            acl.AddAccessRule(new FileSystemAccessRule(users, access, AccessControlType.Allow));
            image.SetAccessControl(acl);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    internal static bool MatchesManifest(Stream manifest, Stream executable, string version, string? source)
    {
        using var document = JsonDocument.Parse(manifest);
        var root = document.RootElement;
        return source is { Length: 40 } && source.All(char.IsAsciiHexDigit) &&
            root.ValueKind == JsonValueKind.Object &&
            ReadString(root, "schema") == "netratel.client.manifest.v1" &&
            ReadString(root, "product") == "NetRatel.Client" &&
            ReadString(root, "version") == version &&
            ReadString(root, "runtimeId") == "win-x64" &&
            ReadString(root, "executable") == ExecutableName &&
            ReadString(root, "commitSha") == source &&
            ReadString(root, "executableSha256") is { } hash && RemoteSupportV3Protocol.ValidFingerprint(hash) &&
            string.Equals(hash, Convert.ToHexString(SHA256.HashData(executable)), StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
