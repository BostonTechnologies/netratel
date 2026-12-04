using Microsoft.Extensions.Configuration;
using Npgsql;

namespace NetRatel.Infrastructure.Persistence;

public sealed record NetRatelDatabaseConfiguration(
    string ConnectionString, int MaxPoolSize, int CheckoutTimeoutSeconds, bool Pooling, long? AllocatedConnections);

/// <summary>Resolves the one durable application datastore selected at startup.</summary>
public static class NetRatelDatabaseConfigurationResolver
{
    public const string ProviderKey = "Database:Provider";
    // One session each for execution activity, client update activity and Netclaw ownership.
    private const int DedicatedConnectionsPerApi = 3;

    public static void ValidateProvider(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var rawProvider = configuration[ProviderKey]?.Trim();
        if (string.IsNullOrWhiteSpace(rawProvider) ||
            string.Equals(rawProvider, "postgres", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawProvider, "postgresql", StringComparison.OrdinalIgnoreCase))
            return;

        throw new InvalidOperationException(string.Equals(rawProvider, "sqlite", StringComparison.OrdinalIgnoreCase)
            ? "SQLite application storage is retired. Preserve the existing installation and configure a PostgreSQL database explicitly; NetRatel will not convert or replace the SQLite data file."
            : $"{ProviderKey} must be PostgreSql. The configured value '{rawProvider}' is unsupported.");
    }

    public static NetRatelDatabaseConfiguration Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        ValidateProvider(configuration);

        var connectionString = configuration.GetConnectionString("NetRatelDb")
            ?? configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException(
                "A database connection string is required. Configure ConnectionStrings:NetRatelDb or ConnectionStrings:Default.");

        try
        {
            var postgres = new NpgsqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(postgres.Host) || string.IsNullOrWhiteSpace(postgres.Database))
                throw new InvalidOperationException("PostgreSQL requires Host and Database in ConnectionStrings:NetRatelDb (or the compatibility Default alias).");

            if (!postgres.ShouldSerialize("Maximum Pool Size"))
            {
                var poolLimit = configuration.GetValue<int?>("Database:MaxPoolSize");
                postgres.MaxPoolSize = poolLimit ?? Math.Max(postgres.MinPoolSize, 20);
            }
            if (!postgres.ShouldSerialize("Timeout"))
                postgres.Timeout = configuration.GetValue("Database:CheckoutTimeoutSeconds", 5);
            if (!postgres.ShouldSerialize("Application Name"))
                postgres.ApplicationName = "netratel.application";
            if (postgres.MaxPoolSize <= 0 || postgres.Timeout <= 0 || postgres.MaxPoolSize < postgres.MinPoolSize)
                throw new InvalidOperationException("PostgreSQL requires a positive pool size at least as large as the minimum and a positive checkout timeout.");

            return new(postgres.ConnectionString, postgres.MaxPoolSize, postgres.Timeout, postgres.Pooling,
                ValidateBudget(configuration, postgres));
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("ConnectionStrings:NetRatelDb must be a PostgreSQL connection string with Host and Database; SQLite Data Source values are not accepted.", exception);
        }

    }

    private static long? ValidateBudget(IConfiguration configuration, NpgsqlConnectionStringBuilder postgres)
    {
        var budget = configuration.GetSection("Database:ConnectionBudget");
        var capacity = budget.GetValue<int?>("MaxConnections");
        if (!capacity.HasValue) return null;

        var replicas = budget.GetValue("ApiReplicas", 1);
        var overlap = budget.GetValue("RollingOverlap", 0);
        var reserved = budget.GetValue("ReservedConnections", 3);
        var other = budget.GetValue("OtherConnections", 0);
        var headroom = budget.GetValue("OperationalHeadroom", 5);
        var setup = budget.GetValue("BootstrapAndMigrationConnections", 3);
        if (replicas < 1 || overlap < 0 || reserved < 0 || other < 0 || headroom < 1 || setup < 1 || !postgres.Pooling)
            throw new InvalidOperationException("Database:ConnectionBudget requires a bounded pool and valid positive capacity reserves and replica counts.");

        var allocated = ((long)replicas + overlap) * ((long)postgres.MaxPoolSize + DedicatedConnectionsPerApi) +
            reserved + other + headroom + setup;
        if (allocated > capacity.Value)
            throw new InvalidOperationException($"Database:ConnectionBudget allocates {allocated} PostgreSQL connections against a limit of {capacity.Value}.");
        return allocated;
    }
}
