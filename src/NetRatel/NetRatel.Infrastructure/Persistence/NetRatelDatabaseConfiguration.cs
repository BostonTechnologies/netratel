using Microsoft.Extensions.Configuration;
using Npgsql;

namespace NetRatel.Infrastructure.Persistence;

public sealed record NetRatelDatabaseConfiguration(string ConnectionString)
{
    public int PooledListenerSlots { get; init; }
}

/// <summary>Resolves the one durable application datastore selected at startup.</summary>
public static class NetRatelDatabaseConfigurationResolver
{
    public const string ProviderKey = "Database:Provider";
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

        var connectionString = ReadConnectionString(configuration) ?? throw new InvalidOperationException(
                "A database connection string is required. Configure ConnectionStrings:NetRatelDb or ConnectionStrings:Default.");

        try
        {
            var postgres = new NpgsqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(postgres.Host) || string.IsNullOrWhiteSpace(postgres.Database))
                throw new InvalidOperationException("PostgreSQL requires Host and Database in ConnectionStrings:NetRatelDb (or the compatibility Default alias).");

            var budget = configuration.GetSection(NetRatelPostgreSqlConnectionBudget.SectionName);
            if (budget.Exists())
            {
                NetRatelPostgreSqlConnectionBudget.Apply(budget, postgres);
                return new(postgres.ConnectionString) { PooledListenerSlots = NetRatelPostgreSqlConnectionBudget.ListenerSlots };
            }
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("ConnectionStrings:NetRatelDb must be a PostgreSQL connection string with Host and Database; SQLite Data Source values are not accepted.", exception);
        }

        return new(connectionString);
    }

    public static string? ResolveListenerConnectionString(IConfiguration configuration, bool useListenerKeepAlive = false,
        NetRatelDatabaseConfiguration? startupDatabase = null)
    {
        var configured = startupDatabase?.ConnectionString ?? ReadConnectionString(configuration);
        if (string.IsNullOrWhiteSpace(configured)) return null;

        // Exact string identity keeps EF, catalog and activity sockets in the same Npgsql pool.
        if (startupDatabase is { PooledListenerSlots: > 0 }) return configured;
        if (startupDatabase is null && configuration.GetSection(NetRatelPostgreSqlConnectionBudget.SectionName).Exists())
            return Resolve(configuration).ConnectionString;

        return useListenerKeepAlive
            ? new NpgsqlConnectionStringBuilder(configured) { KeepAlive = NetRatelPostgreSqlConnectionBudget.ListenerKeepAlive }.ConnectionString
            : configured;
    }

    private static string? ReadConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("NetRatelDb") ?? configuration.GetConnectionString("Default");
}
