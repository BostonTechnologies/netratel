using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Services;

internal sealed record SoftwareInventoryWorkHint(int TenantId, Guid AgentId);

public sealed class SoftwareInventoryWorkNotifications(OrchestratorDbContext db)
{
    internal const string ChannelName = "netratel_software_inventory_work";
    private static readonly Meter Meter = new("NetRatel.SoftwareInventory");
    private static readonly Counter<long> Hints = Meter.CreateCounter<long>("netratel.inventory.work_hints");

    public async Task NotifyAsync(int tenant, Guid agent, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var payload = JsonSerializer.Serialize(new SoftwareInventoryWorkHint(tenant, agent));
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_notify({ChannelName}, {payload})", wait.Token);
            Record("published");
        }
        catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException ||
            DatabaseExceptionClassifier.ClassifyRequestFailure(exception).HasValue)
        {
            // The committed refresh survives a missed hint and is discovered by scheduled work polling.
            Record("publish_failed");
        }
    }

    internal static void Record(string outcome) => Hints.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
