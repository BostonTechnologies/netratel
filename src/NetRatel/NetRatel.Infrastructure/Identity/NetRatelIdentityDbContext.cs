using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;

namespace NetRatel.Infrastructure.Identity;

/// <summary>
/// Identity state shares the selected application database while retaining a
/// dedicated model and migration history. It never owns agent credentials or
/// existing OIDC signing material.
/// </summary>
public sealed class NetRatelIdentityDbContext(DbContextOptions<NetRatelIdentityDbContext> options)
    : IdentityDbContext<LocalUser, IdentityRole, string>(options)
{
    public DbSet<ApplicationPrincipal> ApplicationPrincipals => Set<ApplicationPrincipal>();
    public DbSet<AccessRole> AccessRoles => Set<AccessRole>();
    public DbSet<AccessRolePermission> AccessRolePermissions => Set<AccessRolePermission>();
    public DbSet<PrincipalRoleAssignment> PrincipalRoleAssignments => Set<PrincipalRoleAssignment>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();
    public DbSet<TenantMembershipInvitation> TenantMembershipInvitations => Set<TenantMembershipInvitation>();
    public DbSet<IdentityAccessAuditEvent> IdentityAccessAuditEvents => Set<IdentityAccessAuditEvent>();
    public DbSet<AccessGroup> AccessGroups => Set<AccessGroup>();
    public DbSet<AccessGroupMembership> AccessGroupMemberships => Set<AccessGroupMembership>();
    public DbSet<AccessGroupRoleAssignment> AccessGroupRoleAssignments => Set<AccessGroupRoleAssignment>();
    public DbSet<IntegrationPairingRequest> IntegrationPairingRequests => Set<IntegrationPairingRequest>();
    public DbSet<HttpHostSetupRequest> HttpHostSetupRequests => Set<HttpHostSetupRequest>();
    public DbSet<IntegrationCredential> IntegrationCredentials => Set<IntegrationCredential>();
    public DbSet<IntegrationSetupAttempt> IntegrationSetupAttempts => Set<IntegrationSetupAttempt>();
    public DbSet<IntegrationCredentialLifecycleEvent> IntegrationCredentialLifecycleEvents => Set<IntegrationCredentialLifecycleEvent>();
    public DbSet<IntegrationCredentialGrant> IntegrationCredentialGrants => Set<IntegrationCredentialGrant>();
    public DbSet<IntegrationCredentialInstanceGrant> IntegrationCredentialInstanceGrants => Set<IntegrationCredentialInstanceGrant>();
    public DbSet<DeploymentBrandingOverride> DeploymentBrandingOverrides => Set<DeploymentBrandingOverride>();
    public DbSet<DeploymentBrandingAsset> DeploymentBrandingAssets => Set<DeploymentBrandingAsset>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<IntegrationSetupAttempt>(entity =>
        {
            entity.ToTable("IntegrationSetupAttempts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasMaxLength(32);
            entity.Property(x => x.OwnerPrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CredentialId).HasMaxLength(32).IsRequired();
            entity.HasIndex(x => new { x.Acknowledged, x.DeliveryExpiresAtUtc });
        });

        builder.Entity<LocalUser>(entity =>
        {
            entity.ToTable("LocalUsers");
            entity.Property(user => user.DisplayName).HasMaxLength(256);
            entity.Property(user => user.PrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(user => user.IsEnabled).HasDefaultValue(true);
            entity.Property(user => user.IsInstanceAdministrator).HasDefaultValue(false);
            entity.Property(user => user.AuthorizationRevision).HasDefaultValue(0L);
            entity.Property(user => user.ActivationPending).HasDefaultValue(false);
            entity.Property(user => user.RequiresExplicitAuthorization).HasDefaultValue(false);
            entity.HasIndex(user => user.PrincipalId).IsUnique();
            entity.HasIndex(user => user.IsEnabled);
        });

        builder.Entity<ApplicationPrincipal>(entity =>
        {
            entity.ToTable("ApplicationPrincipals");
            entity.HasKey(principal => principal.Id);
            entity.Property(principal => principal.Id).HasMaxLength(32);
            entity.Property(principal => principal.LocalUserId).HasMaxLength(450);
            entity.Property(principal => principal.ExternalIssuer).HasMaxLength(2048);
            entity.Property(principal => principal.ExternalSubject).HasMaxLength(512);
            entity.Property(principal => principal.ExternalDisplayName).HasMaxLength(256);
            entity.Property(principal => principal.ExternalPreferredUsername).HasMaxLength(256);
            entity.Property(principal => principal.ExternalEmail).HasMaxLength(320);
            entity.Property(principal => principal.ExternalAuthorityClaimsJson).HasMaxLength(131072);
            entity.HasIndex(principal => principal.LocalUserId).IsUnique();
            entity.HasIndex(principal => new { principal.ExternalIssuer, principal.ExternalSubject }).IsUnique();
        });

        builder.Entity<AccessRole>(entity =>
        {
            entity.ToTable("AccessRoles");
            entity.HasKey(role => role.Id);
            entity.Property(role => role.Id).HasMaxLength(32);
            entity.Property(role => role.Name).HasMaxLength(128).IsRequired();
            entity.Property(role => role.Description).HasMaxLength(512);
            entity.Property(role => role.Revision).HasDefaultValue(1L).IsConcurrencyToken();
            entity.Property(role => role.ResourceScopeJson).HasDefaultValue(AccessResourceScopeStorage.TenantWide);
            entity.HasIndex(role => role.Name).IsUnique().HasFilter("\"TenantId\" IS NULL");
            entity.HasIndex(role => new { role.TenantId, role.Name }).IsUnique();
            entity.HasIndex(role => new { role.IsBuiltIn, role.DelegationRank });
        });

        builder.Entity<AccessRolePermission>(entity =>
        {
            entity.ToTable("AccessRolePermissions");
            entity.HasKey(permission => new { permission.RoleId, permission.Permission });
            entity.Property(permission => permission.RoleId).HasMaxLength(32);
            entity.Property(permission => permission.Permission).HasMaxLength(128).IsRequired();
            entity.HasOne(permission => permission.Role)
                .WithMany(role => role.Permissions)
                .HasForeignKey(permission => permission.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PrincipalRoleAssignment>(entity =>
        {
            entity.ToTable("PrincipalRoleAssignments");
            entity.Property(assignment => assignment.Revision).HasDefaultValue(1L).IsConcurrencyToken();
            entity.Property(assignment => assignment.ResourceScopeJson).HasDefaultValue(AccessResourceScopeStorage.TenantWide);
            entity.HasKey(assignment => assignment.Id);
            entity.Property(assignment => assignment.Id).HasMaxLength(32);
            entity.Property(assignment => assignment.PrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(assignment => assignment.RoleId).HasMaxLength(32).IsRequired();
            entity.Property(assignment => assignment.CreatedByPrincipalId).HasMaxLength(32);
            entity.HasIndex(assignment => new { assignment.PrincipalId, assignment.TenantId });
            entity.HasIndex(assignment => new { assignment.RoleId, assignment.TenantId });
            entity.HasOne(assignment => assignment.Role)
                .WithMany()
                .HasForeignKey(assignment => assignment.RoleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<TenantMembership>(entity =>
        {
            entity.ToTable("TenantMemberships", table => table.HasCheckConstraint("CK_TenantMemberships_TenantId", "\"TenantId\" > 0"));
            entity.HasKey(membership => new { membership.PrincipalId, membership.TenantId });
            entity.Property(membership => membership.PrincipalId).HasMaxLength(32);
            entity.Property(membership => membership.CreatedByPrincipalId).HasMaxLength(32);
            entity.HasIndex(membership => new { membership.TenantId, membership.PrincipalId });
            entity.HasOne<ApplicationPrincipal>().WithMany().HasForeignKey(membership => membership.PrincipalId);
        });

        builder.Entity<TenantMembershipInvitation>(entity =>
        {
            entity.HasKey(invitation => invitation.Id);
            entity.Property(invitation => invitation.IssuerPrincipalId).HasMaxLength(32);
            entity.Property(invitation => invitation.TokenDigest).HasMaxLength(64);
            entity.Property(invitation => invitation.RecipientDigest).HasMaxLength(64);
            entity.HasIndex(invitation => invitation.TokenDigest).IsUnique();
        });

        builder.Entity<IdentityAccessAuditEvent>(entity =>
        {
            entity.ToTable("IdentityAccessAuditEvents");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ActorPrincipalId).HasMaxLength(32);
            entity.Property(item => item.TargetId).HasMaxLength(450);
            entity.Property(item => item.Action).HasMaxLength(64);
            entity.Property(item => item.Reason).HasMaxLength(512);
            entity.HasIndex(item => new { item.TenantId, item.OccurredAtUtc });
        });

        builder.Entity<AccessGroup>(entity =>
        {
            entity.ToTable("AccessGroups", table => table.HasCheckConstraint("CK_AccessGroups_TenantId", "\"TenantId\" > 0"));
            entity.HasKey(group => group.Id);
            entity.Property(group => group.Id).HasMaxLength(32);
            entity.Property(group => group.Name).HasMaxLength(128);
            entity.Property(group => group.Revision).HasDefaultValue(1L).IsConcurrencyToken();
            entity.HasIndex(group => new { group.TenantId, group.Name }).IsUnique();
        });

        builder.Entity<AccessGroupMembership>(entity =>
        {
            entity.ToTable("AccessGroupMemberships");
            entity.HasKey(membership => new { membership.GroupId, membership.PrincipalId });
            entity.Property(membership => membership.GroupId).HasMaxLength(32);
            entity.Property(membership => membership.PrincipalId).HasMaxLength(32);
            entity.HasIndex(membership => membership.PrincipalId);
            entity.HasOne(membership => membership.Group).WithMany().HasForeignKey(membership => membership.GroupId);
            entity.HasOne<ApplicationPrincipal>().WithMany().HasForeignKey(membership => membership.PrincipalId);
        });

        builder.Entity<AccessGroupRoleAssignment>(entity =>
        {
            entity.ToTable("AccessGroupRoleAssignments");
            entity.Property(assignment => assignment.ResourceScopeJson).HasDefaultValue(AccessResourceScopeStorage.TenantWide);
            entity.HasKey(assignment => new { assignment.GroupId, assignment.RoleId });
            entity.Property(assignment => assignment.GroupId).HasMaxLength(32);
            entity.Property(assignment => assignment.RoleId).HasMaxLength(32);
            entity.HasOne(assignment => assignment.Group).WithMany().HasForeignKey(assignment => assignment.GroupId);
            entity.HasOne(assignment => assignment.Role).WithMany().HasForeignKey(assignment => assignment.RoleId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<HttpHostSetupRequest>(entity =>
        {
            entity.ToTable("HttpHostSetupRequests");
            entity.HasKey(request => request.Id);
            entity.Property(request => request.Id).HasMaxLength(32);
            entity.Property(request => request.UserCodeHash).HasMaxLength(64).IsRequired();
            entity.Property(request => request.DeviceCapabilityHash).HasMaxLength(64).IsRequired();
            entity.Property(request => request.PublicOrigin).HasMaxLength(2048).IsRequired();
            entity.Property(request => request.Resource).HasMaxLength(2048).IsRequired();
            entity.Property(request => request.ServicePrincipal).HasMaxLength(128).IsRequired();
            entity.Property(request => request.RegistrationFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(request => request.OwnerPrincipalId).HasMaxLength(32);
            entity.Property(request => request.Revision).IsConcurrencyToken();
            entity.HasIndex(request => request.UserCodeHash).IsUnique();
            entity.HasIndex(request => request.DeviceCapabilityHash).IsUnique();
            entity.HasIndex(request => request.ExpiresAtUtc);
        });

        builder.Entity<IntegrationPairingRequest>(entity =>
        {
            entity.ToTable("IntegrationPairingRequests");
            entity.HasKey(request => request.Id);
            entity.Property(request => request.Id).HasMaxLength(32);
            entity.Property(request => request.UserCodeHash).HasMaxLength(64).IsRequired();
            entity.Property(request => request.DeviceCapabilityHash).HasMaxLength(64).IsRequired();
            entity.Property(request => request.PublicOrigin).HasMaxLength(2048).IsRequired();
            entity.Property(request => request.Name).HasMaxLength(128).IsRequired();
            entity.Property(request => request.Resource).HasMaxLength(2048);
            entity.Property(request => request.OwnerPrincipalId).HasMaxLength(32);
            entity.Property(request => request.CredentialId).HasMaxLength(32);
            entity.Property(request => request.ProtectedDelivery).HasMaxLength(4096);
            entity.Property(request => request.Revision).IsConcurrencyToken();
            entity.HasIndex(request => request.UserCodeHash).IsUnique();
            entity.HasIndex(request => request.DeviceCapabilityHash).IsUnique();
            entity.HasIndex(request => new { request.State, request.ExpiresAtUtc });
            entity.HasIndex(request => new { request.State, request.DeliveryExpiresAtUtc });
        });

        builder.Entity<IntegrationCredential>(entity =>
        {
            entity.ToTable("IntegrationCredentials");
            entity.Property(credential => credential.KeyGeneration).HasDefaultValue(1L);
            entity.Property(credential => credential.LatestKeyGeneration).HasDefaultValue(1L);
            entity.Property(credential => credential.RotationExpectedRevision).HasMaxLength(64);
            entity.Property(credential => credential.PendingSecretHash).HasMaxLength(64);
            entity.Property(credential => credential.PendingTokenPrefix).HasMaxLength(32);
            entity.HasIndex(credential => credential.PendingSecretHash).IsUnique();
            entity.HasKey(credential => credential.Id);
            entity.Property(credential => credential.Id).HasMaxLength(32);
            entity.Property(credential => credential.PublicId).HasMaxLength(24).IsRequired();
            entity.Property(credential => credential.TokenPrefix).HasMaxLength(32).IsRequired();
            entity.Property(credential => credential.SecretHash).HasMaxLength(64).IsRequired();
            entity.Property(credential => credential.OwnerPrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(credential => credential.Resource).HasMaxLength(2048);
            entity.Property(credential => credential.Name).HasMaxLength(128).IsRequired();
            entity.Property(credential => credential.PairingRequestId).HasMaxLength(32);
            entity.HasIndex(credential => credential.PublicId).IsUnique();
            entity.HasIndex(credential => credential.SecretHash).IsUnique();
            entity.HasIndex(credential => new { credential.OwnerPrincipalId, credential.CreatedAtUtc });
            entity.HasIndex(credential => new { credential.Purpose, credential.ExpiresAtUtc, credential.RevokedAtUtc });
        });

        builder.Entity<IntegrationCredentialLifecycleEvent>(entity =>
        {
            entity.ToTable("IntegrationCredentialLifecycleEvents");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Id).HasMaxLength(32);
            entity.Property(record => record.CredentialId).HasMaxLength(32).IsRequired();
            entity.Property(record => record.OwnerPrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(record => record.ActorPrincipalId).HasMaxLength(32).IsRequired();
            entity.Property(record => record.Action).HasMaxLength(40).IsRequired();
            entity.HasIndex(record => new { record.CredentialId, record.OccurredAtUtc });
        });

        builder.Entity<IntegrationCredentialGrant>(entity =>
        {
            entity.ToTable("IntegrationCredentialGrants");
            entity.HasKey(grant => new { grant.CredentialId, grant.TenantId, grant.Permission });
            entity.Property(grant => grant.CredentialId).HasMaxLength(32);
            entity.Property(grant => grant.Permission).HasMaxLength(128).IsRequired();
            entity.HasOne(grant => grant.Credential)
                .WithMany(credential => credential.Grants)
                .HasForeignKey(grant => grant.CredentialId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<IntegrationCredentialInstanceGrant>(entity =>
        {
            entity.ToTable("IntegrationCredentialInstanceGrants");
            entity.HasKey(grant => new { grant.CredentialId, grant.Permission });
            entity.Property(grant => grant.CredentialId).HasMaxLength(32);
            entity.Property(grant => grant.Permission).HasMaxLength(128).IsRequired();
            entity.HasOne(grant => grant.Credential)
                .WithMany(credential => credential.InstanceGrants)
                .HasForeignKey(grant => grant.CredentialId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DeploymentBrandingOverride>(entity =>
        {
            entity.ToTable("DeploymentBrandingOverrides");
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).HasMaxLength(32);
            entity.Property(value => value.ApplicationName).HasMaxLength(96);
            entity.Property(value => value.OrganizationName).HasMaxLength(96);
            entity.Property(value => value.Tagline).HasMaxLength(160);
            entity.Property(value => value.LogoLightAssetId).HasMaxLength(32);
            entity.Property(value => value.LogoDarkAssetId).HasMaxLength(32);
            entity.Property(value => value.CompactLogoAssetId).HasMaxLength(32);
            entity.Property(value => value.FaviconAssetId).HasMaxLength(32);
            entity.Property(value => value.SupportUrl).HasMaxLength(2048);
            entity.Property(value => value.SiteUrl).HasMaxLength(2048);
            entity.Property(value => value.GatewayUrl).HasMaxLength(2048);
            entity.Property(value => value.UpdatedByPrincipalId).HasMaxLength(32);
        });

        builder.Entity<DeploymentBrandingAsset>(entity =>
        {
            entity.ToTable("DeploymentBrandingAssets");
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).HasMaxLength(32);
            entity.Property(value => value.ContentType).HasMaxLength(64).IsRequired();
            entity.Property(value => value.Sha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(value => value.Sha256).IsUnique();
        });
    }
}
