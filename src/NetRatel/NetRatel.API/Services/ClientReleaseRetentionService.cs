using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.API.Models;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NuGet.Versioning;

namespace NetRatel.API.Services;

public sealed class ClientReleaseRetentionOptions
{
    public const string Section = "ClientArtifactRetention";
    public int KeepStablePerRuntime { get; set; } = 2;
    public int KeepPrereleasePerRuntime { get; set; } = 2;
    public int MaximumBatchSize { get; set; } = 10;
    public bool ApplyEnabled { get; set; }
}

public sealed record ClientReleaseRetentionEntry(string Version, string[] RuntimeIds, long OwnedBytes,
    string[] Reasons, string? InventoryToken)
{
    public bool Eligible => Reasons.Length == 0;
}

public sealed record ClientReleaseStorageSummary(long ArchiveBytes, long OwnedBytes, long RetainedBytes,
    long ReclaimableBytes, int PackageCount, int CandidateCount, int CatalogMismatchCount);

public sealed record ClientReleaseRetentionPreview(ClientReleaseRetentionOptions Policy, ClientReleaseStorageSummary Storage,
    ClientReleaseRetentionEntry[] Items, string[] CatalogMismatches, int Page, int PageSize, bool HasMore);

public sealed record ClientReleaseRetentionResult(IReadOnlyList<ClientReleaseBatchResult> Items, long ReclaimedBytes);

