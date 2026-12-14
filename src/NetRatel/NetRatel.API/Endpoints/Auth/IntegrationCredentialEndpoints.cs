using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Connectivity;
using NetRatel.Application.Operations;

namespace NetRatel.API.Endpoints.Auth;

/// <summary>Current-account lifecycle for one-time-revealed integration credentials.</summary>
public static partial class IntegrationCredentialEndpoints
{
    public static IEndpointRouteBuilder MapIntegrationCredentialEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/account/integration-credentials")
            .WithTags("Integration credentials")
            .RequireAuthorization("InteractiveAccount");

        MapAccessEditing(group);
        MapLifecycle(group);

        group.MapGet("/tenant-scopes", async (
            ClaimsPrincipal principal,
            NetRatelIdentityDbContext identityDb,
            OrchestratorDbContext applicationDb,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null)
            {
                return Results.Forbid();
            }

            if ((await access.GetSnapshotAsync(principal, tenantId: null, ct).ConfigureAwait(false)).IsInstanceAdministrator)
            {
                return Results.Ok(await applicationDb.Tenants.AsNoTracking()
                    .OrderBy(tenant => tenant.Name)
                    .Select(tenant => new CredentialTenantScopeResponse(tenant.Id, tenant.Name))
                    .ToListAsync(ct)
                    .ConfigureAwait(false));
            }

            var tenantIds = await identityDb.PrincipalRoleAssignments.AsNoTracking()
                .Where(assignment => assignment.PrincipalId == owner && assignment.TenantId != null)
                .Where(assignment => assignment.Role!.Permissions.Any(permission =>
                    permission.Permission != NetRatelPermissions.IntegrationManagement))
                .Select(assignment => assignment.TenantId!.Value)
                .Distinct()
                .ToArrayAsync(ct)
                .ConfigureAwait(false);

            return Results.Ok(await applicationDb.Tenants.AsNoTracking()
                .Where(tenant => tenantIds.Contains(tenant.Id))
                .OrderBy(tenant => tenant.Name)
                .Select(tenant => new CredentialTenantScopeResponse(tenant.Id, tenant.Name))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        });

