using Microsoft.Extensions.Configuration;
using Npgsql;

namespace NetRatel.Infrastructure.Persistence;

internal static class NetRatelPostgreSqlConnectionBudget
{
    internal const string SectionName = "Database:ConnectionBudget";
    internal const int ListenerSlots = 3;
    internal const int UnpooledOwnerSlots = 1;
    internal const int ListenerKeepAlive = 15;
    private const int MinimumOperationSlots = 4;

    internal static void Apply(IConfigurationSection section, NpgsqlConnectionStringBuilder settings)
    {
        var configuredMaximum = section.GetValue<int>("MaxPoolSize");
        var pooled = settings.ShouldSerialize("Maximum Pool Size")
            ? Math.Min(configuredMaximum, settings.MaxPoolSize)
            : configuredMaximum;
        var processes = section.GetValue<int>("MaxSimultaneousApiProcesses");
        var allocated = section.GetValue<int>("AggregateApiSlots");
        var name = section["ReplicaApplicationName"];

        if (pooled < ListenerSlots + MinimumOperationSlots || pooled < settings.MinPoolSize)
            throw new InvalidOperationException("Database:ConnectionBudget:MaxPoolSize must allow seven pooled slots and be at least Minimum Pool Size.");
        if (processes < 1 || allocated < 1 || ((long)pooled + UnpooledOwnerSlots) * processes > allocated)
            throw new InvalidOperationException("Database:ConnectionBudget must fit all simultaneous API processes and their unpooled owner connections within AggregateApiSlots.");
        if (name is not { Length: > 0 and <= 63 } || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
            throw new InvalidOperationException("Database:ConnectionBudget:ReplicaApplicationName must be a distinct nonsecret label of at most 63 ASCII letters, digits, dots, dashes or underscores.");
        if (!settings.Pooling || settings.Multiplexing || settings.Host?.Contains(',') == true)
            throw new InvalidOperationException("Database:ConnectionBudget requires one PostgreSQL host, pooling enabled and multiplexing disabled.");

        settings.MaxPoolSize = pooled;
        settings.ApplicationName = name;
        if (settings.KeepAlive == 0) settings.KeepAlive = ListenerKeepAlive;
    }
}
