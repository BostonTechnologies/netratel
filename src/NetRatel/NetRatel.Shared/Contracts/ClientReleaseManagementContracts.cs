namespace NetRatel.Shared.Contracts;

public sealed record ClientReleasePageQuery(int Page = 0, int PageSize = 20, string? Search = null,
    string Channel = "all", string? RuntimeId = null);
public sealed record ClientReleaseUpstreamQuery(string Channel = "all", int Page = 0, bool Refresh = false);
public sealed record ClientReleaseVersionQuery(string Version);
public sealed record ClientReleaseArtifactQuery(string Version, string RuntimeId);
public sealed record ClientReleaseImportIntent(long ReleaseId, string Version);
public sealed record ClientReleaseImportQuery(Guid ImportId);
public sealed record ClientReleaseApproveIntent(Guid ImportId, DateTimeOffset ExpectedUpdatedAtUtc, bool ConfirmPrerelease = false);
public sealed record ClientReleaseRuntimeIntent(Guid ReleaseId, long ExpectedRevision);
public sealed record ClientReleaseDeleteIntent(string Version, string InventoryToken);
public sealed record ClientReleaseRetentionIntent(Dictionary<string, string> InventoryTokens);
