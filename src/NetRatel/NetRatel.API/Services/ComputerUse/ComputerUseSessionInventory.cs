using Microsoft.Extensions.Caching.Memory;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.API.Services.ComputerUse;

public sealed record ComputerUseInventoryScope(ClientKey Client, Guid ConnectionId, ulong ConnectionEpoch,
    Guid RegistrationId, ComputerUseOwner Owner);

public interface IComputerUseSessionInventory
{
    DateTimeOffset RecordLogons(ComputerUseInventoryScope scope, IReadOnlyList<ComputerUseLogon> logons);
    void RecordWindows(ComputerUseInventoryScope scope, ComputerUseTarget target, string provider, IReadOnlyList<ComputerUseWindow> windows);
    string? Check(ComputerUseInventoryScope scope, ComputerUseTarget target, string provider, bool activeLease);
}

/// <summary>
/// Receipts prove this principal discovered these IDs on this gateway registration.
/// Execution still requires a fresh OS token match and local approval on the Client.
/// Store no titles, desktop content or raw account names in this bounded cache.
/// </summary>
public sealed class ComputerUseSessionInventory(TimeProvider time) : IComputerUseSessionInventory, IDisposable
{
    private static readonly TimeSpan Selection = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaximumLease = TimeSpan.FromMinutes(5);
    private readonly MemoryCache _receipts = new(new MemoryCacheOptions { SizeLimit = 4096 });

    public DateTimeOffset RecordLogons(ComputerUseInventoryScope scope, IReadOnlyList<ComputerUseLogon> logons)
    {
        var until = time.GetUtcNow() + Selection;
        foreach (var logon in logons)
            _receipts.Set((scope, logon.LogonReference), new LogonReceipt(until, logon.WindowsSessionId), Options(Selection + MaximumLease));
        return until;
    }

    public void RecordWindows(ComputerUseInventoryScope scope, ComputerUseTarget target, string provider, IReadOnlyList<ComputerUseWindow> windows)
    {
        var ids = windows.Select(item => (item.ProcessId, item.WindowId)).ToHashSet();
        _receipts.Set((scope, target.LogonReference, provider), new WindowReceipt(time.GetUtcNow() + Selection, ids), Options(Selection));
    }

    public string? Check(ComputerUseInventoryScope scope, ComputerUseTarget target, string provider, bool activeLease)
    {
        if (!target.IsExactLogon || scope.RegistrationId == Guid.Empty)
            return "computer_use_discovery_required";
        if (!_receipts.TryGetValue((scope, target.LogonReference), out LogonReceipt? logon) || logon is null ||
            time.GetUtcNow() >= (activeLease ? logon.Until + MaximumLease : logon.Until))
            return "computer_use_inventory_stale";
        if (logon.WindowsSessionId != target.WindowsSessionId) return "computer_use_session_unavailable";

        // Once approved the immutable lease binds its window, even if a later
        // inventory expires or another list call returns different windows.
        if (!activeLease && target.IsWindowTarget &&
            (!_receipts.TryGetValue((scope, target.LogonReference, provider), out WindowReceipt? receipt) ||
             receipt is null || time.GetUtcNow() >= receipt.Until ||
             !receipt.Ids.Contains((target.ProcessId!.Value, target.WindowId!))))
            return "computer_use_window_discovery_required";
        return null;
    }

    private static MemoryCacheEntryOptions Options(TimeSpan lifetime) =>
        new() { AbsoluteExpirationRelativeToNow = lifetime, Size = 1 };

    private sealed record LogonReceipt(DateTimeOffset Until, int WindowsSessionId);
    private sealed record WindowReceipt(DateTimeOffset Until, HashSet<(int ProcessId, string WindowId)> Ids);
    public void Dispose() => _receipts.Dispose();
}
