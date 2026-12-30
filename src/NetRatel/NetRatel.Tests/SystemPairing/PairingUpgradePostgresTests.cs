using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.ServiceIdentity;
using NetRatel.Infrastructure.SystemPairing;
using NetRatel.Shared.SystemPairing;
using NetRatel.Tests.Infrastructure;
using NetRatel.Tests.API;
using Npgsql;
using Xunit;
namespace NetRatel.Tests.SystemPairing;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class PairingUpgradePostgresTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Managed_aggregate_upgrade_preserves_existing_single_agent_attempt_and_pending_callback()
    {
        var connection = await postgres.CreateDatabaseAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261110142747_AddHaGroupWorkerCursor");
        var history = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var request = new RequestRecord { SourceSystem = "service:synthetic", TargetClientIdentity = "retained-agent", JobDefinitionId = "9007199254740995", Status = "running", Logs = [], CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow };
        var principal = Guid.NewGuid(); var agent = Guid.NewGuid();
        var pairId = PairingService.Hash("retained-pair");
        var peerId = Guid.NewGuid().ToString("D");
        var mapping = new PairingMapping(Guid.NewGuid(), pairId, "Retained automation", "23", PairingBusinessAuthorityFixture.Organization, null, false, true);
        var mappingJson = JsonSerializer.Serialize(mapping, PairingTransport.Json);
        db.Add(new SystemPairRecord { Id = pairId, PeerInstanceId = peerId, AdministratorId = PairingBusinessAuthorityFixture.Administrator, CreatedAtUtc = DateTimeOffset.UtcNow });
        db.Add(new PairingConnectionRecord { Id = mapping.Id, PairId = pairId, MappingJson = mappingJson, Revision = 7, Active = true,
            AdministratorId = PairingBusinessAuthorityFixture.Administrator, InboundPrincipalId = principal, CreatedAtUtc = DateTimeOffset.UtcNow });
        db.Requests.Add(request);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ManagedOrchestrationRequestBindings"
                ("RequestId", "ServicePrincipalId", "TenantId", "AgentId", "JobDefinitionId", "ExecutionId",
                 "ParentRequestId", "RequestTaskId", "CorrelationId", "IngestFingerprint", "LinkId", "LinkRevision",
                 "GrantHash", "PeerInstanceId", "PeerTenantId", "CallbackUrl", "CreatedAtUtc")
            VALUES ({request.Id}, {principal}, 23, {agent}, '9007199254740995', '9007199254740993',
                    'retained-request', 'retained-task', 'retained-attempt', {new string('a', 64)}, {mapping.Id.ToString("D")}, 7,
                    {PairingService.Hash(mappingJson)}, {peerId}, {mapping.RatelDeskOrganizationId}, 'https://rd.example.test/callback', CURRENT_TIMESTAMP)
            """);
        db.Add(new OrchestrationCallbackDelivery { RequestId = request.Id, Phase = "running", NextAttemptAtUtc = DateTimeOffset.UtcNow, Attempts = 2, Revision = 3 });
        await db.SaveChangesAsync();
        await using var sql = new NpgsqlConnection(connection); await sql.OpenAsync();
        await using var before = new NpgsqlCommand("SELECT to_jsonb(b)::text FROM \"ManagedOrchestrationRequestBindings\" b", sql);
        var original = await before.ExecuteScalarAsync();

        await db.Database.MigrateAsync(); db.ChangeTracker.Clear();

        await using var after = new NpgsqlCommand("SELECT (to_jsonb(b) - 'TargetPlanDigest' - 'OriginContextJson' - 'RunAsGrantId')::text FROM \"ManagedOrchestrationRequestBindings\" b", sql);
        Assert.Equal(original, await after.ExecuteScalarAsync());
        Assert.Equal(history.Append("20261111070535_AddManagedAggregateBindings").Append("20261116092107_AddAutomationTraceability")
            .Append("20261119161541_AddHistoricalMetrics").Append("20261122134000_ProtectSecretValues")
            .Concat(TenantSecretVaultPostgresTests.MigrationIds)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.ManagedJobRunAsGrantsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.RecurringJobSchedulesMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.IncidentDeliveryRecoveryMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddSensorsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddSensorClientTestsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddRemoteSupportV3LifecycleMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.RecordFlowPublicationProvenanceMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddAttendedRemoteSupportV3ControllerMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddAttendedRemoteSupportSettingsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddRemoteSupportV3ManagedDesktopEnrollmentMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddRemoteSupportSessionLimitsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddRemoteSupportV3RelayEdgesMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.ScopeCanonicalScriptLibraryMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.RatelDeskReadinessReconciliationMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddJobDetailedDescriptionMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddTenantJobRetentionMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddMcpRecurringJobAdmissionMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddManagedRemoteAccessMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.QueueSoftwareInventoryMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddIncidentReportLibraryMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.AddSensorFlowAuthorityMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.PairingRecoveryMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.TenantRemoteSupportExtensionsMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.GatewayCapabilityLeasesMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.GatewayBrowserTerminalRoutesMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.GatewayCapabilityReadinessMigration)
            .Append(CommittedConnectionOwnershipMigrationPostgresTests.GatewayLogCapabilityMigration),
            await db.Database.GetAppliedMigrationsAsync());
        var binding = await db.Set<ManagedOrchestrationRequestBinding>().SingleAsync();
        Assert.Equal(agent, binding.AgentId); Assert.Null(binding.TargetPlanDigest); Assert.Null(binding.OriginContextJson);
        Assert.Null(binding.RunAsGrantId);
        var pair = await db.Set<SystemPairRecord>().SingleAsync();
        var connectionRecord = await db.Set<PairingConnectionRecord>().SingleAsync();
        Assert.Equal(pairId, pair.Id);
        Assert.Equal(peerId, pair.PeerInstanceId);
        Assert.Equal(pair.Id, connectionRecord.PairId);
        Assert.Equal(mappingJson, connectionRecord.MappingJson);
        Assert.True(connectionRecord.Active);
        Assert.Equal(connectionRecord.Id.ToString("D"), binding.LinkId);
        Assert.Equal(connectionRecord.Revision, binding.LinkRevision);
        Assert.Equal(connectionRecord.InboundPrincipalId, binding.ServicePrincipalId);
        Assert.Empty(await db.Set<ManagedJobRunAsGrant>().ToArrayAsync());
        var delivery = await db.Set<OrchestrationCallbackDelivery>().SingleAsync();
        Assert.Equal(2, delivery.Attempts); Assert.Equal(3, delivery.Revision); Assert.Null(delivery.DeliveredAtUtc);
        Assert.Equal("running", (await db.Requests.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_and_supported_upgrade_retire_old_authority_preserve_identities_keys_credentials_and_history(bool upgrade)
    {
        var connection = await postgres.CreateDatabaseAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        if (upgrade) await db.GetService<IMigrator>().MigrateAsync("20261007120000_AddNativeRefreshExchange"); else await db.Database.MigrateAsync();
        await using var identity = new NetRatelIdentityDbContext(new DbContextOptionsBuilder<NetRatelIdentityDbContext>().UseNpgsql(connection).Options);
        await identity.Database.MigrateAsync();
        await PairingBusinessAuthorityFixture.SeedAdministratorAsync(identity);
        var credentialService = new IntegrationCredentialService(identity);
        var unrelated = await credentialService.CreateAsync(PairingBusinessAuthorityFixture.Administrator, new("Unrelated API credential", IntegrationCredentialPurpose.Api, DateTimeOffset.UtcNow.AddDays(7), [new(23, NetRatelPermissions.TelemetryRead)]));
        var installation = Guid.NewGuid(); var producer = Guid.NewGuid();
        if (upgrade)
        {
            // Seed the historical schema through its actual columns before applying
            // current migrations; the current EF model also includes retirement state.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Tenants" ("Id", "Name", "Domains", "AutoUpdate", "AutoUpdateChannel", "Version", "CreatedAtUtc", "UpdatedAtUtc")
                VALUES (23, 'Preserved tenant', ARRAY[]::text[], false, 'stable', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
                """);
        }
        else db.Tenants.Add(new() { Id = 23, Name = "Preserved tenant", CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
        db.Add(new InstallationIdentityRecord { InstanceId = installation, SourceInstanceId = producer });
        db.FlowRuntimeIdentity.Add(new() { SourceInstanceId = producer });
        db.Add(new ServiceSigningKey { Kid = "preserved-signing-key", Issuer = "https://nr.example.test/services", ProtectedPrivateKey = "preserved-protected-key", PublicModulus = "retained-n", PublicExponent = "retained-e", ActiveSlot = 1, CreatedAtUtc = DateTimeOffset.UtcNow });
        if (!upgrade) db.Requests.Add(new() { SourceSystem = "preserved-business-history", TargetClientIdentity = "retained-agent", JobDefinitionId = "retained-job", Status = "completed", Logs = [], CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
        var principalIds = new List<Guid>();
        if (upgrade)
        {
            foreach (var status in new[] { "active", "pending", "failed" })
            {
                var principal = new ServicePrincipalRegistration { ClientId = "old-" + status, NormalizedClientId = "OLD-" + status.ToUpperInvariant(), AliasKey = "OLD_" + status.ToUpperInvariant(), Name = "Old RatelDesk", TenantId = 23, PeerInstanceId = Guid.NewGuid().ToString("D"), PeerTenantId = "legacy-organization", LinkId = "legacy-" + status, Status = status, AllowedScopesJson = "[\"netratel.orchestration.invoke\"]", CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow };
                db.Add(principal); principalIds.Add(principal.Id);
                db.Add(new ServicePrincipalSecret { ServicePrincipalId = principal.Id, CredentialRevision = 1, Salt = new string('1', 64), SecretHash = new string('2', 64), Status = status == "pending" ? "pending" : "active", CreatedAtUtc = DateTimeOffset.UtcNow, ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
            }
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                INSERT INTO "RatelDeskConnectors"
                    ("TenantId", "Id", "OwnerPrincipalId", "ConfigurationJson", "ProtectedCredential", "AuthenticationJson",
                     "ReadinessJson", "Revision", "RowVersion", "CredentialRevision")
                VALUES (23, {{Guid.NewGuid()}}, {{PairingBusinessAuthorityFixture.Administrator}}, '"malformed legacy configuration"'::jsonb,
                    'old-protected-outbound', '{"Mode":2,"ManagedLinkId":"old"}'::jsonb, '{}'::jsonb, 1, 1, 0)
                """);
        }
        await db.SaveChangesAsync();
        if (upgrade)
        {
            // Seed the deployed request schema before upgrading; the current EF model
            // also writes protection columns that do not exist in this prior schema.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Requests" ("SourceSystem", "TargetClientIdentity", "RundeckJobDefinitionId", "Status", "Logs", "CreatedAtUtc", "UpdatedAtUtc")
                VALUES ('preserved-business-history', 'retained-agent', 'retained-job', 'completed', ARRAY[]::text[], CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
                """);
            await SeedLegacyAttemptsAsync(connection);
        }
        await db.Database.MigrateAsync(); db.ChangeTracker.Clear();
        Assert.Equal(installation, (await db.Set<InstallationIdentityRecord>().SingleAsync()).InstanceId);
        Assert.Equal(producer, (await db.FlowRuntimeIdentity.SingleAsync()).SourceInstanceId);
        Assert.Equal("preserved-protected-key", (await db.Set<ServiceSigningKey>().SingleAsync()).ProtectedPrivateKey);
        Assert.NotNull(await credentialService.VerifyAsync(unrelated.Secret, IntegrationCredentialPurpose.Api));
        Assert.Equal("preserved-business-history", (await db.Requests.SingleAsync()).SourceSystem);
        Assert.Empty(await db.Set<SystemPairRecord>().ToArrayAsync());
        Assert.Empty(await db.Set<PairingConnectionRecord>().ToArrayAsync());
        if (upgrade)
        {
            Assert.All(await db.Set<ServicePrincipalRegistration>().ToArrayAsync(), x => Assert.Equal("revoked", x.Status));
            Assert.All(await db.Set<ServicePrincipalSecret>().ToArrayAsync(), x => Assert.Equal("revoked", x.Status));
            var connector = await db.RatelDeskConnectors.SingleAsync(); Assert.Null(connector.ProtectedCredential); Assert.Null(connector.AuthenticationJson); Assert.Null(connector.ReadinessJson);
            using var config = System.Text.Json.JsonDocument.Parse(connector.ConfigurationJson); Assert.False(config.RootElement.GetProperty("Enabled").GetBoolean());
        }
        await using var sql = new NpgsqlConnection(connection); await sql.OpenAsync();
        await using var tables = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema='public' AND table_name IN ('ServiceLinkAttempts','ServiceLinkOperations','ServiceLinkRotations','ServiceLinkVerificationReceipts','M2MConnectivitySettings')", sql);
        Assert.Equal(0L, Convert.ToInt64(await tables.ExecuteScalarAsync()));
    }
    private static async Task SeedLegacyAttemptsAsync(string connection)
    {
        await using var sql = new NpgsqlConnection(connection); await sql.OpenAsync();
        await using var columns = new NpgsqlCommand("SELECT column_name,data_type FROM information_schema.columns WHERE table_schema='public' AND table_name='ServiceLinkAttempts' AND is_nullable='NO' ORDER BY ordinal_position", sql);
        var fields = new List<(string Name, string Type)>(); await using (var reader = await columns.ExecuteReaderAsync()) while (await reader.ReadAsync()) fields.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var status in new[] { "active", "awaiting_approval", "failed", "malformed" })
        {
            var names = string.Join(',', fields.Select(x => '"' + x.Name + '"')); var values = string.Join(',', fields.Select((_, i) => "@v" + i));
            await using var insert = new NpgsqlCommand($"INSERT INTO \"ServiceLinkAttempts\" ({names}) VALUES ({values})", sql);
            for (var i = 0; i < fields.Count; i++)
            {
                var field = fields[i]; object value = field.Type switch { "boolean" => false, "bigint" => 0L, "integer" => 0, _ => "" };
                if (field.Name == "AttemptId") value = "legacy-" + status;
                if (field.Name == "LifecycleState") value = status;
                if (field.Name == "DescriptorJson") value = status == "malformed" ? "{invalid-json" : "{}";
                insert.Parameters.AddWithValue("v" + i, value);
            }
            await insert.ExecuteNonQueryAsync();
        }
    }
}
