using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Authentication;
using Npgsql;

namespace NetRatel.API.Bootstrap;

/// <summary>
/// Reconciles lifecycle evidence before the operational service graph is assembled. It deliberately
/// never migrates, creates a user, or changes a storage provider: those are later phase operations.
/// </summary>
public sealed class BootstrapLifecycleService
{
    private readonly BootstrapStateStore _store;
    private readonly IConfiguration _configuration;
    private readonly Lazy<NetRatelDatabaseConfiguration>? _startupDatabase;

    public BootstrapLifecycleService(BootstrapStateStore store, IConfiguration configuration)
        : this(store, configuration, null)
    {
    }

    internal BootstrapLifecycleService(BootstrapStateStore store, IConfiguration configuration,
        Lazy<NetRatelDatabaseConfiguration>? startupDatabase)
    {
        _store = store;
        _configuration = configuration;
        _startupDatabase = startupDatabase;
    }

    public async Task<BootstrapDescriptor> InitializeAsync(CancellationToken cancellationToken = default)
    {
        NetRatelDatabaseConfigurationResolver.ValidateProvider(_configuration);
        var authenticationMode = AuthenticationModeConfiguration.Resolve(_configuration);
        if (authenticationMode is "Oidc" or "Hybrid")
        {
            OidcApiConfiguration.Resolve(_configuration).ValidateActive();
        }

        var descriptor = await _store.LoadOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var connectionString = _configuration.GetConnectionString("NetRatelDb") ?? _configuration.GetConnectionString("Default");
        if (IsPlaceholder(connectionString))
        {
            if (descriptor.State == BootstrapState.Ready && !descriptor.AdoptedExistingInstallation && authenticationMode != "Oidc")
                return await _store.UpdateAsync(current => current with { State = BootstrapState.RecoveryRequired, RecoveryReason = "configured-storage-missing" },
                    "configured-storage-missing", cancellationToken).ConfigureAwait(false);
            return descriptor;
        }

        var database = _startupDatabase?.Value ?? NetRatelDatabaseConfigurationResolver.Resolve(_configuration);

        if (descriptor.State == BootstrapState.Ready && !descriptor.AdoptedExistingInstallation && authenticationMode != "Oidc")
        {
            try
            {
                if (await HasCompletedInitializationAsync(database, descriptor, requireInitialObjects: false, cancellationToken).ConfigureAwait(false))
                    return descriptor;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
            {
                return await _store.UpdateAsync(current => current with { State = BootstrapState.RecoveryRequired, RecoveryReason = "configured-storage-unavailable" },
                    "ready-storage-unavailable", cancellationToken).ConfigureAwait(false);
            }

            return await _store.UpdateAsync(current => current with { State = BootstrapState.RecoveryRequired, RecoveryReason = "ready-continuity-missing" },
                "ready-continuity-missing", cancellationToken).ConfigureAwait(false);
        }

        if (CanReconcileCompletedInitialization(descriptor))
        {
            try
            {
                // A pending setup still needs its original objects; a previously Ready
                // installation may legitimately have replaced them before storage recovers.
                var requireInitialObjects = descriptor.State == BootstrapState.Configuring ||
                                            descriptor.RecoveryReason == "configuration-lease-expired" ||
                                            descriptor.OperationId is not null;
                if (await HasCompletedInitializationAsync(database, descriptor, requireInitialObjects, cancellationToken).ConfigureAwait(false))
                {
                    return await _store.UpdateAsync(
                        current => current with
                        {
                            State = BootstrapState.Ready,
                            SelectedProvider = "PostgreSQL",
                            ConnectionReference = "ConnectionStrings:NetRatelDb",
                            OperationId = null,
                            OperationLeaseExpiresAtUtc = null,
                            RecoveryReason = null,
                            AdoptedExistingInstallation = false
                        },
                        "initialization-commit-reconciled",
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
            {
                // An unavailable database cannot establish completed initialization evidence.
                // Preserve the restricted bootstrap state and retry reconciliation on startup.
                return descriptor;
            }

            return descriptor;
        }

        if (descriptor.State != BootstrapState.Unconfigured)
        {
            return descriptor;
        }

        LegacyProbeResult probe;
        try
        {
            probe = await ProbeExistingInstallationAsync(database, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return await _store.UpdateAsync(
                current => current with { State = BootstrapState.RecoveryRequired, OperationId = null, OperationLeaseExpiresAtUtc = null, RecoveryReason = "configured-storage-unavailable" },
                "configured-storage-unavailable",
                cancellationToken).ConfigureAwait(false);
        }

        if (probe == LegacyProbeResult.EmptyOrUnknown)
        {
            // A complete deployment-owned OIDC configuration is an explicit request to retain
            // the pre-local-first operational mode. This is not legacy-data adoption: no owner,
            // tenant, or application record is inferred from an empty schema.
            if (authenticationMode == "Oidc")
            {
                return await _store.UpdateAsync(
                    current => current with
                    {
                        State = BootstrapState.Ready,
                        SelectedProvider = "PostgreSQL",
                        ConnectionReference = "ConnectionStrings:NetRatelDb",
                        OperationId = null,
                        OperationLeaseExpiresAtUtc = null,
                        RecoveryReason = null,
                        AdoptedExistingInstallation = false
                    },
                    "configured-oidc-compatible-startup",
                    cancellationToken).ConfigureAwait(false);
            }

            return descriptor;
        }

        if (probe == LegacyProbeResult.RequiresRecovery || authenticationMode == "Local")
        {
            return await _store.UpdateAsync(
                current => current with { State = BootstrapState.RecoveryRequired, OperationId = null, OperationLeaseExpiresAtUtc = null, RecoveryReason = "legacy-continuity-insufficient" },
                "legacy-continuity-insufficient",
                cancellationToken).ConfigureAwait(false);
        }

        return await _store.UpdateAsync(
            current => current with
            {
                State = BootstrapState.Ready,
                SelectedProvider = "PostgreSQL",
                ConnectionReference = "ConnectionStrings:NetRatelDb",
                OperationId = null,
                OperationLeaseExpiresAtUtc = null,
                RecoveryReason = null,
                AdoptedExistingInstallation = true
            },
            "legacy-installation-adopted",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<BootstrapClaimResult> ClaimSetupAsync(string proof, CancellationToken cancellationToken = default)
    {
        var hasConfiguredDatabase = !IsPlaceholder(_configuration.GetConnectionString("NetRatelDb") ?? _configuration.GetConnectionString("Default"));
        if (hasConfiguredDatabase) NetRatelDatabaseConfigurationResolver.Resolve(_configuration);
        var provider = hasConfiguredDatabase ? "PostgreSQL" : null;
        return _store.ClaimSetupAsync(
            proof,
            provider,
            hasConfiguredDatabase ? "ConnectionStrings:NetRatelDb" : null,
            cancellationToken);
    }

    public static BootstrapStatus ToStatus(BootstrapDescriptor descriptor) => new(
        descriptor.State,
        descriptor.State is BootstrapState.Unconfigured or BootstrapState.Configuring,
        descriptor.State == BootstrapState.Ready,
        descriptor.State == BootstrapState.RecoveryRequired,
        descriptor.SelectedProvider,
        descriptor.OperationId);

    private Task<LegacyProbeResult> ProbeExistingInstallationAsync(NetRatelDatabaseConfiguration database, CancellationToken cancellationToken) =>
        ProbePostgreSqlAsync(database.ConnectionString, cancellationToken);

    private static async Task<LegacyProbeResult> ProbePostgreSqlAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema()", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tables.Add(reader.GetString(0));
            }
        }

        return await AssessContinuityAsync(tables, table => HasRowsAsync(connection, table, cancellationToken)).ConfigureAwait(false);
    }

    private static async Task<bool> HasRowsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM \"{table}\")", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    private static async Task<LegacyProbeResult> AssessContinuityAsync(
        ISet<string> tables,
        Func<string, Task<bool>> hasRowsAsync)
    {
        if (!tables.Contains("Tenants") || !await hasRowsAsync("Tenants").ConfigureAwait(false)) return LegacyProbeResult.EmptyOrUnknown;

        foreach (var table in new[] { "Agents", "AgentCredentials", "AgentRefreshTokens", "OidcSigningKeys", "OutboxMessages", "JobRuns", "Requests" }.Where(tables.Contains))
            if (await hasRowsAsync(table).ConfigureAwait(false)) return LegacyProbeResult.Adoptable;

        return LegacyProbeResult.RequiresRecovery;
    }

    private static bool CanReconcileCompletedInitialization(BootstrapDescriptor descriptor) =>
        descriptor.State == BootstrapState.Configuring ||
        (descriptor.State == BootstrapState.RecoveryRequired &&
         descriptor.RecoveryReason is "configuration-lease-expired" or "configured-storage-unavailable" or "ready-continuity-missing" or "configured-storage-missing");

    private static async Task<bool> HasCompletedInitializationAsync(
        NetRatelDatabaseConfiguration database,
        BootstrapDescriptor descriptor,
        bool requireInitialObjects,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var applicationOptions = new DbContextOptionsBuilder<OrchestratorDbContext>();
        var identityOptions = new DbContextOptionsBuilder<NetRatelIdentityDbContext>();
        applicationOptions.UseNpgsql(connection, postgres => postgres.MigrationsAssembly("NetRatel.Migrations"));
        identityOptions.UseNpgsql(connection, postgres => postgres.MigrationsAssembly("NetRatel.Migrations"));

        await using var application = new OrchestratorDbContext(applicationOptions.Options);
        var initialization = await application.BootstrapInitializations.AsNoTracking()
            .SingleOrDefaultAsync(record => record.Id == BootstrapInitializationRecord.SingletonId &&
                                      record.BootstrapInstanceId == descriptor.InstanceId,
                cancellationToken).ConfigureAwait(false);
        if (initialization is null ||
            (descriptor.OperationId is Guid operationId && initialization.OperationId != operationId))
        {
            return false;
        }

        // The committed marker belongs to this instance. Initial account and tenant records
        // can change through supported administration after setup, so they are only evidence
        // while reconciling an unfinished initialization transaction.
        if (!requireInitialObjects)
        {
            return true;
        }

        if (
            !await application.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == initialization.TenantId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await using var identity = new NetRatelIdentityDbContext(identityOptions.Options);
        var administrator = await identity.Users.AsNoTracking()
            .SingleOrDefaultAsync(user => user.Id == initialization.AdministratorUserId &&
                                      user.IsEnabled && user.IsInstanceAdministrator,
                cancellationToken).ConfigureAwait(false);
        if (administrator is null)
        {
            return false;
        }

        return await identity.ApplicationPrincipals.AsNoTracking().AnyAsync(
            principal => principal.Id == administrator.PrincipalId && principal.LocalUserId == administrator.Id,
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Contains("replace-at-deployment", StringComparison.OrdinalIgnoreCase) || value.Contains("REPLACE_ME", StringComparison.OrdinalIgnoreCase);

    private enum LegacyProbeResult
    {
        EmptyOrUnknown,
        Adoptable,
        RequiresRecovery
    }
}
