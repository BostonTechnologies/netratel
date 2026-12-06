using Microsoft.EntityFrameworkCore;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3MetadataRetention(IServiceScopeFactory scopeFactory, TimeProvider clock,
    ILogger<RemoteSupportV3MetadataRetention> logger) : BackgroundService
{
    private const int BatchSize = 250;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var cutoff = clock.GetUtcNow().Subtract(RemoteSupportV3Session.MetadataRetention);
                while (await TrimBatchAsync(db, cutoff, stoppingToken).ConfigureAwait(false) == BatchSize)
                    stoppingToken.ThrowIfCancellationRequested();
            }
            catch (Exception failure) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Remote Support metadata retention failed ({FailureType}).", failure.GetType().Name);
            }
        }
    }

    internal static Task<int> TrimBatchAsync(OrchestratorDbContext db, DateTimeOffset cutoff, CancellationToken ct)
    {
        var expired = db.RemoteSupportSessions.Where(row => row.ContractVersion == RemoteSupportV3Session.ContractVersion &&
            row.TerminalAtUtc < cutoff && row.V3RequestReason != null);
        var batch = expired.OrderBy(row => row.TerminalAtUtc).ThenBy(row => row.Id).Select(row => row.Id).Take(BatchSize);
        return expired.Where(row => batch.Contains(row.Id)).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.V3RequestReason, (string?)null)
            .SetProperty(row => row.V3OperatorLoginSession, (string?)null)
            .SetProperty(row => row.V3LogonFingerprint, (string?)null)
            .SetProperty(row => row.V3AgentConnectionId, (Guid?)null)
            .SetProperty(row => row.V3AgentConnectionEpoch, (long?)null)
            .SetProperty(row => row.V3ManagedDesktopEnrollmentId, (Guid?)null)
            .SetProperty(row => row.TargetWindowsSessionId, (int?)null)
            .SetProperty(row => row.TargetInventorySequence, (decimal?)null), ct);
    }
}
