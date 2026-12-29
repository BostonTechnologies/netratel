using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;

namespace NetRatel.Client.Service.Gateway;

/// <summary>One Client run. Keep only bounded counters across reconnects, never tokens or exceptions.</summary>
internal sealed class GatewayCapabilityDiagnostics(TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Outage> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _affected = new(StringComparer.Ordinal);
    private (int Tenant, Guid Agent)? _identity;
    private (Guid Id, ulong Epoch)? _owner;
    private GatewaySessionDiagnostics? _attempt;
    private string? _first;

    internal void Bind(GatewayPresenceSession session, GatewaySessionDiagnostics attempt)
    {
        lock (_gate)
        {
            if (_identity != (session.TenantId, session.AgentId)) _pending.Clear();
            _identity = (session.TenantId, session.AgentId);
            _owner = (session.ConnectionId, session.ConnectionEpoch);
            _attempt = attempt;
            _first = null;
            _affected.Clear();
        }
    }

    // Record observation order before cancelling children. It does not establish causality.
    internal void ParentStopped(GatewaySessionDiagnostics attempt, Exception failure)
    {
        lock (_gate)
            if (_attempt == attempt) _first ??= $"presence/{Kind(failure)}";
    }

    internal string Summary(GatewaySessionDiagnostics attempt)
    {
        lock (_gate)
        {
            if (_attempt != attempt) return "first=presence, affected=none";
            var affected = _affected.Count == 0 ? "none" : string.Join(",", _affected.Order(StringComparer.Ordinal));
            return $"connectionEpoch={_owner?.Epoch}, first={_first ?? "presence"}, affected={affected}";
        }
    }

    internal void Failed(GatewayPresenceSession session, string name, Exception error, TimeSpan? retry,
        Action<string> log, int? unconfirmed = null)
    {
        var capability = Capability(name);
        var kind = Kind(error);
        var reason = capability == "telemetry" ? AgentGatewayTelemetryPublisher.FailureReason(error) : kind;
        var detail = GatewayFailure.Describe(error);
        string message;
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            var current = Current(session);
            var key = $"{kind}/{reason}";
            if (!current || !_pending.TryGetValue(capability, out var outage))
            {
                outage = new Outage(now);
                if (current) _pending[capability] = outage;
            }
            if (current)
            {
                _first ??= $"{capability}/{kind}";
                _affected.Add(capability);
            }
            outage.Attempts++;
            outage.Unconfirmed += unconfirmed ?? 0;
            if (outage.Key == key && clock.GetElapsedTime(outage.LastReport, now) < TimeSpan.FromSeconds(30))
            {
                outage.Suppressed++;
                outage.TotalSuppressed++;
                return;
            }
            var delay = retry is { } interval ? $"{interval.TotalSeconds:0.###}s" : "none";
            var frames = unconfirmed is null ? "" : $" Unconfirmed frames={unconfirmed}, replayed=0, outageUnconfirmed={outage.Unconfirmed}.";
            message = $"Gateway extension '{capability}' failed without ending presence. reason={reason}, {detail}, " +
                $"{Owner(session)}, attempt={outage.Attempts}, retry={delay}, suppressed={outage.Suppressed}.{frames}";
            outage.Key = key;
            outage.LastReport = now;
            outage.Suppressed = 0;
        }
        log(message);
    }

    // Call only after a validated admission or receipt for this exact owner.
    internal void Recovered(GatewayPresenceSession session, string name, Action<string> log)
    {
        var capability = Capability(name);
        string message;
        lock (_gate)
        {
            if (!Current(session) || !_pending.Remove(capability, out var outage)) return;
            message = $"Gateway capability recovered. capability={capability}, {Owner(session)}, " +
                $"durationSeconds={clock.GetElapsedTime(outage.Start).TotalSeconds:0.###}, attempts={outage.Attempts}, " +
                $"suppressed={outage.TotalSuppressed}, unconfirmed={outage.Unconfirmed}.";
        }
        log(message);
    }

    private bool Current(GatewayPresenceSession session) => _owner is null ||
        (_identity == (session.TenantId, session.AgentId) && _owner == (session.ConnectionId, session.ConnectionEpoch));

    private string Owner(GatewayPresenceSession session)
    {
        var attempt = Current(session) ? _attempt : null;
        return $"serverConnection={session.ConnectionId:D}, connectionEpoch={session.ConnectionEpoch}, " +
            $"correlation={attempt?.CorrelationId.ToString("D") ?? "unknown"}, lastHeartbeatAckAge={attempt?.HeartbeatAge ?? "unknown"}";
    }

    private static string Kind(Exception error) => error switch
    {
        RpcException rpc => $"grpc-{rpc.StatusCode}",
        System.Net.Http.HttpRequestException { StatusCode: { } code } => $"http-{(int)code}",
        _ => error.GetType().Name
    };

    private static string Capability(string name) => name switch
    {
        "telemetry" or "sensors" or "software-inventory" or "control" or "file" or "log" or
            "terminal" or "command" or "job" or "remote-support-v3-view" => name,
        _ => "other"
    };

    private sealed class Outage(long start)
    {
        internal long Start { get; } = start;
        internal string? Key;
        internal long LastReport;
        internal long Attempts;
        internal long Suppressed;
        internal long TotalSuppressed;
        internal long Unconfirmed;
    }
}
