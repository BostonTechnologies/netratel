namespace NetRatel.Shared.Connectivity;

public sealed record IntegrationExpiryPreset(int Months, DateTimeOffset ExpiresAtUtc);

public sealed record IntegrationExpiryOptions(DateTimeOffset ReferenceUtc, IReadOnlyList<IntegrationExpiryPreset> Presets)
{
    public DateTimeOffset MaximumUtc => ReferenceUtc.AddMonths(12);
}

public static class IntegrationCredentialLifetime
{
    public static DateTimeOffset Reference(DateTimeOffset now) =>
        new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    public static IntegrationExpiryOptions Options(DateTimeOffset now)
    {
        var reference = Reference(now);
        return new(reference, new[] { 1, 3, 6, 12 }.Select(months => new IntegrationExpiryPreset(months, reference.AddMonths(months))).ToArray());
    }

    public static bool Includes(DateTimeOffset expiry, DateTimeOffset now) => expiry > now && expiry <= Reference(now).AddMonths(12);
}
