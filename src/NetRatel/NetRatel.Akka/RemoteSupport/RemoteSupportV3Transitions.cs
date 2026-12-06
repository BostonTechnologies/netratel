using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Akka.RemoteSupport;

internal static class RemoteSupportV3Transitions
{
    public static bool IsValid(OpenRemoteSupportV3 request) =>
        request.TenantId > 0 && request.AgentId != Guid.Empty && request.RequestId != Guid.Empty &&
        request.Operator is { } actor && IsIdentifier(actor.Subject) && IsIdentifier(actor.LoginSession) &&
        request.Agent is { ConnectionEpoch: > 0 } agent && agent.ConnectionId != Guid.Empty &&
        request.Target is { WindowsSessionId: > 0, InventoryGeneration: > 0, LogonFingerprint.Length: 64 } target &&
        target.LogonFingerprint.All(char.IsAsciiHexDigit) &&
        request.Reason is { Length: > 0 and <= RemoteSupportV3Session.MaxReasonLength } &&
        !string.IsNullOrWhiteSpace(request.Reason) && !request.Reason.Any(char.IsControl);

    public static RemoteSupportV3Commit? Apply(
        RemoteSupportV3Session session, RemoteSupportV3Change change, DateTimeOffset now, RemoteSupportV3Policy policy)
    {
        if (ViewDeadline(session) is not { } deadline ||
            session.Key != change.Session || change.RequestId == Guid.Empty)
            return null;

        var commit = change switch
        {
            StopRemoteSupportV3 stop when stop.Operator == session.Operator =>
                Commit(session, End(session, RemoteSupportV3State.Ended,
                    stop.ReasonCode is "viewer_disconnected" or "operator_unauthorized" ? stop.ReasonCode : "operator_stop"), now,
                    stop.RequestId, "ended", "operator", stop.Operator.Subject),
            TerminateRemoteSupportV3 terminate when IsIdentifier(terminate.AdministratorId) =>
                Commit(session, End(session, RemoteSupportV3State.Ended, "administrator_stop"), now,
                    terminate.RequestId, "ended", "administrator", terminate.AdministratorId),
            RemoteSupportV3AgentChange { Action: RemoteSupportV3AgentAction.Stop } agent =>
                ApplyAgent(session, agent, now, policy),
            _ when now >= deadline || !policy.AllowsViewFor(session.ManagedDesktopEnrollmentId, session.Target, now) => null,
            RemoteSupportV3AgentChange agent => ApplyAgent(session, agent, now, policy),
            RemoteSupportV3RelayChange relay => ApplyRelay(session, relay, now, policy),
            RemoteSupportV3ControlChange control => ApplyControl(session, control, now, policy),
            _ => null
        };

        return commit is not null && !commit.After.IsTerminal
            ? commit with { ApplyBeforeUtc = Earlier(commit.ApplyBeforeUtc ?? deadline, deadline) }
            : commit;
    }

    public static DateTimeOffset? NextDeadline(RemoteSupportV3Session session) =>
        ViewDeadline(session) is { } view && session.Controller is { } controller
            ? Earlier(view, controller.ExpiresAtUtc)
            : ViewDeadline(session);

    private static DateTimeOffset? ViewDeadline(RemoteSupportV3Session session)
    {
        if (session.IsTerminal)
            return null;

        var deadline = session.State switch
        {
            RemoteSupportV3State.AwaitingConsent => session.ConsentDeadlineUtc,
            RemoteSupportV3State.Preparing => session.ConsentDeadlineUtc + RemoteSupportV3Session.PreparationAllowance,
            _ => session.Route?.ExpiresAtUtc
        };
        var absolute = session.ReconnectDeadlineUtc is { } reconnect
            ? Earlier(reconnect, session.ExpiresAtUtc) : session.ExpiresAtUtc;
        return deadline is { } value ? Earlier(value, absolute) : absolute;
    }

