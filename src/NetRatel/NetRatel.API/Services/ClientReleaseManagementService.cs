using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Models;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;

namespace NetRatel.API.Services;

public sealed record ClientReleaseRuntimeStatus(Guid ReleaseId, string Version, string RuntimeId,
    long Revision, bool Enabled, string Sha256, long SizeBytes, string Channel);

public sealed record ClientReleaseVerification(ClientArtifactSummaryDto Artifact, string ManifestJson);

public sealed class ClientReleaseManagementService(OrchestratorDbContext db, IClientArtifactsService artifacts,
    ClientReleaseImportService imports, ClientUpdateAuthorityService updates, ClientReleaseDeletionService deletion)
{
    public async Task<ClientReleaseRuntimeStatus> RuntimeAsync(Guid id, CancellationToken ct) =>
        await Runtimes().SingleOrDefaultAsync(x => x.ReleaseId == id, ct) ??
        throw new KeyNotFoundException("The runtime release was not found.");

    public async Task<ClientReleaseRuntimeStatus[]> RuntimesAsync(string version, CancellationToken ct)
    {
        RequireVersion(version);
        return await Runtimes().Where(x => x.Version == version).OrderBy(x => x.RuntimeId).ToArrayAsync(ct);
    }

    private IQueryable<ClientReleaseRuntimeStatus> Runtimes() => db.ClientUpdateReleases.AsNoTracking()
        .Select(x => new ClientReleaseRuntimeStatus(x.PublicId, x.Version, x.RuntimeId, x.Revision, x.Enabled,
            x.Sha256, x.SizeBytes, x.Channel));

    public async Task<ClientReleaseVerification[]> VerifyAsync(Guid id, CancellationToken ct) =>
        (await imports.VerifyAsync(id, ct)).Select(x => new ClientReleaseVerification(x.Artifact, x.ManifestJson)).ToArray();

    public async Task<ClientArtifactSummaryDto> ArtifactAsync(ClientReleaseArtifactQuery query, CancellationToken ct)
    {
        RequireVersion(query.Version);
        var package = await artifacts.GetMetadataAsync(query.RuntimeId, query.Version, ct);
        if (package is null || package.Version != query.Version ||
            !string.Equals(package.Rid, query.RuntimeId, StringComparison.OrdinalIgnoreCase) ||
            deletion.ArchiveLength(package) != package.Size)
            throw new KeyNotFoundException("The pinned local archive is unavailable or its size differs from the catalog.");
        return package;
    }

    public async Task<ClientReleaseRuntimeStatus> SetEnabledAsync(Guid id, bool enabled, string? actor, CancellationToken ct,
        long? expectedRevision = null)
    {
        if (enabled)
        {
            var release = await RuntimeAsync(id, ct);
            var download = await artifacts.DownloadRawAsync(release.RuntimeId, release.Version, ct);
            await using var content = download.Content;
            var checksum = Convert.ToHexString(await SHA256.HashDataAsync(content, ct));
            await updates.EnableReleaseAsync(id, checksum, ct, expectedRevision);
        }
        else
        {
            await updates.DisableReleaseAsync(id, actor, ct, expectedRevision);
        }
        return await RuntimeAsync(id, ct);
    }

    public static void RequireVersion(string version)
    {
        if (!ClientReleaseDeletionService.IsCanonicalVersion(version))
            throw new ArgumentException("Use an exact canonical semantic version.");
    }
}
