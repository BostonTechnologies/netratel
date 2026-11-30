namespace NetRatel.API.Services.Jobs;

public sealed record JobScheduleAdmission(ulong JobId, int TenantId, long Revision,
    DateTimeOffset ScheduledAtUtc, DateTimeOffset ClosesAtUtc)
{
    public const string Source = "scheduler:cron";

    internal string OccurrenceKey => FormattableString.Invariant($"cron:{Revision}:{ScheduledAtUtc.UtcTicks}");
}

internal sealed class JobScheduleStaleException() : Exception("This schedule revision is unavailable.");
internal sealed class JobScheduleWindowClosedException() : Exception("The scheduled admission window closed.");
