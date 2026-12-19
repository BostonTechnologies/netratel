using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Akka.RemoteSupport;

// Session actor owns this ephemeral state. A new owner must invite again.
internal sealed class RemoteSupportVoiceAuthority
{
    private VoiceSession? _call;
    private (Guid Owner, long Epoch) _route;
    private DateTimeOffset _renewBy;

    public bool Apply(RemoteSupportV3Session session, RemoteSupportVoiceChange change, DateTimeOffset now)
    {
        if (session.State != RemoteSupportV3State.Viewing || session.ManagedDesktopEnrollmentId.HasValue ||
            session.Key != change.Session || session.Operator != change.Operator || session.Agent != change.Agent ||
            session.Target != change.Target || change.Generation == Guid.Empty || change.Owner == Guid.Empty ||
            session.ExpiresAtUtc <= now || session.Route is not { } route || route.ExpiresAtUtc <= now ||
            route.Owner != change.Owner || session.RouteEpoch != change.Epoch || route.Epoch != change.Epoch) return false;

        if (_route != (route.Owner, route.Epoch) || now >= _renewBy)
            _call?.Signal(VoiceSignal.Stop, now);
        if (change.Signal is null)
        {
            if (_call?.Generation == change.Generation || _call?.Signal(VoiceSignal.Check, now) == true) return false;
            _route = (route.Owner, route.Epoch);
            _call = new(change.Generation, RemoteSupportV3AccessMode.Attended, now, session.ExpiresAtUtc);
        }
        else if (_call?.Generation != change.Generation || !_call.Signal(change.Signal.Value, now)) return false;
        _renewBy = now.AddSeconds(4);
        return true;
    }
}