/// <summary>Version-level retention over the canonical deletion journal. Protection of any runtime retains its version.</summary>
public sealed class ClientReleaseRetentionService(OrchestratorDbContext db, IClientArtifactsService artifacts,
    ClientReleaseDeletionService deletion, IOptionsSnapshot<ClientReleaseRetentionOptions> options)
{
    public async Task<ClientReleaseRetentionPreview> PreviewAsync(ClientReleasePageQuery query, CancellationToken ct)
    {
        ValidateQuery(query);
        var policy = options.Value;
        var packages = await artifacts.InventoryAsync(ct);
        var catalog = await db.ClientUpdateReleases.AsNoTracking().ToListAsync(ct);
        var imports = await db.ClientReleaseImportOperations.AsNoTracking().Select(x => x.Version).ToListAsync(ct);
        var suppressed = await db.ClientReleaseDeletionReceipts.AsNoTracking().Where(x => x.Suppressed)
            .Select(x => x.Version).ToListAsync(ct);
        var localPackages = packages.Where(x => ClientReleaseDeletionService.IsCanonicalVersion(x.Version)).ToArray();
        var archiveLengths = localPackages.ToDictionary(x => (x.Version, x.Rid), deletion.ArchiveLength);
        var verifiedSizes = localPackages.Where(x => archiveLengths[(x.Version, x.Rid)] == x.Size).ToArray();
        var protectedRuntimes = RetainedRuntimes(verifiedSizes, policy);
        var brokenVersions = localPackages.Where(x => archiveLengths[(x.Version, x.Rid)] != x.Size)
            .Select(x => x.Version).ToHashSet(StringComparer.Ordinal);
        var versions = localPackages.Select(x => x.Version).Concat(catalog.Select(x => x.Version)).Concat(imports)
            .Concat(await deletion.StagedVersionsAsync(ct)).Where(ClientReleaseDeletionService.IsCanonicalVersion).Distinct(StringComparer.Ordinal)
            .OrderByDescending(NuGetVersion.Parse);
        var entries = new List<ClientReleaseRetentionEntry>();
        foreach (var version in versions)
        {
            var plan = await deletion.PreviewAsync(version, ct);
            var reasons = plan.Blockers.ToList();
            if (protectedRuntimes.TryGetValue(version, out var kept))
                reasons.Add($"Retained by the per-runtime channel limit: {string.Join(", ", kept)}.");
            if (suppressed.Contains(version))
                reasons.Add("An existing cleanup receipt owns this version. Inspect the receipt to resume cleanup.");
            if (brokenVersions.Contains(version))
                reasons.Add("An archive is unavailable or differs from its recorded size. Verify the local store.");
            if (!verifiedSizes.Any(x => x.Version == version))
                reasons.Add("No committed runtime archive with a matching size. Inspect catalog ownership before deletion.");
            entries.Add(new(version, plan.RuntimeIds, plan.ReclaimableBytes, reasons.ToArray(),
                reasons.Count == 0 ? plan.InventoryToken : null));
        }

        var localFiles = localPackages.ToLookup(x => (x.Version, x.Rid));
        var mismatches = catalog.Where(x => !suppressed.Contains(x.Version) &&
                !localFiles[(x.Version, x.RuntimeId)].Any(package => package.Size == x.SizeBytes &&
                    string.Equals(package.Sha256, x.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    archiveLengths[(package.Version, package.Rid)] == package.Size))
            .Select(x => $"{x.Version}/{x.RuntimeId}")
            .Concat(localPackages.Where(x => archiveLengths[(x.Version, x.Rid)] != x.Size).Select(x => $"{x.Version}/{x.Rid}"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var matching = entries.Where(item =>
            (query.Channel == "all" || NuGetVersion.Parse(item.Version).IsPrerelease == (query.Channel == "prerelease")) &&
            (query.RuntimeId is null || item.RuntimeIds.Contains(query.RuntimeId, StringComparer.Ordinal)) &&
            (query.Search is null || item.Version.Contains(query.Search, StringComparison.OrdinalIgnoreCase)))
            .Skip(query.Page * query.PageSize).Take(query.PageSize + 1).ToArray();
        var totals = new ClientReleaseStorageSummary(
            archiveLengths.Values.Sum(length => Math.Max(0, length)), entries.Sum(x => x.OwnedBytes),
            entries.Where(x => !x.Eligible).Sum(x => x.OwnedBytes), entries.Where(x => x.Eligible).Sum(x => x.OwnedBytes),
            localPackages.Length, entries.Count(x => x.Eligible), mismatches.Length);
        return new(policy, totals, matching.Take(query.PageSize).ToArray(), mismatches.Take(100).ToArray(),
            query.Page, query.PageSize, matching.Length > query.PageSize);
    }

    public async Task<ClientReleaseRetentionResult> ApplyAsync(ClientReleaseRetentionIntent intent, string actor, CancellationToken ct)
    {
        RequireApplyEnabled();
        if (intent.InventoryTokens.Count < 1 || intent.InventoryTokens.Count > options.Value.MaximumBatchSize ||
            intent.InventoryTokens.Values.Any(token => !IsInventoryToken(token)))
            throw new ArgumentException("Supply the inventory token for each eligible version in one bounded retention batch.");
        var results = await deletion.DeleteBatchAsync(intent.InventoryTokens.Keys.ToArray(), actor, false, ct,
            intent.InventoryTokens, EnsureEligibleAsync);
        return new(results, results.Sum(x => x.Receipt?.ReclaimedBytes ?? 0));
    }

    public void RequireApplyEnabled()
    {
        if (!options.Value.ApplyEnabled)
            throw new InvalidOperationException("Instance artifact retention apply is disabled in configuration.");
    }

    private async Task EnsureEligibleAsync(string version, CancellationToken ct)
    {
        var packages = await artifacts.InventoryAsync(ct);
        var withMatchingSizes = packages.Where(package => deletion.ArchiveLength(package) == package.Size).ToArray();
        if (RetainedRuntimes(withMatchingSizes, options.Value).ContainsKey(version) ||
            !withMatchingSizes.Any(x => x.Version == version) ||
            packages.Any(x => x.Version == version && !withMatchingSizes.Contains(x)))
            throw new InvalidOperationException("The current retention policy or inventory retains this version.");
    }

    private static Dictionary<string, string[]> RetainedRuntimes(IEnumerable<ClientArtifactSummaryDto> packages,
        ClientReleaseRetentionOptions policy) =>
        packages.Where(package => ClientReleaseDeletionService.IsCanonicalVersion(package.Version))
            .GroupBy(package => (package.Rid, Prerelease: NuGetVersion.Parse(package.Version).IsPrerelease))
            .SelectMany(group => group.OrderByDescending(package => NuGetVersion.Parse(package.Version))
                .Take(group.Key.Prerelease ? policy.KeepPrereleasePerRuntime : policy.KeepStablePerRuntime))
            .GroupBy(package => package.Version, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(package => package.Rid).Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

    internal static bool IsInventoryToken(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);

    internal static void ValidateQuery(ClientReleasePageQuery query)
    {
        if (query.Page is < 0 or > 100_000 || query.PageSize is not (20 or 50 or 100) ||
            query.Channel is not ("all" or "stable" or "prerelease") || query.Search is { Length: > 256 })
            throw new ArgumentException("Use a valid page, 20/50/100 rows and release channel.");
    }
}
