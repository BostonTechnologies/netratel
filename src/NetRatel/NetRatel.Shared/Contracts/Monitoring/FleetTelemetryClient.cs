namespace NetRatel.Shared.Contracts.Monitoring;

public sealed record FleetTelemetryClient(int TenantId, Guid AgentId)
{
    public const int MaximumBatchSize = 100;
}
