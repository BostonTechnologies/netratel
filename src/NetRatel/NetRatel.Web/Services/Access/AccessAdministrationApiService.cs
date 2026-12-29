using System.Net.Http.Json;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Web.Services.Access;

public partial interface IAccessAdministrationApiService
{
    Task<IReadOnlyList<AccessTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AccessRoleDto>> GetRolesAsync(int? tenantId, CancellationToken cancellationToken = default);
    Task<EffectiveAccessSummaryDto> GetSelfAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LocalUserAccessDto>> GetUsersAsync(int? tenantId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ExternalPrincipalAccessDto>> GetExternalPrincipalsAsync(int? tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ExternalPrincipalAccessDto>>([]);
    Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default);
    Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, int? tenantId, CancellationToken cancellationToken = default) =>
        CreateLocalUserAsync(displayName, email, cancellationToken);
    Task<LocalAccountActivationDto?> ChangeLocalAccountAsync(string userId, LocalAccountAction action,
        LocalAccountChangeDto request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default);
    Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default);
    Task AssignAsync(string principalId, string roleId, int? tenantId, long? expectedRoleRevision, CancellationToken cancellationToken = default) =>
        AssignAsync(principalId, roleId, tenantId, cancellationToken);
    Task AssignAsync(string principalId, string roleId, int? tenantId, long? expectedRoleRevision, AccessResourceScope? resourceScope,
        CancellationToken cancellationToken = default) => AssignAsync(principalId, roleId, tenantId, expectedRoleRevision, cancellationToken);
    Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default);
    Task SetTenantMembershipAsync(string principalId, int tenantId, bool add, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    Task<TenantMembershipInvitationDto> InviteTenantMemberAsync(int tenantId, string email, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    Task<AccessTenantDto> RedeemTenantInvitationAsync(string token, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed partial class AccessAdministrationApiService(IHttpClientFactory clients) : IAccessAdministrationApiService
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

    public Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default) =>
        CreateLocalUserAsync(displayName, email, null, cancellationToken);

    public async Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, int? tenantId, CancellationToken cancellationToken = default)
    {
        using var response = await Client.PostAsJsonAsync("/api/v2/local-auth/users", new { displayName, email, tenantId, requireExplicitPermissions = true }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LocalAccountActivationDto>(cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException("The local-account activation handoff was missing from the response.");
    }

    public async Task<LocalAccountActivationDto?> ChangeLocalAccountAsync(string userId, LocalAccountAction action,
        LocalAccountChangeDto change, CancellationToken cancellationToken = default)
    {
        var path = $"/api/v2/local-auth/users/{Uri.EscapeDataString(userId)}";
        var suffix = action switch
        {
            LocalAccountAction.EditProfile => "",
            LocalAccountAction.Enable => "/enable",
            LocalAccountAction.Disable => "/disable",
            LocalAccountAction.Archive => "/archive",
            LocalAccountAction.RevokeSessions => "/revoke-sessions",
            LocalAccountAction.ReissueActivation => "/activation",
            LocalAccountAction.PasswordRecovery => "/password-recovery",
            LocalAccountAction.MfaRecovery => "/mfa-recovery",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var method = action == LocalAccountAction.EditProfile ? HttpMethod.Put : HttpMethod.Post;
        using var request = new HttpRequestMessage(method, path + suffix) { Content = JsonContent.Create(change) };
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return action is LocalAccountAction.ReissueActivation or LocalAccountAction.PasswordRecovery
            ? await response.Content.ReadFromJsonAsync<LocalAccountActivationDto>(cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default) =>
        await Client.GetFromJsonAsync<List<RoleAssignmentDto>>($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments{Query(tenantId)}", cancellationToken).ConfigureAwait(false) ?? [];

    public Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default) =>
        AssignAsync(principalId, roleId, tenantId, null, cancellationToken);

    public Task AssignAsync(string principalId, string roleId, int? tenantId, long? expectedRoleRevision, CancellationToken cancellationToken = default) =>
        AssignAsync(principalId, roleId, tenantId, expectedRoleRevision, null, cancellationToken);

    public async Task AssignAsync(string principalId, string roleId, int? tenantId, long? expectedRoleRevision, AccessResourceScope? resourceScope,
        CancellationToken cancellationToken = default)
    {
        using var response = await Client.PutAsJsonAsync($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments",
            new { roleId, tenantId, expectedRoleRevision, resourceScope }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task SetTenantMembershipAsync(string principalId, int tenantId, bool add, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(add ? HttpMethod.Put : HttpMethod.Delete,
            $"/api/v2/access/tenants/{tenantId}/members/{Uri.EscapeDataString(principalId)}");
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default)
    {
        var response = await Client.DeleteAsync($"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments/{Uri.EscapeDataString(assignmentId)}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<TenantMembershipInvitationDto> InviteTenantMemberAsync(int tenantId, string email, CancellationToken cancellationToken = default)
    {
        using var response = await Client.PostAsJsonAsync($"/api/v2/access/tenants/{tenantId}/invitations", new { email }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TenantMembershipInvitationDto>(cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException("The tenant-invitation handoff was missing from the response.");
    }

    public async Task<AccessTenantDto> RedeemTenantInvitationAsync(string token, CancellationToken cancellationToken = default)
    {
        using var response = await Client.PostAsJsonAsync("/api/v2/access/self/tenant-invitations", new { token }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AccessTenantDto>(cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException("The tenant membership was missing from the response.");
    }

    private static string Query(int? tenantId) => tenantId is int id ? $"?tenantId={id}" : string.Empty;
}

public sealed record AccessTenantDto(int TenantId, string Name);
public sealed record TenantMembershipInvitationDto(string Token, DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => nameof(TenantMembershipInvitationDto);
}
public sealed record AccessRoleDto(string Id, string Name, string? Description, bool IsBuiltIn, bool IsInstanceAdministratorRole, int DelegationRank, IReadOnlyList<string> Permissions)
{
    public long? Revision { get; init; }
    public int? TenantId { get; init; }
    public DateTimeOffset? ArchivedAtUtc { get; init; }
    public NetRatel.Shared.Contracts.Access.AccessResourceScope? ResourceScope { get; init; }
}
public sealed record EffectiveAccessSummaryDto(string? PrincipalId, bool IsInstanceAdministrator, IReadOnlyList<string> Permissions,
    bool IsResourceScoped = false, bool CanReadFleet = true, bool CanReadSensors = true)
{
    public bool CanReadMonitoring { get; init; } = true;
    public NetRatel.Shared.Contracts.Access.WorkspaceReadCapabilities? Workspace { get; init; }
}
public sealed record RoleAssignmentDto(string Id, string PrincipalId, string RoleId, string RoleName, int? TenantId, DateTimeOffset CreatedAtUtc)
{
    public NetRatel.Shared.Contracts.Access.AccessResourceScope? ResourceScope { get; init; }
    public long Revision { get; init; }
    public bool FollowRoleScope { get; init; }
    public NetRatel.Shared.Contracts.Access.AccessResourceScope? AssignmentCeiling { get; init; }
    public long RoleRevision { get; init; }
}
public sealed record LocalUserAccessDto(string UserId, string PrincipalId, string Email, string DisplayName, bool IsEnabled, bool IsInstanceAdministrator)
{
    public bool ActivationPending { get; init; }
    public DateTimeOffset? ArchivedAtUtc { get; init; }
    public DateTimeOffset? LastSignInAtUtc { get; init; }
    public long Revision { get; init; }
    public bool IsGuardAccount { get; init; }
    public IReadOnlyList<int> TenantMemberships { get; init; } = [];
}
public sealed record ExternalPrincipalAccessDto(string PrincipalId, string Issuer, string Subject,
    string? DisplayName = null, string? Email = null)
{
    public string Label
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName;
            if (!string.IsNullOrWhiteSpace(PreferredUsername)) return PreferredUsername;
            if (!string.IsNullOrWhiteSpace(Email)) return Email;
            const string missing = "Profile details unavailable";
            if (string.IsNullOrWhiteSpace(Subject)) return missing;
            var subject = new System.Globalization.StringInfo(Subject);
            var suffix = subject.SubstringByTextElements(Math.Max(0, subject.LengthInTextElements - 6));
            return $"{missing} · …{suffix}";
        }
    }
    public string? PreferredUsername { get; init; }
    public string? ProviderName { get; init; }
    public DateTimeOffset? LastSignInAtUtc { get; init; }
    public IReadOnlyList<int> TenantMemberships { get; init; } = [];
}
public sealed record LocalAccountActivationDto(string UserId, string Email, string ActivationToken)
{
    public override string ToString() => nameof(LocalAccountActivationDto);
}

public enum LocalAccountAction
{
    EditProfile, Enable, Disable, Archive, RevokeSessions, ReissueActivation, PasswordRecovery, MfaRecovery
}

public sealed record LocalAccountChangeDto(long ExpectedRevision, string? Reason, string? DisplayName, string? Email,
    string? CurrentPassword, string? AuthenticatorCode)
{
    public override string ToString() => nameof(LocalAccountChangeDto);
}