        group.MapGet("/authority", async (
            ClaimsPrincipal principal,
            NetRatelIdentityDbContext identityDb,
            OrchestratorDbContext applicationDb,
            IEffectiveAccessService access,
            IConfiguration configuration,
            [FromServices] TimeProvider clock,
            HttpContext context,
            CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null) return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";

            var instance = await access.GetSnapshotAsync(principal, null, ct).ConfigureAwait(false);
            var canSeeAll = AssignablePermissions(instance).Count > 0;
            int[] candidateIds = canSeeAll ? [] : await identityDb.PrincipalRoleAssignments.AsNoTracking()
                .Where(assignment => assignment.PrincipalId == owner && assignment.TenantId != null)
                .Select(assignment => assignment.TenantId!.Value).Distinct().ToArrayAsync(ct).ConfigureAwait(false);
            var candidates = canSeeAll
                ? await applicationDb.Tenants.AsNoTracking().OrderBy(tenant => tenant.Name)
                    .Select(tenant => new CredentialTenantScopeResponse(tenant.Id, tenant.Name)).ToArrayAsync(ct).ConfigureAwait(false)
                : await applicationDb.Tenants.AsNoTracking()
                    .Where(tenant => candidateIds.Contains(tenant.Id))
                    .OrderBy(tenant => tenant.Name)
                    .Select(tenant => new CredentialTenantScopeResponse(tenant.Id, tenant.Name)).ToArrayAsync(ct).ConfigureAwait(false);

            var tenants = new List<CredentialTenantAuthorityResponse>();
            var durableOwner = IntegrationCredentialGrantValidator.OwnerPrincipal(owner);
            var durableInstance = await access.GetSnapshotAsync(durableOwner, null, ct).ConfigureAwait(false);
            var blocked = new List<IntegrationCredentialBlockedScope>();
            var instancePermissions = AssignablePermissions(instance, includeInstanceOnly: true);
            await CheckOwnerAsync(0, instancePermissions);
            foreach (var candidate in candidates)
            {
                var snapshot = await access.GetSnapshotAsync(principal, candidate.TenantId, ct).ConfigureAwait(false);
                var permissions = AssignablePermissions(snapshot);
                if (permissions.Count > 0)
                {
                    tenants.Add(new(candidate.TenantId, candidate.Name, permissions));
                    await CheckOwnerAsync(candidate.TenantId, permissions);
                }
            }

            var configuredResource = configuration["Integration:HttpMcp:PublicResourceUri"];
            if (!McpResourceUri.TryNormalize(configuredResource, out var canonicalResource)) canonicalResource = string.Empty;
            return Results.Ok(new CredentialAuthorityResponse(tenants, instancePermissions, canonicalResource)
            {
                Limits = IntegrationPermissionCatalog.Limits,
                Owner = await ApplicationPrincipalResolver.DescribeAsync(identityDb, owner, ct).ConfigureAwait(false),
                BlockedScopes = blocked,
                CanOpenAccess = instance.IsInstanceAdministrator,
                ExpiryOptions = IntegrationCredentialLifetime.Options(clock.GetUtcNow())
            });

            async Task CheckOwnerAsync(int tenantId, IReadOnlyList<IntegrationPermissionDescriptor> permissions)
            {
                if (permissions.Count == 0 || durableInstance.IsInstanceAdministrator) return;
                var durable = tenantId == 0 ? durableInstance : await access.GetSnapshotAsync(durableOwner, tenantId, ct).ConfigureAwait(false);
                if (durable.IsInstanceAdministrator) return;
                var missing = permissions.Select(permission => permission.Id).Where(permission => !durable.Permissions.Contains(permission)).ToArray();
                if (missing.Length > 0) blocked.Add(new(tenantId, missing));
            }
        });

        group.MapPost("/setup/preflight", async (CreateIntegrationCredentialRequest request, ClaimsPrincipal principal,
            [FromServices] IntegrationSetupService setup, IHostEnvironment environment, HttpContext context, CancellationToken ct) =>
        {
            if (PrincipalId(principal) is null || !IsCookieMutationValidated(principal, context)) return Results.Forbid();
            if (request.Policies is null) return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                await setup.ReviewAsync(principal, ToCreateRequest(request), request.Policies, ct,
                    environment.IsDevelopment() ? McpOperatorEnvironment.Development : McpOperatorEnvironment.Production).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (IntegrationCredentialGrantValidationException error) { return InvalidGrant(context, error); }
            catch (UnauthorizedAccessException) { return PolicyAuthorityRequired(context); }
        });

        group.MapGet("/", async (ClaimsPrincipal principal, IIntegrationCredentialService credentials, HttpContext context, CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null)
            {
                return Results.Forbid();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await credentials.ListAsync(owner, ct).ConfigureAwait(false));
        });

        group.MapGet("/{credentialId}/admission", async (string credentialId, ClaimsPrincipal principal,
            [FromServices] IntegrationPairingService pairing, IHostEnvironment environment, HttpContext context, CancellationToken ct) =>
            await AdmissionAsync(credentialId, null, principal, pairing, environment, context, ct).ConfigureAwait(false));
        group.MapPost("/{credentialId}/admission", async (string credentialId, CredentialAdmissionRequest request,
            ClaimsPrincipal principal, [FromServices] IntegrationPairingService pairing, IHostEnvironment environment, HttpContext context, CancellationToken ct) =>
            request.Targets is null ? Results.BadRequest(new { code = "admission_unavailable" }) :
                await AdmissionAsync(credentialId, request.Targets, principal, pairing, environment, context, ct).ConfigureAwait(false));

        group.MapPost("/", async (
            [FromBody] CreateIntegrationCredentialRequest request,
            ClaimsPrincipal principal,
            IIntegrationCredentialService credentials,
            IIntegrationCredentialGrantValidator validator,
            IServiceProvider services,
            IHostEnvironment environment,
            HttpContext context,
            CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null || !IsCookieMutationValidated(principal, context))
            {
                return IntegrationPairingFailureResponses.CredentialFailure(context,
                    IntegrationPairingFailure.ForCode("review_owner_authority_missing", "connection") with { Field = "owner" }, StatusCodes.Status403Forbidden);
            }

            var create = ToCreateRequest(request);
            var durableOwner = IntegrationCredentialGrantValidator.OwnerPrincipal(owner);
            try
            {
                IntegrationCredentialSecret created;
                if (request.Purpose == IntegrationCredentialPurpose.HttpMcp)
                {
                    if (request.SetupRequestId is null || request.Policies is null || !request.ConfirmPolicies ||
                        !environment.IsProduction() && !environment.IsDevelopment())
                    {
                        await validator.ValidateAsync(durableOwner, create, ct).ConfigureAwait(false);
                        return IntegrationPairingFailureResponses.CredentialFailure(context,
                            IntegrationPairingFailure.ForCode("integration_policies_required", "policies") with { Field = "policies" }, StatusCodes.Status400BadRequest);
                    }
                    created = await services.GetRequiredService<IntegrationSetupService>().CreateAsync(principal, request.SetupRequestId, create, request.Policies,
                        environment.IsProduction() ? McpOperatorEnvironment.Production : McpOperatorEnvironment.Development, ct).ConfigureAwait(false);
                }
                else
                {
                    await validator.ValidateAsync(durableOwner, create, ct).ConfigureAwait(false);
                    created = await credentials.CreateAsync(owner, create, ct).ConfigureAwait(false);
                }
                context.Response.Headers.CacheControl = "no-store";
                return Results.Created($"/api/v2/account/integration-credentials/{created.CredentialId}", created);
            }
            catch (IntegrationCredentialGrantValidationException exception) { return InvalidGrant(context, exception); }
            catch (ArgumentException)
            {
                return IntegrationPairingFailureResponses.CredentialFailure(context,
                    IntegrationPairingFailure.ForCode("integration_setup_invalid", "connection") with { Field = "credential" }, StatusCodes.Status400BadRequest);
            }
            catch (UnauthorizedAccessException) { return PolicyAuthorityRequired(context); }
            catch (Exception exception) when (IntegrationPairingFailureResponses.IsTransient(exception))
            {
                return IntegrationPairingFailureResponses.CredentialFailure(context,
                    IntegrationPairingFailure.ForCode("integration_setup_unavailable", "credential_and_policies"), StatusCodes.Status503ServiceUnavailable);
            }
            catch (InvalidOperationException)
            {
                return IntegrationPairingFailureResponses.CredentialFailure(context,
                    IntegrationPairingFailure.ForCode("integration_setup_conflict", "credential_and_policies"), StatusCodes.Status409Conflict);
            }
        });

        group.MapPost("/setup/{requestId}/acknowledge", async (string requestId, ClaimsPrincipal principal,
            [FromServices] IntegrationSetupService setup, HttpContext http, CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null || !IsCookieMutationValidated(principal, http)) return Results.Forbid();
            http.Response.Headers.CacheControl = "no-store";
            try { await setup.AcknowledgeAsync(owner, requestId, ct).ConfigureAwait(false); }
            catch (InvalidOperationException) { return Results.Conflict(new { code = "integration_handoff_expired", stage = "secret_handoff" }); }
            catch (ArgumentException) { return Results.BadRequest(new { code = "integration_setup_invalid", stage = "secret_handoff" }); }
            return Results.NoContent();
        });

        group.MapPost("/{credentialId}/revoke", async (
            string credentialId,
            ClaimsPrincipal principal,
            IIntegrationCredentialService credentials,
            HttpContext context,
            CancellationToken ct) =>
        {
            var owner = PrincipalId(principal);
            if (owner is null || !IsCookieMutationValidated(principal, context))
            {
                return Results.Forbid();
            }

            context.Response.Headers.CacheControl = "no-store";
            return await credentials.RevokeAsync(owner, credentialId, owner, ct).ConfigureAwait(false)
                ? Results.NoContent()
                : Results.NoContent();
        });

        group.MapDelete("/{credentialId}", async (
            string credentialId,
            ClaimsPrincipal principal,
            IIntegrationCredentialService credentials,
            HttpContext context,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var owner = PrincipalId(principal);
            if (owner is null || !IsCookieMutationValidated(principal, context)) return Results.Forbid();

            await credentials.DeleteAsync(owner, credentialId, owner, ct).ConfigureAwait(false);
            // Missing and other-owner identifiers intentionally have the same result.
            return Results.NoContent();
        });

        return app;
    }

    private static async Task<IResult> AdmissionAsync(string credentialId, IReadOnlyList<ReviewedMcpAccessTarget>? targets,
        ClaimsPrincipal principal, IntegrationPairingService pairing, IHostEnvironment environment, HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var owner = PrincipalId(principal);
        if (owner is null) return Results.Forbid();
        if (!environment.IsDevelopment() && !environment.IsProduction())
            return Results.BadRequest(new { code = "admission_environment_unavailable" });
        try
        {
            var admission = await pairing.InspectCredentialAdmissionAsync(owner, credentialId,
                environment.IsProduction() ? McpOperatorEnvironment.Production : McpOperatorEnvironment.Development, targets, ct).ConfigureAwait(false);
            return admission is null ? Results.NotFound() : Results.Ok(admission);
        }
        catch (IntegrationPairingUnavailableException) { return Results.BadRequest(new { code = "admission_unavailable" }); }
        catch (IntegrationCredentialGrantValidationException) { return Results.BadRequest(new { code = "admission_unavailable" }); }
    }

    public sealed record CredentialAdmissionRequest(IReadOnlyList<ReviewedMcpAccessTarget> Targets);

    private static IntegrationCredentialCreateRequest ToCreateRequest(CreateIntegrationCredentialRequest request) => new(
        request.Name, request.Purpose, request.ExpiresAtUtc, request.Grants ?? [], request.Resource, request.InstancePermissions ?? []);

    private static IResult InvalidGrant(HttpContext context, IntegrationCredentialGrantValidationException error)
    {
        var stage = error.Field switch
        {
            "grants" => "tenant_access", "instancePermissions" => "server_access", "policies" => "policies", _ => "connection"
        };
        var failure = IntegrationPairingFailureResponses.Validation(error, stage);
        return IntegrationPairingFailureResponses.CredentialFailure(context, failure,
            IntegrationPairingFailureResponses.ValidationStatus(error, failure));
    }

    private static IResult PolicyAuthorityRequired(HttpContext context) => IntegrationPairingFailureResponses.CredentialFailure(context,
        IntegrationPairingFailure.ForCode("review_approver_authority_missing", "policies") with { Field = "policies" }, StatusCodes.Status403Forbidden);

    private static string? PrincipalId(ClaimsPrincipal principal) => principal.FindFirstValue("netratel_principal_id");

    private static bool IsCookieMutationValidated(ClaimsPrincipal principal, HttpContext context) =>
        !principal.HasClaim("auth_mode", "local") ||
        string.Equals(context.Request.Headers["X-NetRatel-Account-Request"], "1", StringComparison.Ordinal);

    public sealed record CreateIntegrationCredentialRequest(
        string Name,
        IntegrationCredentialPurpose Purpose,
        DateTimeOffset ExpiresAtUtc,
        IReadOnlyList<IntegrationCredentialGrantRequest>? Grants,
        string? Resource = null,
        IReadOnlyList<string>? InstancePermissions = null,
        string? SetupRequestId = null,
        IReadOnlyList<McpIntegrationPolicy>? Policies = null,
        bool ConfirmPolicies = false);

    public sealed record CredentialTenantScopeResponse(int TenantId, string Name);
    public sealed record CredentialTenantAuthorityResponse(int TenantId, string Name, IReadOnlyList<IntegrationPermissionDescriptor> Permissions);
    public sealed record CredentialAuthorityResponse(IReadOnlyList<CredentialTenantAuthorityResponse> Tenants,
        IReadOnlyList<IntegrationPermissionDescriptor> InstancePermissions, string ConfiguredHttpMcpServerUrl)
    {
        public IntegrationCredentialLimits? Limits { get; init; }
        public IntegrationCredentialOwner? Owner { get; init; }
        public IReadOnlyList<IntegrationCredentialBlockedScope> BlockedScopes { get; init; } = [];
        public bool CanOpenAccess { get; init; }
        public IntegrationExpiryOptions? ExpiryOptions { get; init; }
    }

    private static IReadOnlyList<IntegrationPermissionDescriptor> AssignablePermissions(EffectiveAccessSnapshot snapshot, bool includeInstanceOnly = false)
    {
        var options = includeInstanceOnly ? IntegrationPermissionCatalog.InstanceDelegable : IntegrationPermissionCatalog.Delegable;
        return snapshot.IsInstanceAdministrator || snapshot.IsLegacyOperator ? options :
            options.Where(permission => snapshot.Permissions.Contains(permission.Id)).ToArray();
    }
}
