using System.Text.Json;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NuGet.Versioning;

namespace NetRatel.API.Services.AgentDirectory;

/// <summary>Version reported by an authenticated gateway owner with a committed presence observation.</summary>
internal sealed record ClientVersionEvidence(string? Version, DateTimeOffset? ObservedAtUtc, bool Online)
{
    public string State => Version is null ? "unknown" : Online ? "online" : "last_known";

    public static ClientVersionEvidence Read(ClientConnectionOwnerRecord? owner, DateTimeOffset now)
    {
        if (owner?.AcceptanceGuardAtUtc is null || owner.LastReceivedAtUtc is null)
            return new(null, null, false);

        return new(ParseVersion(owner.MetadataJson), owner.LastReceivedAtUtc,
            owner.Active && owner.PresenceExpiresAtUtc > now && owner.AuthenticationExpiresAtUtc > now);
    }

    public static string? ParseVersion(string? metadata)
    {
        if (metadata is null) return null;
        try
        {
            var reported = JsonSerializer.Deserialize<PresenceMetadata>(metadata)?.AgentVersion;
            return NuGetVersion.TryParse(reported, out var version) ? version.ToNormalizedString() : null;
        }
        catch (JsonException) { return null; } // No usable version evidence.
    }
}
