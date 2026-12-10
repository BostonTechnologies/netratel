using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using Testcontainers.PostgreSql;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed class LocalIdentityPostgresMigrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public ValueTask InitializeAsync() => new(_postgres.StartAsync());

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    [Fact]
    public async Task Identity_upgrade_preserves_grants_and_backfills_only_known_scoped_memberships()
    {
        const string priorMigration = "20261130095532_IntegrationCredentialLifecycleAndOwnerProfiles";
        var options = new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .Options;
        await using var db = new NetRatelIdentityDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(priorMigration);
        const string principalId = "principal-local-admin";
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "LocalUsers" ("Id", "PrincipalId", "DisplayName", "UserName", "NormalizedUserName", "Email", "NormalizedEmail",
                "EmailConfirmed", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
            VALUES ('local-admin', 'principal-local-admin', 'Local Administrator', 'admin@example.test', 'ADMIN@EXAMPLE.TEST', 'admin@example.test',
                'ADMIN@EXAMPLE.TEST', true, false, false, false, 0);
            INSERT INTO "ApplicationPrincipals" ("Id", "LocalUserId", "CreatedAtUtc") VALUES ('principal-local-admin', 'local-admin', now());
            INSERT INTO "ApplicationPrincipals" ("Id", "ExternalIssuer", "ExternalSubject", "CreatedAtUtc")
            VALUES ('synthetic-external', 'https://identity.example.test', 'subject-a', now());
            INSERT INTO "AccessRoles" ("Id", "Name", "IsBuiltIn", "IsInstanceAdministratorRole", "DelegationRank", "CreatedAtUtc")
            VALUES ('historical-observer', 'Historical observer', true, false, 200, now());
            INSERT INTO "AccessRolePermissions" ("RoleId", "Permission") VALUES ('historical-observer', 'telemetry.read');
            INSERT INTO "PrincipalRoleAssignments" ("Id", "PrincipalId", "RoleId", "TenantId", "CreatedAtUtc") VALUES
            ('local-grant', 'principal-local-admin', 'historical-observer', 1, now()),
            ('duplicate-grant', 'principal-local-admin', 'historical-observer', 1, now()),
            ('external-grant', 'synthetic-external', 'historical-observer', NULL, now()),
            ('orphan-grant', 'unknown-principal', 'historical-observer', 2, now());
            """);
        await migrator.MigrateAsync();
        var appliedMigrations = await db.Database.GetAppliedMigrationsAsync();
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddLocalIdentity", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddScopedAuthorization", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddIntegrationCredentials", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddDeploymentBranding", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddTenantMembershipAndRoleRevision", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddLocalAccountLifecycleAndAccessAudit", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddOidcDirectoryProfile", StringComparison.Ordinal));
        appliedMigrations.Should().Contain(migration => migration.EndsWith("AddAssignmentScopeModes", StringComparison.Ordinal));
        var upgraded = await db.PrincipalRoleAssignments.AsNoTracking().ToArrayAsync();
        upgraded.Should().OnlyContain(grant => grant.FollowRoleApprovedBy == null && grant.Revision == 1);
        var external = await db.ApplicationPrincipals.AsNoTracking().SingleAsync(principal => principal.Id == "synthetic-external");
        external.ExternalPreferredUsername.Should().BeNull();
        external.ExternalLastSignInAtUtc.Should().BeNull();

        var membership = await db.TenantMemberships.AsNoTracking().SingleAsync();
        membership.PrincipalId.Should().Be(principalId);
        membership.TenantId.Should().Be(1);
        (await db.PrincipalRoleAssignments.AsNoTracking().CountAsync()).Should().Be(4);
        var historical = await db.AccessRoles.AsNoTracking().Include(role => role.Permissions)
            .SingleAsync(role => role.Id == "historical-observer");
        historical.Revision.Should().Be(1);
        historical.Permissions.Select(permission => permission.Permission).Should().Equal(NetRatelPermissions.TelemetryRead);

        await migrator.MigrateAsync(priorMigration);
        (await db.PrincipalRoleAssignments.AsNoTracking().CountAsync()).Should().Be(4);
        await migrator.MigrateAsync();
        (await db.TenantMemberships.AsNoTracking().CountAsync()).Should().Be(1);
        var restored = await db.ApplicationPrincipals.AsNoTracking().SingleAsync(principal => principal.Id == "synthetic-external");
        restored.ExternalIssuer.Should().Be("https://identity.example.test");
        restored.ExternalSubject.Should().Be("subject-a");

        var migratedUser = await db.Users.SingleAsync();
        migratedUser.PrincipalId.Should().Be(principalId);
        migratedUser.IsEnabled.Should().BeTrue();
        migratedUser.RequiresExplicitAuthorization.Should().BeFalse();

        var access = new EffectiveAccessService(db, new ConfigurationBuilder().AddInMemoryCollection().Build());
        await access.ReconcileBuiltInRolesAsync();
        (await db.AccessRoles.CountAsync(role => role.IsBuiltIn)).Should().BeGreaterThan(0);

        var credentials = new IntegrationCredentialService(db);
        var created = await credentials.CreateAsync(principalId, new(
            "Postgres verification",
            IntegrationCredentialPurpose.Api,
            DateTimeOffset.UtcNow.AddDays(7),
            [new(1, NetRatelPermissions.TelemetryRead)]));
        (await credentials.VerifyAsync(created.Secret, IntegrationCredentialPurpose.Api)).Should().NotBeNull();
    }
}
