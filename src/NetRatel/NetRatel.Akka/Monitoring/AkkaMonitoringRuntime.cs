using System.Collections.Immutable;
using Akka.Actor;
using Akka.Hosting;
using NetRatel.Akka.Hosting;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.Akka.Monitoring;

internal sealed class AkkaMonitoringRuntime(IRequiredActor<ClientMonitoringRegion> region, IMonitoringStore store, TimeSpan timeout) : IMonitoringRuntime
{
    private async Task<T> Ask<T>(IMonitoringClientMessage message, CancellationToken ct)
    {
        var budget = ReplyTimeout(message, timeout);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(budget);
        IActorRef actor;
        try
        {
            actor = await region.GetAsync(lookup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lookup.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new AskTimeoutException("Monitoring region did not become ready.");
        }
        ct.ThrowIfCancellationRequested();
        var remaining = budget - System.Diagnostics.Stopwatch.GetElapsedTime(start);
        if (remaining <= TimeSpan.Zero) throw new AskTimeoutException("Monitoring routing budget exhausted.");
        return await actor.Ask<T>(message, remaining, ct).ConfigureAwait(false);
    }

    // Allow the actor to finish one durable operation before an Ask timeout forces
    // a fresh registration. Request cancellation and the shorter teardown deadline still win.
    internal static TimeSpan ReplyTimeout(IMonitoringClientMessage message, TimeSpan configured) =>
        message is BeginMonitoringStream or EndMonitoringStream or RecordMonitoringTelemetry or RecordMonitoringServices
            ? TimeSpan.FromSeconds(Math.Max(configured.TotalSeconds, ClientMonitoringActor.WorkTimeout.TotalSeconds + 3))
            : configured;

    public Task<MonitoringEvidenceFence?> ReserveEvidenceRegistrationAsync(ClientKey client, Guid connectionId, long connectionEpoch,
        Guid registrationId, CancellationToken ct) => store.ReserveEvidenceRegistrationAsync(client, connectionId, connectionEpoch, registrationId, ct);
    public async Task<MonitoringInputResult> BeginEvidenceStreamAsync(MonitoringEvidenceFence fence, CancellationToken ct)
    {
        // A reservation can expire behind an unrelated in-flight evaluation. Commit
        // its exact owner and ordinal at ingress, then wait for the actor's reset.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ClientMonitoringActor.WorkTimeout);
        if (!await store.BeginEvidenceStreamAsync(fence, deadline.Token).ConfigureAwait(false))
            return new(MonitoringInputDisposition.StaleEvidence, 0, 0);
        return await Ask<MonitoringInputResult>(new BeginMonitoringStream(fence) { Committed = true }, ct).ConfigureAwait(false);
    }

    public async Task<MonitoringInputResult> EndEvidenceStreamAsync(MonitoringEvidenceFence fence, CancellationToken ct)
    {
        // Retire the exact registration before waiting for any projection work.
        // A late close must never interrupt continuity of a newer registration.
        if (!await store.EndEvidenceStreamAsync(fence, ct).ConfigureAwait(false))
            return new(MonitoringInputDisposition.StaleEvidence, 0, 0);
        return await Ask<MonitoringInputResult>(new EndMonitoringStream(fence) { Committed = true }, ct).ConfigureAwait(false);
    }
    public Task<MonitoringInputResult> RecordTelemetryAsync(MonitoringTelemetryInput input, CancellationToken ct) => Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(input), ct);
    public Task<MonitoringInputResult> RecordServicesAsync(MonitoringServicesInput input, CancellationToken ct) => Ask<MonitoringInputResult>(new RecordMonitoringServices(input), ct);
    public async Task<ImmutableArray<MonitoringSeriesState>> GetClientAsync(ClientKey client, CancellationToken ct) =>
        (await Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(client), ct).ConfigureAwait(false))
        .AddRange(await store.LoadClientOfflineAsync(client, ct).ConfigureAwait(false));
    public Task<MonitoringSeriesPageDto> ReadTenantAsync(int tenant, int maximumCount, string? cursor, CancellationToken ct) => store.ReadTenantSeriesAsync(tenant, maximumCount, cursor, ct);
    public Task<MonitoringEventPageDto> ReadTenantEventsAsync(int tenant, int maximumCount, string? cursor, CancellationToken ct) => store.ReadTenantEventsAsync(tenant, maximumCount, cursor, ct);
    public Task<MonitoringSeriesPageDto> ReadTenantAsync(MonitoringQueryDto query, string? cursor, CancellationToken ct) => store.ReadTenantSeriesAsync(query, cursor, ct);
    public Task<MonitoringEventPageDto> ReadTenantEventsAsync(MonitoringQueryDto query, string? cursor, CancellationToken ct) => store.ReadTenantEventsAsync(query, cursor, ct);
    public Task<MonitoringSummaryDto> ReadTenantSummaryAsync(int tenant, CancellationToken ct) => store.ReadTenantSummaryAsync(tenant, ct);
    public Task<MonitoringStoreWriteResult> AcknowledgeAsync(MonitoringOperatorCommand command, CancellationToken ct) =>
        command.Series.Sensor is not null || MonitoringOfflinePresentation.IsSeries(command.Series)
            ? store.OperateOccurrenceAsync(command, false, ct) : Ask<MonitoringStoreWriteResult>(new AcknowledgeMonitoringOccurrence(command), ct);
    public Task<MonitoringStoreWriteResult> ClearAsync(MonitoringOperatorCommand command, CancellationToken ct) =>
        command.Series.Sensor is not null || MonitoringOfflinePresentation.IsSeries(command.Series)
            ? store.OperateOccurrenceAsync(command, true, ct) : Ask<MonitoringStoreWriteResult>(new ClearMonitoringOccurrence(command), ct);
    public async Task RefreshAsync(ClientKey client, CancellationToken ct) => _ = await Ask<bool>(new RefreshClientMonitoring(client), ct).ConfigureAwait(false);
}
