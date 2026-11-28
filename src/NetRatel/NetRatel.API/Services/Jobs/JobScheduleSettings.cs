using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services.Jobs;

public sealed class JobScheduleSettings
{
    public const string SectionName = "Jobs:Scheduler";
    public int MinimumIntervalSeconds { get; init; } = 30;
    public int PollIntervalSeconds { get; init; } = 1;
    public int AdmissionGraceSeconds { get; init; } = 10;
    public int LeaseSeconds { get; init; } = 3;
    public int BatchSize { get; init; } = 16;
    public int Parallelism { get; init; } = 4;
    public int RetentionDays { get; init; } = 30;

    internal bool IsValid() =>
        MinimumIntervalSeconds is >= 4 and <= 86400 && PollIntervalSeconds is >= 1 and <= 5 &&
        AdmissionGraceSeconds is >= 3 and <= 60 && AdmissionGraceSeconds > PollIntervalSeconds &&
        AdmissionGraceSeconds < MinimumIntervalSeconds && LeaseSeconds is >= 1 and <= 15 &&
        LeaseSeconds < AdmissionGraceSeconds && BatchSize is >= 1 and <= 64 &&
        Parallelism >= 1 && Parallelism <= Math.Min(BatchSize, 8) && RetentionDays is >= 1 and <= 365;
}

public sealed class JobScheduleClock(OrchestratorDbContext db, TimeProvider clock)
{
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => db.Database.IsNpgsql()
        ? db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct)
        : Task.FromResult(clock.GetUtcNow());
}
