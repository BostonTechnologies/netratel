using System;

namespace NetRatel.Client.Service.ComputerUse;

/// <summary>
/// Process-local exclusion only. Every human and automation request retains its
/// own independent authority. Human desktop attachment preempts automation.
/// </summary>
internal sealed class DesktopPriority
{
    internal static DesktopPriority Installed { get; } = new();
    private readonly object _gate = new();
    private Action? _stop;
    private int _manual;

    internal IDisposable? TryBeginAutomation(Action stop)
    {
        lock (_gate)
        {
            if (_manual != 0 || _stop is not null) return null;
            _stop = stop;
            return new Reservation(() =>
            {
                lock (_gate) if (ReferenceEquals(_stop, stop)) _stop = null;
            });
        }
    }

    internal IDisposable BeginManual()
    {
        Action? stop;
        lock (_gate)
        {
            _manual++;
            stop = _stop;
        }
        var reservation = new Reservation(() => { lock (_gate) _manual--; });
        try
        {
            stop?.Invoke();
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private sealed class Reservation(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => System.Threading.Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
