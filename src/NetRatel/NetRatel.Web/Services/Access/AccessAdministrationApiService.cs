using System.Net.Http.Json;

namespace NetRatel.Web.Services.Access;

public interface IAccessAdministrationApiService
{
    Task<IReadOnlyList<AccessTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AccessRoleDto>> GetRolesAsync(int? tenantId, CancellationToken cancellationToken = default);
    Task<EffectiveAccessSummaryDto> GetSelfAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LocalUserAccessDto>> GetUsersAsync(int? tenantId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ExternalPrincipalAccessDto>> GetExternalPrincipalsAsync(int? tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ExternalPrincipalAccessDto>>([]);
    Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default);
    Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default);
    Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default);
}

public sealed class AccessAdministrationApiService(IHttpClientFactory clients) : IAccessAdministrationApiService
{
    private HttpClient Client => clients.CreateClient("OrchestratorApi");

    public async Task<IReadOnlyList<AccessTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<AccessTenantDto>>("/api/v2/access/tenants", cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<IReadOnlyList<AccessRoleDto>> GetRolesAsync(int? tenantId, CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<AccessRoleDto>>($"/api/v2/access/roles{Query(tenantId)}", cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<EffectiveAccessSummaryDto> GetSelfAsync(CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<EffectiveAccessSummaryDto>("/api/v2/access/self", cancellationToken).ConfigureAwait(false)
        ?? new(null, false, []);

    public async Task<IReadOnlyList<LocalUserAccessDto>> GetUsersAsync(int? tenantId, CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<LocalUserAccessDto>>($"/api/v2/access/users{Query(tenantId)}", cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<IReadOnlyList<ExternalPrincipalAccessDto>> GetExternalPrincipalsAsync(int? tenantId, CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<ExternalPrincipalAccessDto>>($"/api/v2/access/external-principals{Query(tenantId)}", cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default)
    {
        var response = await Client.PostAsJsonAsync("/api/v2/local-auth/users", new { displayName, email }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LocalAccountActivationDto>(cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException("The local-account activation handoff was missing from the response.");
    }

    public async Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<RoleAssignmentDto>>($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments{Query(tenantId)}", cancellationToken).ConfigureAwait(false) ?? [];

    public async Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default)
    {
        var response = await Client.PutAsJsonAsync($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments", new { roleId, tenantId }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default)
    {
        var response = await Client.DeleteAsync($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments/{Uri.EscapeDataString(assignmentId)}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static string Query(int? tenantId) => tenantId is int id ? $"?tenantId={id}" : string.Empty;
}

public sealed record AccessTenantDto(int TenantId, string Name);
public sealed record AccessRoleDto(string Id, string Name, string? Description, bool IsBuiltIn, bool IsInstanceAdministratorRole, int DelegationRank, IReadOnlyList<string> Permissions);
public sealed record EffectiveAccessSummaryDto(string? PrincipalId, bool IsInstanceAdministrator, IReadOnlyList<string> Permissions);
public sealed record RoleAssignmentDto(string Id, string PrincipalId, string RoleId, string RoleName, int? TenantId, DateTimeOffset CreatedAtUtc);
public sealed record LocalUserAccessDto(string UserId, string PrincipalId, string Email, string DisplayName, bool IsEnabled, bool IsInstanceAdministrator);
public sealed record ExternalPrincipalAccessDto(string PrincipalId, string Issuer, string Subject,
    string? DisplayName = null, string? Email = null)
{
    public string Label => DisplayName ?? Email ?? Subject;
}
public sealed record LocalAccountActivationDto(string UserId, string Email, string ActivationToken);
