using Microsoft.Extensions.Options;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorExecution(SensorSettings settings, SensorTargetPolicyDefinition policy, string? secret)
{
    public SensorSettings Settings { get; } = settings;
    public SensorTargetPolicyDefinition Policy { get; } = policy;
    public string? Secret { get; } = secret;
}

public sealed class SensorExecutor(SensorStore store, SensorAdmission admission, SensorProbeRunner runner,
    IServiceScopeFactory scopes, TimeProvider timeProvider, IOptionsMonitor<SensorRuntimeOptions> options)
{
    public async Task<SensorExecution?> PrepareAsync(SensorPollLease lease, CancellationToken ct)
    {
        if (!await store.IsCurrentAsync(lease, ct).ConfigureAwait(false)) return null;
        var definition = await store.GetAsync(lease.TenantId, lease.SensorId, ct).ConfigureAwait(false);
        var authority = await store.GetAuthorityAsync(lease.TenantId, lease.SensorId, lease.Revision, ct).ConfigureAwait(false);
        if (definition.Revision != lease.Revision || authority is null) return null;
        return await PrepareAsync(lease.TenantId, definition.Settings, authority, ct).ConfigureAwait(false);
    }

    public async Task<SensorExecution> PrepareAsync(int tenantId, SensorSettings settings, SensorAuthority authority,
        CancellationToken ct)
    {
        var principal = SensorAdmission.Principal(authority);
        await admission.RequireExecutionAsync(authority, tenantId, ct).ConfigureAwait(false);
        await admission.RequireClientAsync(tenantId, settings.Source, ct).ConfigureAwait(false);
        var policy = await admission.RequireApprovalAsync(tenantId, settings, ct).ConfigureAwait(false);
        var secret = await admission.ResolveSecretAsync(principal, tenantId, settings, ct).ConfigureAwait(false);
        return new(settings, policy, secret);
    }

    public async Task RunServerAsync(SensorPollLease lease, CancellationToken ct)
    {
        var remaining = lease.DeadlineUtc - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return;
        using var deadline = new CancellationTokenSource(remaining, timeProvider);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = lifetime.Token;
        SensorProbeResult result;
        try
        {
            var prepared = await PrepareAsync(lease, token).ConfigureAwait(false);
            if (prepared is null) return;
            var governingOptions = options.CurrentValue;
            var policy = admission.AddressScope(prepared.Policy.Approval);
            Task<bool> Current(CancellationToken currentToken) =>
                IsCurrentAsync(lease, prepared, governingOptions, currentToken);
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
            var invalidated = WatchAsync(Current, watch, lifetime);
            try
            {
                result = await runner.RunAsync(prepared.Settings, prepared.Policy.Approval, policy, prepared.Secret,
                    Current, token).ConfigureAwait(false);
            }
            finally
            {
                await watch.CancelAsync().ConfigureAwait(false);
                await invalidated.ConfigureAwait(false);
            }
            if (!await Current(token).ConfigureAwait(false)) result = SensorProbeRunner.Unknown(SensorFailure.PolicyDenied);
        }
        catch (UnauthorizedAccessException) { result = SensorProbeRunner.Unknown(SensorFailure.PolicyDenied); }
        catch (SecretProviderException) { result = SensorProbeRunner.Unknown(SensorFailure.CredentialUnavailable); }
        catch (SensorStoreException error) when (error.Failure == SensorStoreFailure.NotFound) { return; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || deadline.IsCancellationRequested) { return; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            result = SensorProbeRunner.Unknown(SensorFailure.PolicyDenied);
        }
        if (await store.CompleteAsync(lease, result, timeProvider.GetUtcNow(), ct).ConfigureAwait(false))
            SensorTelemetry.Completed(result.Outcome, lease.Source.Kind);
    }

    public async Task<SensorProbeResult> TestServerAsync(int tenantId, SensorSettings settings, SensorAuthority authority, CancellationToken ct)
    {
        try
        {
            var prepared = await PrepareAsync(tenantId, settings, authority, ct).ConfigureAwait(false);
            var governing = options.CurrentValue;
            return await runner.RunAsync(settings, prepared.Policy.Approval, admission.AddressScope(prepared.Policy.Approval), prepared.Secret,
                async token => ReferenceEquals(governing, options.CurrentValue) &&
                    await ApprovalIsCurrentAsync(tenantId, prepared, authority, token).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException) { return SensorProbeRunner.Unknown(SensorFailure.PolicyDenied); }
        catch (SecretProviderException) { return SensorProbeRunner.Unknown(SensorFailure.CredentialUnavailable); }
    }

    private async Task<bool> IsCurrentAsync(SensorPollLease lease, SensorExecution prepared,
        SensorRuntimeOptions governingOptions, CancellationToken ct)
    {
        if (!ReferenceEquals(governingOptions, options.CurrentValue)) return false;
        await using var scope = scopes.CreateAsyncScope();
        var currentStore = scope.ServiceProvider.GetRequiredService<SensorStore>();
        if (!await currentStore.IsCurrentAsync(lease, ct).ConfigureAwait(false)) return false;
        var authority = await currentStore.GetAuthorityAsync(lease.TenantId, lease.SensorId, lease.Revision, ct).ConfigureAwait(false);
        if (authority is null) return false;
        return await ApprovalIsCurrentAsync(lease.TenantId, prepared, authority, ct, scope.ServiceProvider.GetRequiredService<SensorAdmission>())
            .ConfigureAwait(false);
    }

    private async Task<bool> ApprovalIsCurrentAsync(int tenantId, SensorExecution prepared, SensorAuthority authority,
        CancellationToken ct, SensorAdmission? currentAdmission = null)
    {
        currentAdmission ??= admission;
        try
        {
            var principal = SensorAdmission.Principal(authority);
            await currentAdmission.RequireExecutionAsync(authority, tenantId, ct).ConfigureAwait(false);
            if (prepared.Settings.Target is HttpSensorTarget { Authentication: not null })
                await currentAdmission.RequireAsync(principal, tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
            var approval = await currentAdmission.RequireApprovalAsync(tenantId, prepared.Settings, ct).ConfigureAwait(false);
            return approval.PolicyId == prepared.Policy.PolicyId && approval.Revision == prepared.Policy.Revision;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private async Task WatchAsync(Func<CancellationToken, Task<bool>> current, CancellationTokenSource watch, CancellationTokenSource work)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(watch.Token).ConfigureAwait(false))
            {
                if (await current(watch.Token).ConfigureAwait(false)) continue;
                await work.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { return; }
        catch
        {
            await work.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }
}