    public static RemoteSupportV3Commit? Expire(
        RemoteSupportV3Session session, DateTimeOffset now, RemoteSupportV3Policy policy)
    {
        if (ViewDeadline(session) is not { } deadline)
            return null;

        if (!policy.AllowsViewFor(session.ManagedDesktopEnrollmentId, session.Target, now))
            return Commit(session, End(session, RemoteSupportV3State.Ended, "feature_disabled"), now,
                Guid.NewGuid(), "ended", "system", "remote-support-v3");
        if (now < deadline)
        {
            return session.Controller is { } controller &&
                (controller.ExpiresAtUtc <= now || !policy.AllowsControlFor(session, now))
                ? Commit(session, session with { Controller = null }, now, Guid.NewGuid(),
                    policy.AllowsControlFor(session, now) ? "control_expired" : "control_revoked", "system", "remote-support-v3")
                : null;
        }

        var (next, audit) = session.State switch
        {
            _ when now >= session.ExpiresAtUtc => (End(session, RemoteSupportV3State.Expired, "session_expired"), "expired"),
            RemoteSupportV3State.AwaitingConsent when now >= session.ConsentDeadlineUtc =>
                (End(session, RemoteSupportV3State.Expired, "consent_timeout"), "expired"),
            _ when session.ReconnectDeadlineUtc <= now =>
                (End(session, RemoteSupportV3State.Expired, "reconnect_timeout"), "expired"),
            RemoteSupportV3State.Preparing => (End(session, RemoteSupportV3State.Failed, "preparation_timeout"), "failed"),
            _ when now >= deadline + policy.ReconnectGrace =>
                (End(session, RemoteSupportV3State.Expired, "reconnect_timeout"), "expired"),
            _ => (Suspend(session, deadline, policy, "owner_lease_expired"), "suspended")
        };

        return Commit(session, next, now, Guid.NewGuid(), audit, "system", "remote-support-v3");
    }

    private static RemoteSupportV3Commit? ApplyAgent(
        RemoteSupportV3Session session, RemoteSupportV3AgentChange change, DateTimeOffset now, RemoteSupportV3Policy policy)
    {
        if (change.Target != session.Target || change.Agent is not { ConnectionEpoch: > 0 } agent ||
            agent.ConnectionId == Guid.Empty)
            return null;

        var (next, audit) = (session.State, change.Action) switch
        {
            (RemoteSupportV3State.Suspended, RemoteSupportV3AgentAction.Reconnect)
                when agent == session.Agent ||
                    (!session.ManagedDesktopEnrollmentId.HasValue && agent.ConnectionEpoch > session.Agent.ConnectionEpoch) =>
                (session with
                {
                    State = RemoteSupportV3State.AwaitingFirstFrame, Agent = agent,
                    ReconnectDeadlineUtc = null, FailureCode = null
                }, "reconnecting"),
            _ when agent != session.Agent => (null, null),
            (RemoteSupportV3State.AwaitingConsent, RemoteSupportV3AgentAction.AllowView) =>
                (session with { State = RemoteSupportV3State.Preparing }, "view_consent_granted"),
            (RemoteSupportV3State.AwaitingConsent, RemoteSupportV3AgentAction.DenyView) =>
                (End(session, RemoteSupportV3State.Denied, "local_denial"), "view_consent_denied"),
            (RemoteSupportV3State.Preparing, RemoteSupportV3AgentAction.Ready) when !session.ManagedDesktopEnrollmentId.HasValue =>
                (session with { State = RemoteSupportV3State.AwaitingFirstFrame }, "target_ready"),
            (RemoteSupportV3State.Preparing, RemoteSupportV3AgentAction.ManagedReady) when session.ManagedDesktopEnrollmentId.HasValue =>
                (session with { State = RemoteSupportV3State.AwaitingFirstFrame }, "managed_desktop_ready"),
            (RemoteSupportV3State.AwaitingFirstFrame or RemoteSupportV3State.Viewing, RemoteSupportV3AgentAction.Suspend) =>
                (Suspend(session, now, policy, "target_suspended"), "suspended"),
            (_, RemoteSupportV3AgentAction.Stop) => (End(session, RemoteSupportV3State.Ended, "local_stop"), "ended"),
            (_, RemoteSupportV3AgentAction.Fail) =>
                (End(session, RemoteSupportV3State.Failed, change.FailureCode is "target_unavailable" or "capture_failed" or
                    "control_gateway_disconnected" or "windows_desktop_unavailable" or "windows_logon_changed"
                    ? change.FailureCode : "target_failed"), "failed"),
            _ => (null, null)
        };

        return next is null ? null : Commit(session, next, now, change.RequestId, audit, "agent", session.Key.AgentId.ToString("D"));
    }

