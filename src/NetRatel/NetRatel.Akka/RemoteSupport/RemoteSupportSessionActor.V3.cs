using Akka.Actor;
using Akka.Cluster.Sharding;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Akka.RemoteSupport;

public sealed class RemoteSupportSessionActor : ReceiveActor, IWithTimers
{
    private static readonly object V3TimerKey = new();
    private readonly CancellationTokenSource _stopping = new();
    private RemoteSupportSessionKey? _session;
    private bool _v3HasReservation;
    private readonly RemoteSupportVoiceAuthority _voice = new();

    public ITimerScheduler Timers { get; set; } = null!;

    internal static Props V3Props(
        IRemoteSupportV3LifecycleStore store, IRemoteSupportV3PolicySource policy,
        TimeSpan operationTimeout, bool clustered) =>
        global::Akka.Actor.Props.Create(() => new RemoteSupportSessionActor(store, policy, operationTimeout, clustered));

    public RemoteSupportSessionActor(IRemoteSupportV3LifecycleStore store, IRemoteSupportV3PolicySource policy,
        TimeSpan operationTimeout, bool clustered)
    {
        Context.SetReceiveTimeout(TimeSpan.FromMinutes(2));
        ReceiveAsync<RemoteSupportWire.IRequest>(async request =>
        {
            var replyTo = Sender;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            deadline.CancelAfter(operationTimeout);
            try
            {
                var message = request.ToDomain();
                var access = await policy.ReadAsync(message.Session.TenantId, message.Session.AgentId, deadline.Token);
                var result = await HandleV3Async(message, store, access, deadline.Token);
                replyTo.Tell(RemoteSupportWire.Reply.From(result));
            }
            catch (Exception exception)
            {
                replyTo.Tell(new Status.Failure(exception));
            }
        });
        ReceiveAsync<V3Deadline>(async message =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            deadline.CancelAfter(operationTimeout);
            var access = await policy.ReadAsync(message.Session.TenantId, message.Session.AgentId, deadline.Token);
            await HandleV3Async(new ExpireRemoteSupportV3(message.Session), store, access, deadline.Token);
        });
        Receive<ReceiveTimeout>(_ =>
        {
            if (_v3HasReservation)
                return;
            if (clustered)
                Context.Parent.Tell(new Passivate(PoisonPill.Instance));
            else
                Context.Stop(Self);
        });
    }

    private async Task<RemoteSupportV3Result> HandleV3Async(
        RemoteSupportV3Envelope message, IRemoteSupportV3LifecycleStore store,
        RemoteSupportV3Policy policy, CancellationToken cancellationToken)
    {
        _session ??= message.Session;
        if (_session != message.Session)
            return new(RemoteSupportV3Disposition.Rejected);

        if (message is OpenRemoteSupportV3ByKey open)
            return await OpenV3Async(open, store, policy, cancellationToken);

        var snapshot = await store.GetAsync(message.Session, cancellationToken);
        if (snapshot is null || message is GetRemoteSupportV3 get && get.Operator != snapshot.Operator)
            return new(RemoteSupportV3Disposition.Missing);

        var now = await store.GetTimeAsync(cancellationToken);
        if (message is ChangeRemoteSupportV3
            { Change: StopRemoteSupportV3 or TerminateRemoteSupportV3 or RemoteSupportV3AgentChange { Action: RemoteSupportV3AgentAction.Stop } } stop &&
            RemoteSupportV3Transitions.Apply(snapshot, stop.Change, now, policy) is { } explicitStop)
        {
            var stopped = await store.CommitAsync(explicitStop, cancellationToken);
            ScheduleV3(stopped.Session ?? snapshot, now);
            return stopped;
        }

        var expiry = RemoteSupportV3Transitions.Expire(snapshot, now, policy);
        if (expiry is not null)
        {
            var expired = await store.CommitAsync(expiry, cancellationToken);
            ScheduleV3(expired.Session ?? snapshot, now);
            if (message is not ChangeRemoteSupportV3)
                return expired;
            if (expiry.AuditEvent is not ("control_expired" or "control_revoked") ||
                expired is not { Disposition: RemoteSupportV3Disposition.Applied, Session: { } updated })
                return new(RemoteSupportV3Disposition.Rejected);
            snapshot = updated;
        }

        ScheduleV3(snapshot, now);
        if (message is not ChangeRemoteSupportV3 update)
            return new(RemoteSupportV3Disposition.Applied, snapshot);

        if (update.Change is RemoteSupportVoiceChange signal)
            return _voice.Apply(snapshot, signal, now)
                ? new(RemoteSupportV3Disposition.Applied, snapshot) : new(RemoteSupportV3Disposition.Rejected);

        var commit = RemoteSupportV3Transitions.Apply(snapshot, update.Change, now, policy);
        if (commit is null)
            return new(RemoteSupportV3Disposition.Rejected);

        var result = await store.CommitAsync(commit, cancellationToken);
        ScheduleV3(result.Session ?? snapshot, now);
        return result;
    }

    private async Task<RemoteSupportV3Result> OpenV3Async(
        OpenRemoteSupportV3ByKey open, IRemoteSupportV3LifecycleStore store, RemoteSupportV3Policy policy,
        CancellationToken cancellationToken)
    {
        var request = open.Request;
        if (!RemoteSupportV3Transitions.IsValid(request) ||
            open.Session.TenantId != request.TenantId || open.Session.AgentId != request.AgentId)
        {
            return new(RemoteSupportV3Disposition.Rejected);
        }

        var now = await store.GetTimeAsync(cancellationToken);
        if (!policy.AllowsOpen(request, now))
            return new(RemoteSupportV3Disposition.Rejected);
        var managed = request.ManagedDesktopEnrollmentId.HasValue;
        var expires = now + policy.Lifetime;
        var readyBy = now + policy.ConsentTimeout;
        if (managed && policy.ManagedDesktop is { } enrollment)
        {
            // The managed authorization ends with the exact enrollment.
            expires = new[] { enrollment.ExpiresAtUtc, now.AddMinutes(5), expires }.Min();
            readyBy = expires < now.AddSeconds(30) ? expires : now.AddSeconds(30);
        }
        var candidate = new RemoteSupportV3Session(open.Session, request.RequestId, request.Operator, request.Agent,
            request.Target, request.Reason, managed ? RemoteSupportV3State.Preparing : RemoteSupportV3State.AwaitingConsent,
            2, now, now, expires, readyBy)
        {
            ManagedDesktopEnrollmentId = request.ManagedDesktopEnrollmentId
        };
        var result = await store.OpenAsync(candidate, cancellationToken);
        if (result is { Disposition: RemoteSupportV3Disposition.Duplicate, Session: { } replay })
        {
            var expiry = RemoteSupportV3Transitions.Expire(replay, now, policy);
            if (expiry is not null)
            {
                var expired = await store.CommitAsync(expiry, cancellationToken);
                result = expired.Session is { } latest
                    ? new(RemoteSupportV3Disposition.Duplicate, latest)
                    : expired;
            }
        }

        if (result.Session is { } session)
            ScheduleV3(session, now);
        return result;
    }

    private void ScheduleV3(RemoteSupportV3Session session, DateTimeOffset now)
    {
        var next = RemoteSupportV3Transitions.NextDeadline(session);
        _v3HasReservation = next.HasValue;
        if (next is not { } deadline)
        {
            Timers.Cancel(V3TimerKey);
            return;
        }

        var delay = deadline - now;
        Timers.StartSingleTimer(V3TimerKey, new V3Deadline(session.Key),
            delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1));
    }

    protected override void PostStop()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        base.PostStop();
    }

    private sealed record V3Deadline(RemoteSupportSessionKey Session) : INotInfluenceReceiveTimeout;
}
