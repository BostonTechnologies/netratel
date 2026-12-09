namespace NetRatel.Shared.Contracts.Jobs;

public sealed record JobRetentionPeriods(int? OutputDays = 30, int? ObservationDays = 14, int? RunDetailDays = 365);
public sealed record JobRetentionPolicy(long Revision, bool Enabled, JobRetentionPeriods Periods, DateTimeOffset? UpdatedAtUtc);
public sealed record SaveJobRetentionPolicy(long ExpectedRevision, bool Enabled, JobRetentionPeriods Periods, string Reason);
public sealed record JobRetentionPreviewRequest(JobRetentionPeriods? Periods = null);
public sealed record JobRetentionCounts(long OutputLogs, long OutputPayloads, long Observations, long RunDetails);
public sealed record JobRetentionPreview(long PolicyRevision, bool Enabled, JobRetentionPeriods Periods,
    DateTimeOffset AsOfUtc, JobRetentionCounts Eligible);
public sealed record JobRetentionStatus(long PolicyRevision, bool Enabled, DateTimeOffset? LastSuccessfulPurgeUtc,
    DateTimeOffset? LastAttemptUtc, JobRetentionCounts LastBatch, string? LastError);