    private static RemoteSupportV3Commit? ApplyRelay(
        RemoteSupportV3Session session, RemoteSupportV3RelayChange change, DateTimeOffset now, RemoteSupportV3Policy policy)
    {
        if (change.Owner == Guid.Empty || change.Epoch != session.RouteEpoch)
            return null;

        var deadline = Earlier(now + policy.RouteLease, session.ExpiresAtUtc);
        if (change.Epoch == 0 && session.Route is null &&
            session.State is RemoteSupportV3State.AwaitingConsent or RemoteSupportV3State.Preparing or RemoteSupportV3State.AwaitingFirstFrame)
        {
            if (change.Action == RemoteSupportV3RelayAction.DetachBeforeRoute)
            {
                var detached = session with { ReconnectDeadlineUtc = Earlier(now + policy.ReconnectGrace, session.ExpiresAtUtc) };
                return Commit(session, detached, now, change.RequestId, "viewer_detached", "relay", change.Owner.ToString("D"));
            }
            if (change.Action == RemoteSupportV3RelayAction.ResumeBeforeRoute && session.ReconnectDeadlineUtc.HasValue)
                return Commit(session, session with { ReconnectDeadlineUtc = null }, now, change.RequestId,
                    "viewer_reattached", "relay", change.Owner.ToString("D"));
        }

        if (change.Action == RemoteSupportV3RelayAction.Acquire && session.Route is null &&
            (session.State == RemoteSupportV3State.AwaitingFirstFrame || session is
                { State: RemoteSupportV3State.Suspended, FailureCode: "route_disconnected" or "owner_lease_expired" }))
        {
            var epoch = checked(session.RouteEpoch + 1);
            var next = session with
            {
                RouteEpoch = epoch, Route = new(change.Owner, epoch, deadline), State = RemoteSupportV3State.AwaitingFirstFrame,
                ReconnectDeadlineUtc = null, FailureCode = null
            };
            return Commit(session, next, now, change.RequestId, "route_acquired", "relay", change.Owner.ToString("D"));
        }

        if (session.Route is not { } route || route.Owner != change.Owner || route.ExpiresAtUtc <= now)
            return null;

        var (updated, audit) = change.Action switch
        {
            RemoteSupportV3RelayAction.Renew => (session with { Route = route with { ExpiresAtUtc = deadline } }, null),
            RemoteSupportV3RelayAction.FirstRender when session.State == RemoteSupportV3State.AwaitingFirstFrame =>
                (session with { State = RemoteSupportV3State.Viewing }, "first_render"),
            RemoteSupportV3RelayAction.Disconnect => (Suspend(session, now, policy, "route_disconnected"), "suspended"),
            _ => (null, null)
        };

        return updated is null ? null : Commit(session, updated, now, change.RequestId, audit, "relay", change.Owner.ToString("D"));
    }

    private static RemoteSupportV3Commit? ApplyControl(RemoteSupportV3Session session,
        RemoteSupportV3ControlChange change, DateTimeOffset now, RemoteSupportV3Policy policy)
    {
        if (session.State != RemoteSupportV3State.Viewing || session.Route is not { } route ||
            route.Owner != change.Owner || route.Epoch != change.Epoch)
            return null;

        var controller = session.Controller;
        if (change is ReleaseRemoteSupportV3Control release && controller?.Id == release.ControllerId)
            return Commit(session, session with { Controller = null }, now, release.RequestId,
                "control_released", "relay", route.Owner.ToString("D"));

        if (!policy.AllowsControlFor(session, now))
            return null;

        return change switch
        {
            RequestRemoteSupportV3Control request when request.Operator == session.Operator && controller is null =>
                Commit(session, session with { Controller = new(request.RequestId, false,
                    Earlier(now + RemoteSupportV3ControlProtocol.ConsentTimeout, session.ExpiresAtUtc)) },
                    now, request.RequestId, "control_requested", "operator", request.Operator.Subject),
            DecideRemoteSupportV3Control decision
                when controller is { Granted: false } pending && pending.Id == decision.ControllerId &&
                    pending.ExpiresAtUtc > now && session.Agent == decision.Agent && session.Target == decision.Target =>
                Commit(session, session with
                {
                    Controller = decision.Allowed
                        ? pending with { Granted = true, ExpiresAtUtc = Earlier(now + RemoteSupportV3ControlProtocol.LeaseLifetime, session.ExpiresAtUtc) }
                        : null
                }, now, decision.RequestId, decision.Allowed ? "control_granted" : "control_denied",
                    "agent", session.Key.AgentId.ToString("D")) with { ApplyBeforeUtc = pending.ExpiresAtUtc },
            _ => null
        };
    }

    private static RemoteSupportV3Commit Commit(
        RemoteSupportV3Session before, RemoteSupportV3Session after, DateTimeOffset now,
        Guid requestId, string? audit, string actorKind, string actorId) =>
        new(before, after with { Revision = checked(before.Revision + 1), UpdatedAtUtc = now }, requestId, audit, actorKind, actorId);

    private static RemoteSupportV3Session End(RemoteSupportV3Session session, RemoteSupportV3State state, string reason) =>
        session with { State = state, Route = null, ReconnectDeadlineUtc = null, FailureCode = reason, Controller = null };

    private static RemoteSupportV3Session Suspend(
        RemoteSupportV3Session session, DateTimeOffset since, RemoteSupportV3Policy policy, string reason) =>
        session with
        {
            State = RemoteSupportV3State.Suspended, Route = null, FailureCode = reason, Controller = null,
            ReconnectDeadlineUtc = Earlier(since + policy.ReconnectGrace, session.ExpiresAtUtc)
        };

    private static DateTimeOffset Earlier(DateTimeOffset first, DateTimeOffset second) => first <= second ? first : second;

    private static bool IsIdentifier(string value) =>
        value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}
