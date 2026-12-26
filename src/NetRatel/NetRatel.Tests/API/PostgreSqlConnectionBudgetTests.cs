using Microsoft.Extensions.Configuration;
using NetRatel.Infrastructure.Persistence;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class PostgreSqlConnectionBudgetTests
{
    private const string Original = "Host=example.invalid;Database=fixture;Username=fixture;Password=\"test;quoted=value\";Search Path=fixture;Timeout=9;SSL Mode=Require;Connection Idle Lifetime=85";

    [Fact]
    public void OptInSharesTheExactPoolIdentityWhilePreservingStorageOptions()
    {
        var config = Configure();
        config["ConnectionStrings:Default"] = Original;
        config["ConnectionStrings:NetRatelDb"] = null;
        var database = NetRatelDatabaseConfigurationResolver.Resolve(config);
        var pooled = new NpgsqlConnectionStringBuilder(database.ConnectionString);

        Assert.Equal(database.ConnectionString, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config));
        Assert.Equal(database.ConnectionString, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config, useListenerKeepAlive: true));
        Assert.Equal(3, database.PooledListenerSlots);
        Assert.Equal(15, pooled.MaxPoolSize);
        Assert.Equal(15, pooled.KeepAlive);
        Assert.Equal("test-api-a", pooled.ApplicationName);
        pooled.Remove("Maximum Pool Size");
        pooled.Remove("Keepalive");
        pooled.Remove("Application Name");
        Assert.True(pooled.EquivalentTo(new NpgsqlConnectionStringBuilder(Original)));
    }

    [Fact]
    public void UnconfiguredBudgetPreservesLegacyApplicationAndListenerStrings()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:NetRatelDb"] = Original
        }).Build();
        Assert.Equal(Original, NetRatelDatabaseConfigurationResolver.Resolve(config).ConnectionString);
        Assert.Equal(0, NetRatelDatabaseConfigurationResolver.Resolve(config).PooledListenerSlots);
        Assert.Equal(Original, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config));
        var broker = NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config, useListenerKeepAlive: true);
        Assert.Equal(new NpgsqlConnectionStringBuilder(Original) { KeepAlive = 15 }.ConnectionString, broker);
    }

    [Fact]
    public void OptInDoesNotWidenAnExplicitLowerLimitOrChangePositiveKeepAlive()
    {
        var config = Configure();
        config["ConnectionStrings:NetRatelDb"] = Original + ";Maximum Pool Size=12;Keepalive=31";
        config["Database:ConnectionBudget:AggregateApiSlots"] = "39";

        var database = NetRatelDatabaseConfigurationResolver.Resolve(config);
        var pooled = new NpgsqlConnectionStringBuilder(database.ConnectionString);

        Assert.Equal(12, pooled.MaxPoolSize);
        Assert.Equal(31, pooled.KeepAlive);
        Assert.Equal(database.ConnectionString, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config, useListenerKeepAlive: true));
    }

    [Fact]
    public void AReloadDoesNotCreateAnotherPoolForListenersAfterBootstrap()
    {
        var config = Configure();
        var startup = NetRatelDatabaseConfigurationResolver.Resolve(config);
        config["Database:ConnectionBudget:ReplicaApplicationName"] = "reloaded-api";
        config["ConnectionStrings:NetRatelDb"] = Original + ";CommandTimeout=5";

        Assert.NotEqual(startup.ConnectionString, NetRatelDatabaseConfigurationResolver.Resolve(config).ConnectionString);
        Assert.Equal(startup.ConnectionString, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config, startupDatabase: startup));
        Assert.Equal(startup.ConnectionString, NetRatelDatabaseConfigurationResolver.ResolveListenerConnectionString(config, useListenerKeepAlive: true, startupDatabase: startup));
    }

    [Theory]
    [InlineData("AggregateApiSlots", "47", "unpooled owner connections")]
    [InlineData("MaxSimultaneousApiProcesses", "4", "unpooled owner connections")]
    [InlineData("MaxPoolSize", "6", "seven pooled slots")]
    [InlineData("ReplicaApplicationName", "spaces invalidate this", "distinct nonsecret label")]
    public void StartupRejectsAnInvalidConnectionBudget(string key, string value, string expected)
    {
        var config = Configure();
        config[$"Database:ConnectionBudget:{key}"] = value;
        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => NetRatelDatabaseConfigurationResolver.Resolve(config)).Message);
    }

    [Theory]
    [InlineData(";Minimum Pool Size=16", "Minimum Pool Size")]
    [InlineData(";Pooling=false", "pooling enabled")]
    [InlineData(";Multiplexing=true", "multiplexing disabled")]
    [InlineData(";Host=one.invalid,two.invalid", "one PostgreSQL host")]
    public void StartupRejectsIncompatibleProviderSettings(string option, string expected)
    {
        var config = Configure();
        config["ConnectionStrings:NetRatelDb"] = Original + option;
        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => NetRatelDatabaseConfigurationResolver.Resolve(config)).Message);
    }

    private static IConfigurationRoot Configure() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:NetRatelDb"] = Original,
        ["Database:ConnectionBudget:MaxPoolSize"] = "15",
        ["Database:ConnectionBudget:MaxSimultaneousApiProcesses"] = "3",
        ["Database:ConnectionBudget:AggregateApiSlots"] = "48",
        ["Database:ConnectionBudget:ReplicaApplicationName"] = "test-api-a"
    }).Build();
}
