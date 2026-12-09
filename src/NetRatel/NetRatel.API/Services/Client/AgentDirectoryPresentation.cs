using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Clients;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.API.Services.AgentDirectory;

/// <summary>
/// The persistent Agent directory presentation shared by Client reads and Global Search.
/// Presence may enrich this data, but it never owns the directory.
/// </summary>
public sealed record AgentDirectoryPresentation(
    int TenantId,
    Guid AgentId,
    string DisplayName,
    string? HostName,
    string? OperatingSystem,
    string? Architecture,
    bool IsEnabled,
    string TenantName,
    string? ReportedAddress = null,
    IReadOnlyList<string>? Tags = null,
    string? FriendlyName = null)
{
    public static AgentDirectoryPresentation Create(
        int tenantId,
        Guid agentId,
        string? name,
        bool isEnabled,
        string? deviceInfoJson,
        string tenantName,
        IReadOnlyList<string>? tags = null,
        string? friendlyName = null)
    {
        var device = ClientDirectoryIdentity.Parse(deviceInfoJson);
        var shortId = agentId.ToString("N")[..8];
        return new(
            tenantId,
            agentId,
            FirstNonEmpty(friendlyName?.Trim(), name, device.HostName, $"Agent-{shortId}"),
            device.HostName,
            device.OperatingSystem,
            device.Architecture,
            isEnabled,
            tenantName,
            device.PrimaryAddress,
            tags ?? [],
            string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim());
    }

    public bool Matches(string? term) =>
        string.IsNullOrWhiteSpace(term) ||
        Contains(DisplayName, term) ||
        Contains(HostName, term) ||
        Contains(ReportedAddress, term) ||
        Tags?.Any(tag => Contains(tag, term)) == true ||
        Contains(OperatingSystem, term) ||
        Contains(TenantName, term) ||
        AgentId.ToString("D").Contains(term.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(term.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] values) =>
        values.First(value => !string.IsNullOrWhiteSpace(value))!;

}

internal static class AgentDirectorySearch
{
    public static IQueryable<AgentDirectoryRow> Query(
        OrchestratorDbContext db,
        string? term,
        int[]? tenantIds = null)
        => Project(db, MatchingAgents(db, term, tenantIds));

    public static IQueryable<AgentDirectoryRow> Project(OrchestratorDbContext db, IQueryable<Agent> agents)
    {
        var directory = from agent in agents
                        join tenant in db.Tenants.AsNoTracking()
                            on agent.TenantId equals tenant.Id
                        select new { Agent = agent, TenantName = tenant.Name };

        return directory
            .OrderBy(row => row.TenantName)
            .ThenBy(row => row.Agent.Name)
            .ThenBy(row => row.Agent.Id)
            .Select(row => new AgentDirectoryRow(
                row.Agent.TenantId,
                row.Agent.Id,
                row.Agent.Name,
                row.Agent.IsEnabled,
                row.Agent.DeviceInfoJson,
                row.TenantName));
    }

    public static IQueryable<Agent> Restrict(IQueryable<Agent> agents, AuthorizedTenantResources[]? scopes)
    {
        if (scopes is null) return agents;
        agents = Current(agents);
        var tenants = scopes.Where(scope => scope.ResourceIds is null).Select(scope => scope.TenantId).ToArray();
        var permitted = agents.Where(agent => tenants.Contains(agent.TenantId));
        foreach (var scope in scopes.Where(scope => scope.ResourceIds is { Length: > 0 }))
        {
            var tenant = scope.TenantId;
            var ids = scope.ResourceIds!;
            permitted = permitted.Concat(agents.Where(agent => agent.TenantId == tenant && ids.Contains(agent.Id)));
        }
        return permitted;
    }

    public static IQueryable<Agent> Current(IQueryable<Agent> agents) =>
        agents.Where(agent => agent.DeletedAtUtc == null && agent.RevokedAtUtc == null && agent.SupersededAtUtc == null);

    public static IQueryable<Agent> MatchingAgents(OrchestratorDbContext db, string? term, int[]? tenantIds = null)
    {
        var agents = db.Agents.AsNoTracking();
        if (tenantIds is not null)
        {
            agents = agents.Where(agent => tenantIds.Contains(agent.TenantId));
        }
        if (string.IsNullOrWhiteSpace(term))
        {
            return agents;
        }

        var like = Like(term);
        var hasAgentId = Guid.TryParse(term, out var agentId);
        var matchingTenantIds = db.Tenants.AsNoTracking()
            .Where(tenant => EF.Functions.ILike(tenant.Name, like))
            .Select(tenant => tenant.Id);
        return agents.Where(agent =>
            (agent.FriendlyName != null && EF.Functions.ILike(agent.FriendlyName, like)) ||
            (agent.Name != null && EF.Functions.ILike(agent.Name, like)) ||
            agent.Tags.Any(tag => EF.Functions.ILike(tag, like)) ||
            (agent.DeviceInfoJson != null && EF.Functions.ILike(agent.DeviceInfoJson, like)) ||
            matchingTenantIds.Contains(agent.TenantId) ||
            (hasAgentId && agent.Id == agentId));
    }

    private static string Like(string term) =>
        $"%{term.Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
}

internal sealed record AgentDirectoryRow(
    int TenantId,
    Guid AgentId,
    string? Name,
    bool IsEnabled,
    string? DeviceInfoJson,
    string TenantName);
