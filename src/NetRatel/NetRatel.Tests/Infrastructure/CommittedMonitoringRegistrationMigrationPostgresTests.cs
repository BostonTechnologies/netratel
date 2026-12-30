using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

// Extends the existing provider migration class and fixture. These are schema/history
// regressions; passive fixtures do not prove physical telemetry or execute a Flow.
public sealed partial class CommittedConnectionOwnershipMigrationPostgresTests
{
    private const string PrecedingOwnerMigration = "20261006174907_AddCommittedConnectionOwnership";
    private const string HistoricalMonitoringMigration = "20261002195600_AddMonitoringRuntime";
    private const string CommittedRegistrationMigration = "20261006182927_AddCommittedMonitoringRegistration";
    private const string HistoricalConnectorMigration = "20261002200000_AddRatelDeskConnectors";
    private const string ReceiverEvidenceMigration = "20261006195456_AddFlowReceiverEvidence";
    private const string NativeRefreshExchangeMigration = "20261007120000_AddNativeRefreshExchange";
    private const string Preceding151Sha256 = "d254a6270c98f16886e0d9b25d102f0fec71ad1f507fd2db527ec34ec1379726";
    private const string Preceding148Sha256 = "9877f2b6ba9bcc678da0d248aa903f262dbe9ef4f1459e3e7958742e227938c4";
    private static readonly string[] MonitoringTables =
    [
        "MonitoringAudits", "MonitoringBypasses", "MonitoringEvidenceStreams", "MonitoringEvents",
        "MonitoringFlowOutbox", "MonitoringGroups", "MonitoringOccurrences", "MonitoringRules",
        "MonitoringSeries", "MonitoringTenantConfigurations"
    ];
    private static readonly string[] RegistrationTables =
    [ "MonitoringEvidenceRegistrationAttempts", "MonitoringEvidenceRegistrationCounters" ];

    [Fact]
    public async Task True_preceding_owner_upgrade_applies_both_pending_monitoring_ids_and_preserves_all_prior_rows()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = budget.Token;
        var prior = await PreparePreceding148Async(ct);
        await using var connection = new NpgsqlConnection(prior.Database);
        await connection.OpenAsync(ct);

        // This database was created with the captured preceding assembly's full SQL.
        // Migrate(owner) with this assembly would already install lower-ID Monitoring and Flow.
        await MigrateAsync(prior.Database, prior.Plan.CurrentMigration, ct);

        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await AssertPrior148Async(connection, prior, ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        await AssertDefaultsAsync(connection, ct);
        foreach (var table in MonitoringTables.Concat(RegistrationTables))
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", connection);
            ((long)(await count.ExecuteScalarAsync(ct))!).Should().Be(0,
                "schema upgrade must not backfill monitoring evidence or registration authority from the real owner or legacy cache");
        }

        var fresh = await _fixture.CreateDatabaseAsync(ct);
        await MigrateAsync(fresh, prior.Plan.CurrentMigration, ct);
        await AssertCurrentModelAsync(fresh, prior.Plan, ct);
        await using var freshConnection = new NpgsqlConnection(fresh);
        await freshConnection.OpenAsync(ct);
        (await CompleteSchemaAsync(freshConnection, ct)).Should().Equal(await CompleteSchemaAsync(connection, ct),
            "true preceding148 upgrade and fresh current creation must produce the same complete public schema");
        var freshGuards = await GuardDefinitionsAsync(freshConnection, ct);
        foreach (var function in GuardFunctions)
            freshGuards[function].Should().Equal(prior.GuardDefinitions[function]);
    }

    [Fact]
    public async Task Incremental_registration_down_and_reupgrade_keep_lower_monitoring_data_history_and_real_owner_guards()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = budget.Token;
        var prior = await PreparePreceding148Async(ct);
        await using var connection = new NpgsqlConnection(prior.Database);
        await connection.OpenAsync(ct);
        await MigrateAsync(prior.Database, prior.Plan.CurrentMigration, ct);
        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await SeedPassiveMonitoringAsync(connection, prior.History, ct);
        await AssertRegistrationDeltaAsync(connection, prior.History, ct);
        var firstSchema = await CompleteSchemaAsync(connection, ct);
        var retainedIds = prior.Plan.CurrentMigrationIds.Where(id => id != CommittedRegistrationMigration &&
            id != ReceiverEvidenceMigration && id != NativeRefreshExchangeMigration).ToArray();
        var retainedHistory = await MigrationHistorySnapshotAsync(connection, retainedIds, ct);
        var monitoring = MonitoringTables.Select(table => new HistoricalTable(table,
            table == "MonitoringEvidenceStreams" ? ["CommittedRegistrationOrdinal"] : [])).ToArray();
        var monitoringRows = await HistoricalSnapshotsAsync(connection, monitoring, ct);

        // The newer receiver and registration migrations are removed. Lower-ID Monitoring, Flow
        // and Connector remain installed below the owner; the original registration intent remains unchanged.
        await MigrateAsync(prior.Database, PrecedingOwnerMigration, ct);

        (await AppliedAsync(prior.Database, ct)).Should().Equal(retainedIds);
        (await MigrationHistorySnapshotAsync(connection, retainedIds, ct)).Should().Equal(retainedHistory);
        await AssertPrior148Async(connection, prior, ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: false, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        var downRows = await HistoricalSnapshotsAsync(connection, monitoring, ct);
        foreach (var table in monitoring)
            downRows[table.Name].Should().Equal(monitoringRows[table.Name],
                "registration Down removes its delta only, retaining every original lower-ID Monitoring field and JSON value");

        await MigrateAsync(prior.Database, prior.Plan.CurrentMigration, ct);

        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await AssertPrior148Async(connection, prior, ct);
        var restoredRows = await HistoricalSnapshotsAsync(connection, monitoring, ct);
        foreach (var table in monitoring)
            restoredRows[table.Name].Should().Equal(monitoringRows[table.Name]);
        (await CompleteSchemaAsync(connection, ct)).Should().Equal(firstSchema,
            "re-Up reinstalls the exact registration columns, defaults, CHECKs and indexes");
        await AssertRegistrationDeltaAsync(connection, prior.History, ct);
    }

    private sealed record Preceding148(string Database, MigrationPlan Plan, HistoricalRows History,
        HistoricalTable[] Tables, IReadOnlyDictionary<string, byte[]> Rows, byte[] MigrationHistory,
        IReadOnlyDictionary<string, byte[]> GuardDefinitions);

    private async Task<Preceding148> PreparePreceding148Async(CancellationToken ct)
    {
        var preceding = await ReadBaselineAsync("Current148.sql", Preceding148Sha256, 68, ct);
        var services = await ReadBaselineAsync("HistoricalServices.sql", ServicesSha256, 67, ct);
        preceding.MigrationIds.Should().Equal(services.MigrationIds.Append(PrecedingOwnerMigration));
        var database = await _fixture.CreateDatabaseAsync(ct);
        await ApplyBaselineAsync(database, preceding, ct);
        var plan = CurrentPlan(database, services);
        (await AppliedAsync(database, ct)).Should().Equal(preceding.MigrationIds);
        await using (var db = Context(database))
            (await db.Database.GetPendingMigrationsAsync(ct)).Should().Equal(
                [HistoricalMonitoringMigration, FlowPreceding149PendingMigration, HistoricalConnectorMigration,
                 CommittedRegistrationMigration, ReceiverEvidenceMigration, NativeRefreshExchangeMigration,
                 PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                 HistoricalMetricsMigration, ProtectSecretValuesMigration, .. TenantSecretVaultPostgresTests.MigrationIds,
                 ManagedJobRunAsGrantsMigration, RecurringJobSchedulesMigration, IncidentDeliveryRecoveryMigration,
                 AddSensorsMigration, AddSensorClientTestsMigration, AddRemoteSupportV3LifecycleMigration, RecordFlowPublicationProvenanceMigration,
                 AddAttendedRemoteSupportV3ControllerMigration, AddAttendedRemoteSupportSettingsMigration,
                 AddRemoteSupportV3ManagedDesktopEnrollmentMigration,
                 AddRemoteSupportSessionLimitsMigration, AddRemoteSupportV3RelayEdgesMigration, ScopeCanonicalScriptLibraryMigration,
                 RatelDeskReadinessReconciliationMigration, AddJobDetailedDescriptionMigration, AddTenantJobRetentionMigration,
                 AddMcpRecurringJobAdmissionMigration,
                 AddManagedRemoteAccessMigration, QueueSoftwareInventoryMigration,
                 AddIncidentReportLibraryMigration, AddSensorFlowAuthorityMigration, PairingRecoveryMigration,
                 TenantRemoteSupportExtensionsMigration, GatewayCapabilityLeasesMigration,
                 GatewayBrowserTerminalRoutesMigration, GatewayCapabilityReadinessMigration, GatewayLogCapabilityMigration],
                "the lower-ID Monitoring, Flow and Connector migrations plus registration and receiver are genuinely unapplied on the authentic preceding schema");
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(ct);
        await AssertMonitoringPresenceAsync(connection, present: false, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        var history = await SeedHistoricalRowsAsync(connection, preceding.MigrationIds, hasServices: true, ct);
        // SQL seeds only passive legacy data. Actual authority is minted by the same
        // production admission and first-heartbeat transaction used by current ingress.
        await using (var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(database))
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
            .AddNetRatelClientServicesPersistence().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        {
            var store = provider.GetRequiredService<IClientConnectionEpochStore>();
            var now = DateTimeOffset.UtcNow;
            var reservation = await store.ReserveAsync(new(new(history.TenantId, history.AgentId), Guid.NewGuid(),
                Guid.NewGuid(), 500, now, now.AddSeconds(30), now.AddMinutes(10),
                new("migration-owner", ["presence"], new string('a', 64))), ct);
            reservation.Disposition.Should().Be(OwnershipDisposition.Accepted);
            var accepted = await store.CommitAsync(reservation.Reservation!,
                new(reservation.Reservation!.Owner, 1, DateTimeOffset.UtcNow), ct);
            accepted.Disposition.Should().Be(OwnershipDisposition.Accepted);
            accepted.Current!.AcceptanceGuardAtUtc.Should().NotBeNull();
            accepted.Current.Owner.Should().Be(reservation.Reservation.Owner);
            accepted.Current.IsEffective(DateTimeOffset.UtcNow).Should().BeTrue();
        }
        var tables = new List<HistoricalTable>();
        await using (var query = new NpgsqlCommand("SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname='public' AND tablename<>'__EFMigrationsHistory' ORDER BY tablename COLLATE \"C\"", connection))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) tables.Add(new(reader.GetString(0), []));
        return new(database, plan, history, tables.ToArray(), await HistoricalSnapshotsAsync(connection, tables, ct),
            await MigrationHistorySnapshotAsync(connection, preceding.MigrationIds, ct), await GuardDefinitionsAsync(connection, ct));
    }

    private static async Task AssertPrior148Async(NpgsqlConnection connection, Preceding148 prior, CancellationToken ct)
    {
        var rows = await HistoricalSnapshotsAsync(connection, prior.Tables, ct);
        foreach (var table in prior.Tables)
            rows[table.Name].Should().Equal(prior.Rows[table.Name],
                "all original preceding148 fields, raw JSON, admission bodies, owner guards and cache/Job rows must survive unchanged");
        (await MigrationHistorySnapshotAsync(connection, prior.History.MigrationIds, ct)).Should().Equal(prior.MigrationHistory);
        var guards = await GuardDefinitionsAsync(connection, ct);
        foreach (var function in GuardFunctions) guards[function].Should().Equal(prior.GuardDefinitions[function]);
    }

    private static async Task AssertMonitoringPresenceAsync(NpgsqlConnection connection, bool present, CancellationToken ct)
    {
        foreach (var table in MonitoringTables)
        {
            await using var query = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
            query.Parameters.AddWithValue("table", $"public.\"{table}\"");
            ((bool)(await query.ExecuteScalarAsync(ct))!).Should().Be(present);
        }
    }

    private static async Task AssertRegistrationPresenceAsync(NpgsqlConnection connection, bool present, CancellationToken ct)
    {
        foreach (var table in RegistrationTables)
        {
            await using var query = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
            query.Parameters.AddWithValue("table", $"public.\"{table}\"");
            ((bool)(await query.ExecuteScalarAsync(ct))!).Should().Be(present);
        }
        await using var column = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns WHERE table_schema='public'
              AND table_name='MonitoringEvidenceStreams' AND column_name='CommittedRegistrationOrdinal'
            """, connection);
        ((long)(await column.ExecuteScalarAsync(ct))!).Should().Be(present ? 1 : 0);
    }

    private static async Task SeedPassiveMonitoringAsync(NpgsqlConnection connection, HistoricalRows history, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO "MonitoringTenantConfigurations" VALUES (@tenant,1);
            INSERT INTO "MonitoringRules" VALUES (@tenant,@rule,1,'{"legacyUnknownRule":{"keep":true}}');
            INSERT INTO "MonitoringGroups" VALUES (@tenant,@group,1,'{"legacyUnknownGroup":[1,null,true]}');
            INSERT INTO "MonitoringBypasses" VALUES (@tenant,@bypass,NULL,'{"legacyUnknownBypass":"kept"}');
            INSERT INTO "MonitoringEvidenceStreams" ("TenantId","AgentId","ConnectionId","ConnectionEpoch","EvidenceStreamId","Active","RegisteredAtUtc","Revision")
            VALUES (@tenant,@agent,@connection,500,@stream,FALSE,@at,1);
            INSERT INTO "MonitoringOccurrences" VALUES (@occurrence,@tenant,@rule,@agent,'cpu',@event,@at,@at,'{"legacyUnknownOccurrence":"kept"}');
            INSERT INTO "MonitoringEvents" VALUES (@event,@tenant,@occurrence,@at,'{"legacyUnknownEvent":"kept"}');
            INSERT INTO "MonitoringSeries" VALUES (@tenant,@rule,@agent,'cpu',1,4,0,NULL,@occurrence,FALSE,FALSE,'{"legacyUnknownState":{"keep":true}}',@at);
            INSERT INTO "MonitoringFlowOutbox" ("OutboxId","TenantId","OccurrenceId","EventId","StableFlowDispatchKey","IntentJson","Status","CreatedAtUtc","Attempts","LeaseFence")
            VALUES (@outbox,@tenant,@occurrence,@event,'migration-passive','{"legacyUnknownIntent":"kept"}',6,@at,0,0);
            INSERT INTO "MonitoringAudits" VALUES (@audit,@tenant,'migration',@rule,'fixture',@operator,'passive migration fixture',@at,1,'{"legacyUnknownAudit":"kept"}');
            """, connection);
        Add(command, ("tenant", history.TenantId), ("agent", history.AgentId), ("rule", Guid.NewGuid()),
            ("group", Guid.NewGuid()), ("bypass", Guid.NewGuid()), ("connection", Guid.NewGuid()), ("stream", Guid.NewGuid()),
            ("occurrence", Guid.NewGuid()), ("event", Guid.NewGuid()), ("outbox", Guid.NewGuid()), ("audit", Guid.NewGuid()),
            ("operator", Guid.NewGuid()), ("at", new DateTimeOffset(2026,10,5,12,0,0,TimeSpan.Zero)));
        (await command.ExecuteNonQueryAsync(ct)).Should().Be(10);
    }

    private static async Task AssertRegistrationDeltaAsync(NpgsqlConnection connection, HistoricalRows history, CancellationToken ct)
    {
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await using (var defaults = new NpgsqlCommand("""
            SELECT "CommittedRegistrationOrdinal" FROM "MonitoringEvidenceStreams" WHERE "TenantId"=@tenant AND "AgentId"=@agent
            """, connection))
        {
            Add(defaults, ("tenant", history.TenantId), ("agent", history.AgentId));
            ((long)(await defaults.ExecuteScalarAsync(ct))!).Should().Be(0);
        }
        await using (var checks = new NpgsqlCommand("""
            SELECT conname FROM pg_catalog.pg_constraint WHERE connamespace='public'::regnamespace AND contype='c' AND convalidated
              AND conname=ANY(@names) ORDER BY conname COLLATE "C"
            """, connection))
        {
            var names = new[] { "CK_MonitoringEvidenceRegistrationAttempts_Shape", "CK_MonitoringEvidenceRegistrationCounters_Identity", "CK_MonitoringEvidenceStreams_Ordinal" };
            checks.Parameters.AddWithValue("names", names);
            var actual = new List<string>();
            await using var reader = await checks.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) actual.Add(reader.GetString(0));
            actual.Should().Equal(names.Order(StringComparer.Ordinal));
        }
        await using (var indexes = new NpgsqlCommand("""
            SELECT count(*) FROM pg_catalog.pg_indexes WHERE schemaname='public' AND tablename='MonitoringEvidenceRegistrationAttempts'
              AND indexname=ANY(@names)
            """, connection))
        {
            indexes.Parameters.AddWithValue("names", new[] { "IX_MonitoringEvidenceRegistrationAttempts_RetainUntilUtc", "IX_MonitoringEvidenceRegistrationAttempts_TenantId_AgentId_Reg~" });
            ((long)(await indexes.ExecuteScalarAsync(ct))!).Should().Be(2);
        }
        await using (var counter = new NpgsqlCommand("""
            INSERT INTO "MonitoringEvidenceRegistrationCounters" ("TenantId","AgentId") VALUES (@tenant,@agent)
            RETURNING "LastIssuedOrdinal"
            """, connection))
        {
            Add(counter, ("tenant", history.TenantId), ("agent", history.AgentId));
            ((long)(await counter.ExecuteScalarAsync(ct))!).Should().Be(0);
        }
        foreach (var sql in new[]
        {
            "UPDATE \"MonitoringEvidenceStreams\" SET \"CommittedRegistrationOrdinal\"=-1 WHERE \"TenantId\"=@tenant AND \"AgentId\"=@agent",
            "UPDATE \"MonitoringEvidenceRegistrationCounters\" SET \"LastIssuedOrdinal\"=-1 WHERE \"TenantId\"=@tenant AND \"AgentId\"=@agent",
            "INSERT INTO \"MonitoringEvidenceRegistrationAttempts\" VALUES (@tenant,@agent,@registration,@connection,1,1,0,@at,@expires,@retain)"
        }) await AssertRejectedRegistrationAsync(connection, history, sql, PostgresErrorCodes.CheckViolation, ct);
        const string attemptSql = "INSERT INTO \"MonitoringEvidenceRegistrationAttempts\" VALUES (@tenant,@agent,@registration,@connection,1,1,3,@at,@expires,@retain)";
        await using (var attempt = RegistrationCommand(connection, history, attemptSql))
            (await attempt.ExecuteNonQueryAsync(ct)).Should().Be(1);
        await AssertRejectedRegistrationAsync(connection, history, attemptSql, PostgresErrorCodes.UniqueViolation, ct);
    }

    private static NpgsqlCommand RegistrationCommand(NpgsqlConnection connection, HistoricalRows history, string sql)
    {
        var command = new NpgsqlCommand(sql, connection);
        var at = new DateTimeOffset(2026,10,5,12,0,0,TimeSpan.Zero);
        Add(command, ("tenant", history.TenantId), ("agent", history.AgentId), ("registration", Guid.NewGuid()),
            ("connection", Guid.NewGuid()), ("at", at), ("expires", at.AddSeconds(5)), ("retain", at.AddSeconds(10)));
        return command;
    }
    private static async Task AssertRejectedRegistrationAsync(NpgsqlConnection connection, HistoricalRows history,
        string sql, string expectedSqlState, CancellationToken ct)
    {
        await using var command = RegistrationCommand(connection, history, sql);
        var exception = await Assert.ThrowsAsync<PostgresException>(async () => { await command.ExecuteNonQueryAsync(ct); });
        exception.SqlState.Should().Be(expectedSqlState);
    }

    private static async Task<byte[]> CompleteSchemaAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT convert_to(jsonb_build_object(
              'columns',(SELECT jsonb_agg(jsonb_build_array(table_name,column_name,data_type,udt_name,is_nullable,column_default,numeric_precision,numeric_scale,character_maximum_length)
                ORDER BY table_name COLLATE "C",column_name COLLATE "C") FROM information_schema.columns WHERE table_schema='public'),
              'constraints',(SELECT jsonb_agg(jsonb_build_array(rel.relname,con.conname,con.contype,pg_get_constraintdef(con.oid),con.condeferrable,con.condeferred)
                ORDER BY rel.relname COLLATE "C",con.conname COLLATE "C") FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class rel ON rel.oid=con.conrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid=rel.relnamespace WHERE ns.nspname='public'),
              'indexes',(SELECT jsonb_agg(jsonb_build_array(tablename,indexname,indexdef) ORDER BY tablename COLLATE "C",indexname COLLATE "C")
                FROM pg_catalog.pg_indexes WHERE schemaname='public')
            )::text,'UTF8')
            """, connection);
        return (byte[])(await command.ExecuteScalarAsync(ct))!;
    }

    private const string FlowPreceding149Sha256 = "089d2a4a6d04235ad2d91a16f3dfe26cce103e63613f7adde740aa233d4e71eb";
    private const string FlowPreceding149PendingMigration = "20261002195852_AddDurableFlows";
    private static readonly string[] FlowPreceding149FlowTables =
    [ "FlowDefinitions", "FlowVersions", "FlowRuns", "FlowActions", "FlowAudits", "FlowRuntimeIdentity" ];

    [Fact]
    public async Task True_preceding14970_upgrade_applies_pending_flow_and_preserves_all_prior_rows_and_guards()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = budget.Token;
        var prior = await PrepareFlowPreceding149Async(ct);
        await using var connection = new NpgsqlConnection(prior.Database);
        await connection.OpenAsync(ct);

        // Apply the genuine pending lower-ID Flow migration to the captured 70-ID
        // predecessor. Migrate(owner/current) cannot manufacture this predecessor.
        await MigrateAsync(prior.Database, prior.Plan.CurrentMigration, ct);

        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await AssertFlowPreceding149PreservedAsync(connection, prior, ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        await AssertDefaultsAsync(connection, ct);
        foreach (var table in FlowPreceding149FlowTables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", connection);
            ((long)(await count.ExecuteScalarAsync(ct))!).Should().Be(0,
                "schema upgrade must not manufacture Flow definitions, execution history or runtime identity from the prior owner and Monitoring data");
        }

        var fresh = await _fixture.CreateDatabaseAsync(ct);
        await MigrateAsync(fresh, prior.Plan.CurrentMigration, ct);
        await AssertCurrentModelAsync(fresh, prior.Plan, ct);
        await using var freshConnection = new NpgsqlConnection(fresh);
        await freshConnection.OpenAsync(ct);
        await AssertGuardsAsync(freshConnection, present: true, ct);
        await AssertDefaultsAsync(freshConnection, ct);
        (await CompleteSchemaAsync(freshConnection, ct)).Should().Equal(await CompleteSchemaAsync(connection, ct),
            "authentic preceding149 upgrade and fresh current creation must produce the same public columns, constraints and indexes");
        var freshGuards = await GuardDefinitionsAsync(freshConnection, ct);
        foreach (var function in GuardFunctions)
            freshGuards[function].Should().Equal(prior.GuardDefinitions[function]);
    }

    private sealed record FlowPreceding149(string Database, MigrationPlan Plan, HistoricalRows History,
        HistoricalTable[] Tables, IReadOnlyDictionary<string, byte[]> Rows, byte[] MigrationHistory,
        IReadOnlyDictionary<string, byte[]> GuardDefinitions);

    private async Task<FlowPreceding149> PrepareFlowPreceding149Async(CancellationToken ct)
    {
        var preceding = await ReadBaselineAsync("Current14970.sql", FlowPreceding149Sha256, 70, ct);
        var services = await ReadBaselineAsync("HistoricalServices.sql", ServicesSha256, 67, ct);
        preceding.MigrationIds.Should().Equal(services.MigrationIds.Append(HistoricalMonitoringMigration)
            .Append(PrecedingOwnerMigration).Append(CommittedRegistrationMigration).Order(StringComparer.Ordinal));
        var database = await _fixture.CreateDatabaseAsync(ct);
        await ApplyBaselineAsync(database, preceding, ct);
        var plan = CurrentPlan(database, services);
        plan.CurrentMigrationIds.Should().Equal(preceding.MigrationIds.Append(FlowPreceding149PendingMigration)
            .Append(HistoricalConnectorMigration).Append(ReceiverEvidenceMigration).Append(NativeRefreshExchangeMigration).Order(StringComparer.Ordinal));
        (await AppliedAsync(database, ct)).Should().Equal(preceding.MigrationIds);
        await using (var db = Context(database))
            (await db.Database.GetPendingMigrationsAsync(ct)).Should().Equal(
                [FlowPreceding149PendingMigration, HistoricalConnectorMigration, ReceiverEvidenceMigration,
                 NativeRefreshExchangeMigration, PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                 HistoricalMetricsMigration, ProtectSecretValuesMigration, .. TenantSecretVaultPostgresTests.MigrationIds,
                 ManagedJobRunAsGrantsMigration, RecurringJobSchedulesMigration, IncidentDeliveryRecoveryMigration,
                 AddSensorsMigration, AddSensorClientTestsMigration, AddRemoteSupportV3LifecycleMigration, RecordFlowPublicationProvenanceMigration,
                 AddAttendedRemoteSupportV3ControllerMigration, AddAttendedRemoteSupportSettingsMigration,
                 AddRemoteSupportV3ManagedDesktopEnrollmentMigration,
                 AddRemoteSupportSessionLimitsMigration, AddRemoteSupportV3RelayEdgesMigration, ScopeCanonicalScriptLibraryMigration,
                 RatelDeskReadinessReconciliationMigration, AddJobDetailedDescriptionMigration, AddTenantJobRetentionMigration,
                 AddMcpRecurringJobAdmissionMigration,
                 AddManagedRemoteAccessMigration, QueueSoftwareInventoryMigration,
                 AddIncidentReportLibraryMigration, AddSensorFlowAuthorityMigration, PairingRecoveryMigration,
                 TenantRemoteSupportExtensionsMigration, GatewayCapabilityLeasesMigration,
                 GatewayBrowserTerminalRoutesMigration, GatewayCapabilityReadinessMigration, GatewayLogCapabilityMigration],
                "retained lower-ID Flow and Connector plus genuine receiver are unapplied on authentic current149");
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        foreach (var table in FlowPreceding149FlowTables)
        {
            await using var absent = new NpgsqlCommand("SELECT to_regclass(@table) IS NULL", connection);
            absent.Parameters.AddWithValue("table", $"public.\"{table}\"");
            ((bool)(await absent.ExecuteScalarAsync(ct))!).Should().BeTrue();
        }
        var history = await SeedHistoricalRowsAsync(connection, preceding.MigrationIds, hasServices: true, ct);
        await SeedPassiveMonitoringAsync(connection, history, ct);
        await AssertRegistrationDeltaAsync(connection, history, ct);

        // These legacy/Monitoring/registration rows are passive migration fixtures.
        // Authority comes only from production reservation and first-heartbeat commit.
        await using (var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(database))
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
            .AddNetRatelClientServicesPersistence().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        {
            var store = provider.GetRequiredService<IClientConnectionEpochStore>();
            var now = DateTimeOffset.UtcNow;
            var reservation = await store.ReserveAsync(new(new(history.TenantId, history.AgentId), Guid.NewGuid(),
                Guid.NewGuid(), 500, now, now.AddSeconds(30), now.AddMinutes(10),
                new("migration-owner", ["presence"], new string('a', 64))), ct);
            reservation.Disposition.Should().Be(OwnershipDisposition.Accepted);
            var accepted = await store.CommitAsync(reservation.Reservation!,
                new(reservation.Reservation!.Owner, 1, DateTimeOffset.UtcNow), ct);
            accepted.Disposition.Should().Be(OwnershipDisposition.Accepted);
            accepted.Current!.AcceptanceGuardAtUtc.Should().NotBeNull();
            accepted.Current.Owner.Should().Be(reservation.Reservation.Owner);
            accepted.Current.IsEffective(DateTimeOffset.UtcNow).Should().BeTrue();
        }
        var tables = new List<HistoricalTable>();
        await using (var query = new NpgsqlCommand("SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname='public' AND tablename<>'__EFMigrationsHistory' ORDER BY tablename COLLATE \"C\"", connection))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) tables.Add(new(reader.GetString(0), []));
        return new(database, plan, history, tables.ToArray(), await HistoricalSnapshotsAsync(connection, tables, ct),
            await MigrationHistorySnapshotAsync(connection, preceding.MigrationIds, ct), await GuardDefinitionsAsync(connection, ct));
    }

    private static async Task AssertFlowPreceding149PreservedAsync(NpgsqlConnection connection,
        FlowPreceding149 prior, CancellationToken ct)
    {
        var rows = await HistoricalSnapshotsAsync(connection, prior.Tables, ct);
        foreach (var table in prior.Tables)
            rows[table.Name].Should().Equal(prior.Rows[table.Name],
                "all original current149 columns, raw JSON, registration data, owner/admission bodies and cache/Job rows must survive unchanged");
        (await MigrationHistorySnapshotAsync(connection, prior.History.MigrationIds, ct)).Should().Equal(prior.MigrationHistory,
            "all 70 genuine preceding migration IDs and ProductVersion values must survive unchanged");
        var guards = await GuardDefinitionsAsync(connection, ct);
        foreach (var function in GuardFunctions)
            guards[function].Should().Equal(prior.GuardDefinitions[function]);
    }

    private const string ScopedFlowDownResource = "HistoricalFlowOnlyDown.sql";
    private const string ScopedFlowUpResource = "HistoricalFlowOnlyUp.sql";
    private const string ScopedFlowDownSha256 = "0e9ac4b60628485d2c4739bf0795ac782a4ffdd3db69e14c29418cf4990ff695";
    private const string ScopedFlowUpSha256 = "24247e04ba45bd23ecd306b645e6dfff8c75d6bed899ab9d2ae768301c027f49";
    private static readonly string[] ScopedFlowTables =
    [ "FlowActions", "FlowAudits", "FlowRuntimeIdentity", "FlowRuns", "FlowVersions", "FlowDefinitions" ];
    private static readonly string[] ScopedFlowFunctions =
    [ "netratel_flow_event_immutable", "netratel_flow_action_immutable", "netratel_flow_version_immutable" ];

    [Fact]
    public async Task Scoped_historical_flow_down_and_up_preserve_newer_owner_registration_rows_history_and_guards()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = budget.Token;
        var down = await ReadScopedFlowRangeAsync(ScopedFlowDownResource, ScopedFlowDownSha256, down: true, ct);
        var up = await ReadScopedFlowRangeAsync(ScopedFlowUpResource, ScopedFlowUpSha256, down: false, ct);
        // Use the genuine preceding151 assembly's 71-ID full SQL. Current Migrate(owner/
        // registration) would also install the lower Connector ID, and receiver's FK
        // cannot remain installed while the historical Flow Down drops FlowActions.
        var prior = await PreparePreceding151Async(populateFlow: false, ct);
        await using var connection = new NpgsqlConnection(prior.Database);
        await connection.OpenAsync(ct);
        var currentSchema = await CompleteSchemaAsync(connection, ct);
        var precedingBaseline = await ReadBaselineAsync("Current14970.sql", FlowPreceding149Sha256, 70, ct);
        var precedingDatabase = await _fixture.CreateDatabaseAsync(ct);
        await ApplyBaselineAsync(precedingDatabase, precedingBaseline, ct);
        await using var precedingConnection = new NpgsqlConnection(precedingDatabase);
        await precedingConnection.OpenAsync(ct);
        var precedingSchema = await CompleteSchemaAsync(precedingConnection, ct);
        await AssertPreceding151MigrationStateAsync(prior.Database, prior, flowPresent: true, ct);
        await AssertPreceding151PreservedAsync(connection, prior, ct);
        await SeedScopedPassiveFlowRowsAsync(prior.Database, prior.History.TenantId, ct);
        await AssertScopedFlowPresenceAsync(connection, present: true, ct);
        await AssertScopedFlowCountsAsync(connection, expected: 1, ct);
        var flowPrograms = await ScopedFlowProgramObjectsAsync(connection, flowOnly: true, ct);
        var retainedPrograms = await ScopedFlowProgramObjectsAsync(connection, flowOnly: false, ct);
        var retainedIds = prior.History.MigrationIds.Where(id => id != FlowPreceding149PendingMigration).ToArray();
        retainedIds.Should().Equal(precedingBaseline.MigrationIds);
        var retainedHistory = await MigrationHistorySnapshotAsync(connection, retainedIds, ct);
        var retainedTables = prior.Tables.Where(table => !ScopedFlowTables.Contains(table.Name, StringComparer.Ordinal)).ToArray();
        var retainedRows = await HistoricalSnapshotsAsync(connection, retainedTables, ct);

        await ApplyScopedFlowRangeAsync(connection, down, ct);

        await AssertPreceding151MigrationStateAsync(prior.Database, prior, flowPresent: false, ct);
        (await MigrationHistorySnapshotAsync(connection, retainedIds, ct)).Should().Equal(retainedHistory);
        await AssertScopedFlowPresenceAsync(connection, present: false, ct);
        (await CompleteSchemaAsync(connection, ct)).Should().Equal(precedingSchema,
            "the scoped historical Flow Down leaves the genuine preceding149 schema intact despite newer installed owner and registration IDs");
        await AssertScopedRetainedRowsAsync(connection, retainedTables, retainedRows, ct);
        await AssertScopedRetainedRowsAsync(connection, retainedTables, prior.Rows, ct);
        (await ScopedFlowProgramObjectsAsync(connection, flowOnly: false, ct)).Should().Equal(retainedPrograms);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        var downGuards = await GuardDefinitionsAsync(connection, ct);
        foreach (var function in GuardFunctions) downGuards[function].Should().Equal(prior.GuardDefinitions[function]);

        await ApplyScopedFlowRangeAsync(connection, up, ct);

        await AssertPreceding151MigrationStateAsync(prior.Database, prior, flowPresent: true, ct);
        await AssertPreceding151PreservedAsync(connection, prior, ct);
        await AssertScopedFlowPresenceAsync(connection, present: true, ct);
        (await CompleteSchemaAsync(connection, ct)).Should().Equal(currentSchema);
        (await ScopedFlowProgramObjectsAsync(connection, flowOnly: true, ct)).Should().Equal(flowPrograms,
            "the exact historical Up reinstalls the same Flow immutability functions and triggers");
        (await ScopedFlowProgramObjectsAsync(connection, flowOnly: false, ct)).Should().Equal(retainedPrograms);
        (await MigrationHistorySnapshotAsync(connection, retainedIds, ct)).Should().Equal(retainedHistory);
        await AssertScopedRetainedRowsAsync(connection, retainedTables, retainedRows, ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        // Historical Down destroys Flow data. Re-Up restores schema and history only.
        await AssertScopedFlowCountsAsync(connection, expected: 0, ct);

        var fresh = await _fixture.CreateDatabaseAsync(ct);
        var freshBaseline = await ReadBaselineAsync("Current15171.sql", Preceding151Sha256, 71, ct);
        await ApplyBaselineAsync(fresh, freshBaseline, ct);
        await AssertPreceding151MigrationStateAsync(fresh, prior, flowPresent: true, ct);
        await using var freshConnection = new NpgsqlConnection(fresh);
        await freshConnection.OpenAsync(ct);
        (await CompleteSchemaAsync(freshConnection, ct)).Should().Equal(currentSchema);
        (await ScopedFlowProgramObjectsAsync(freshConnection, flowOnly: true, ct)).Should().Equal(flowPrograms);
    }

    private static async Task<string> ReadScopedFlowRangeAsync(string resource, string expectedSha256, bool down, CancellationToken ct)
    {
        if (expectedSha256.StartsWith("PENDING_", StringComparison.Ordinal))
            throw new InvalidOperationException("Bind the genuine compiled-source Flow range capture before running this Fact.");
        await using var stream = typeof(CommittedConnectionOwnershipMigrationPostgresTests).Assembly
            .GetManifestResourceStream(ResourcePrefix + resource)
            ?? throw new InvalidOperationException($"Missing genuine embedded Flow range: {resource}");
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Should().Be(expectedSha256);
        var sql = Encoding.UTF8.GetString(bytes);
        if (sql.Length > 0 && sql[0] == '\uFEFF') sql = sql[1..];
        var inserts = Regex.Matches(sql,
            """INSERT INTO "__EFMigrationsHistory" \("MigrationId", "ProductVersion"\)\s*VALUES \('([^']+)', '([^']+)'\);""");
        var deletes = Regex.Matches(sql,
            """DELETE FROM "__EFMigrationsHistory"\s+WHERE "MigrationId"\s*=\s*'([^']+)'\s*;""");
        if (down)
        {
            inserts.Should().BeEmpty();
            deletes.Select(match => match.Groups[1].Value).Should().Equal([FlowPreceding149PendingMigration]);
            Regex.Matches(sql, """DROP TABLE "([^"]+)";""")
                .Select(match => match.Groups[1].Value).Should().Equal(ScopedFlowTables);
            Regex.Matches(sql, """DROP FUNCTION(?: IF EXISTS)? (netratel_flow_[a-z_]+)\(\);""")
                .Select(match => match.Groups[1].Value).Should().Equal(ScopedFlowFunctions);
        }
        else
        {
            deletes.Should().BeEmpty();
            inserts.Select(match => match.Groups[1].Value).Should().Equal([FlowPreceding149PendingMigration]);
            inserts.Select(match => match.Groups[2].Value).Should().OnlyContain(version => version == "10.0.12");
        }
        return sql;
    }

    private static async Task ApplyScopedFlowRangeAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        // Execute only the hash-bound genuine EF output, retaining its transaction and
        // history statements; no fixture-authored schema or history mutation is used.
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 180 };
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedScopedPassiveFlowRowsAsync(string database, int tenant, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var definition = Guid.NewGuid();
        var version = Guid.NewGuid();
        var run = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
        // Passive, relationally valid migration rows exercise loss/preservation scope.
        // Use the genuine historical column projection: current EF entities include later AI checkpoint/result
        // columns that must remain absent while these fixtures prove the original Flow Down/Up range.
        // These rows do not claim a connector send, executable graph or physical evidence.
        await using var command = new NpgsqlCommand("""
            INSERT INTO "FlowDefinitions" ("Id","TenantId","Name","Revision","Enabled","DraftJson",
                "PublishedVersionId","PublishedVersionNumber","CreatedAtUtc","UpdatedAtUtc")
            VALUES (@definition,@tenant,'Passive migration definition',1,FALSE,'{"migrationFixture":true}'::jsonb,
                @version,1,@at,@at);
            INSERT INTO "FlowVersions" ("Id","TenantId","FlowId","VersionNumber","GraphJson",
                "ConfigurationHash","PublishedBy","PublishedAtUtc")
            VALUES (@version,@tenant,@definition,1,'{"migrationFixture":true}'::jsonb,
                repeat('a',64),'migration-fixture',@at);
            INSERT INTO "FlowRuns" ("Id","TenantId","FlowId","FlowVersionId","EventId","OccurrenceId",
                "EventJson","EventFingerprint","Status","Fence","Attempts","CreatedAtUtc")
            VALUES (@run,@tenant,@definition,@version,@event,@occurrence,'{"migrationFixture":true}'::jsonb,
                repeat('b',64),0,0,0,@at);
            INSERT INTO "FlowActions" ("RunId","NodeId","TenantId","IdempotencyKey","Status","DraftJson",
                "PreparedJson","ConnectorRevision","SemanticFingerprint","ReceiptJson","LeaseFence","Attempts")
            VALUES (@run,@node,@tenant,@action_key,0,'{"migrationFixture":true}'::jsonb,
                '{"passivePrepared":true}'::jsonb,1,repeat('c',64),'{"passiveReceipt":true}'::jsonb,0,0);
            INSERT INTO "FlowAudits" ("Id","TenantId","FlowId","Revision","ActorId","Operation","AtUtc")
            VALUES (@audit,@tenant,@definition,1,'migration-fixture','passive-schema-fixture',@at);
            INSERT INTO "FlowRuntimeIdentity" ("Id","SourceInstanceId") VALUES (1,@source);
            """, connection, transaction);
        Add(command, ("definition", definition), ("version", version), ("run", run), ("tenant", tenant), ("at", at),
            ("event", Guid.NewGuid()), ("occurrence", Guid.NewGuid()), ("node", Guid.NewGuid()),
            ("action_key", "passive-migration-" + run.ToString("N")), ("audit", Guid.NewGuid()), ("source", Guid.NewGuid()));
        (await command.ExecuteNonQueryAsync(ct)).Should().Be(6);
        await transaction.CommitAsync(ct);
    }

    private static async Task AssertScopedFlowCountsAsync(NpgsqlConnection connection, long expected, CancellationToken ct)
    {
        foreach (var table in ScopedFlowTables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", connection);
            ((long)(await count.ExecuteScalarAsync(ct))!).Should().Be(expected);
        }
    }

    private static async Task AssertScopedFlowPresenceAsync(NpgsqlConnection connection, bool present, CancellationToken ct)
    {
        foreach (var table in ScopedFlowTables)
        {
            await using var query = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
            query.Parameters.AddWithValue("table", $"public.\"{table}\"");
            ((bool)(await query.ExecuteScalarAsync(ct))!).Should().Be(present);
        }
        foreach (var function in ScopedFlowFunctions)
        {
            await using var query = new NpgsqlCommand("SELECT to_regprocedure(@function) IS NOT NULL", connection);
            query.Parameters.AddWithValue("function", "public." + function + "()");
            ((bool)(await query.ExecuteScalarAsync(ct))!).Should().Be(present);
        }
    }

    private static async Task AssertScopedRetainedRowsAsync(NpgsqlConnection connection, HistoricalTable[] tables,
        IReadOnlyDictionary<string, byte[]> expected, CancellationToken ct)
    {
        var actual = await HistoricalSnapshotsAsync(connection, tables, ct);
        foreach (var table in tables)
            actual[table.Name].Should().Equal(expected[table.Name],
                "scoped historical Flow rollback and re-Up must preserve every field of every non-Flow row");
    }

    private static async Task<byte[]> ScopedFlowProgramObjectsAsync(NpgsqlConnection connection, bool flowOnly, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT convert_to(jsonb_build_object(
              'functions',(SELECT jsonb_agg(jsonb_build_array(p.proname,pg_get_function_identity_arguments(p.oid),pg_get_functiondef(p.oid))
                ORDER BY p.proname COLLATE "C",pg_get_function_identity_arguments(p.oid) COLLATE "C")
                FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname='public' AND p.prokind IN ('f','p') AND (p.proname=ANY(@functions))=@flow_only),
              'triggers',(SELECT jsonb_agg(jsonb_build_array(rel.relname,tr.tgname,pg_get_triggerdef(tr.oid),tr.tgenabled)
                ORDER BY rel.relname COLLATE "C",tr.tgname COLLATE "C") FROM pg_catalog.pg_trigger tr
                JOIN pg_catalog.pg_class rel ON rel.oid=tr.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=rel.relnamespace
                WHERE n.nspname='public' AND NOT tr.tgisinternal AND (rel.relname=ANY(@tables))=@flow_only)
            )::text,'UTF8')
            """, connection);
        Add(query, ("functions", ScopedFlowFunctions), ("tables", ScopedFlowTables), ("flow_only", flowOnly));
        return (byte[])(await query.ExecuteScalarAsync(ct))!;
    }

    private sealed record Preceding151(string Database, MigrationPlan Plan, HistoricalRows History,
        HistoricalTable[] Tables, IReadOnlyDictionary<string, byte[]> Rows, byte[] MigrationHistory,
        IReadOnlyDictionary<string, byte[]> GuardDefinitions, byte[] RetainedPrograms);

    private async Task<Preceding151> PreparePreceding151Async(bool populateFlow, CancellationToken ct)
    {
        var preceding = await ReadBaselineAsync("Current15171.sql", Preceding151Sha256, 71, ct);
        var services = await ReadBaselineAsync("HistoricalServices.sql", ServicesSha256, 67, ct);
        preceding.MigrationIds.Should().Equal(services.MigrationIds.Append(HistoricalMonitoringMigration)
            .Append(FlowPreceding149PendingMigration).Append(PrecedingOwnerMigration)
            .Append(CommittedRegistrationMigration).Order(StringComparer.Ordinal));
        var database = await _fixture.CreateDatabaseAsync(ct);
        await ApplyBaselineAsync(database, preceding, ct);
        var plan = CurrentPlan(database, services);
        plan.CurrentMigrationIds.Should().Equal(preceding.MigrationIds.Append(HistoricalConnectorMigration)
            .Append(ReceiverEvidenceMigration).Append(NativeRefreshExchangeMigration).Order(StringComparer.Ordinal));
        (await AppliedAsync(database, ct)).Should().Equal(preceding.MigrationIds);
        await using (var db = Context(database))
            (await db.Database.GetPendingMigrationsAsync(ct)).Should().Equal(
                [HistoricalConnectorMigration, ReceiverEvidenceMigration, NativeRefreshExchangeMigration,
                 PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                 HistoricalMetricsMigration, ProtectSecretValuesMigration, .. TenantSecretVaultPostgresTests.MigrationIds,
                 ManagedJobRunAsGrantsMigration, RecurringJobSchedulesMigration, IncidentDeliveryRecoveryMigration,
                 AddSensorsMigration, AddSensorClientTestsMigration, AddRemoteSupportV3LifecycleMigration, RecordFlowPublicationProvenanceMigration,
                 AddAttendedRemoteSupportV3ControllerMigration, AddAttendedRemoteSupportSettingsMigration,
                 AddRemoteSupportV3ManagedDesktopEnrollmentMigration,
                 AddRemoteSupportSessionLimitsMigration, AddRemoteSupportV3RelayEdgesMigration, ScopeCanonicalScriptLibraryMigration,
                 RatelDeskReadinessReconciliationMigration, AddJobDetailedDescriptionMigration, AddTenantJobRetentionMigration,
                 AddMcpRecurringJobAdmissionMigration,
                 AddManagedRemoteAccessMigration, QueueSoftwareInventoryMigration,
                 AddIncidentReportLibraryMigration, AddSensorFlowAuthorityMigration, PairingRecoveryMigration,
                 TenantRemoteSupportExtensionsMigration, GatewayCapabilityLeasesMigration,
                 GatewayBrowserTerminalRoutesMigration, GatewayCapabilityReadinessMigration, GatewayLogCapabilityMigration]);
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(ct);
        await AssertMonitoringPresenceAsync(connection, present: true, ct);
        await AssertRegistrationPresenceAsync(connection, present: true, ct);
        await AssertGuardsAsync(connection, present: true, ct);
        var history = await SeedHistoricalRowsAsync(connection, preceding.MigrationIds, hasServices: true, ct);
        await SeedPassiveMonitoringAsync(connection, history, ct);
        await AssertRegistrationDeltaAsync(connection, history, ct);
        // These legacy/Monitoring/registration rows are passive migration fixtures.
        // Authority comes only from production reservation and first-heartbeat commit.
        await using (var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(database))
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
            .AddNetRatelClientServicesPersistence().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        {
            var store = provider.GetRequiredService<IClientConnectionEpochStore>();
            var now = DateTimeOffset.UtcNow;
            var reservation = await store.ReserveAsync(new(new(history.TenantId, history.AgentId), Guid.NewGuid(),
                Guid.NewGuid(), 500, now, now.AddSeconds(30), now.AddMinutes(10),
                new("migration-owner", ["presence"], new string('a', 64))), ct);
            reservation.Disposition.Should().Be(OwnershipDisposition.Accepted);
            var accepted = await store.CommitAsync(reservation.Reservation!,
                new(reservation.Reservation!.Owner, 1, DateTimeOffset.UtcNow), ct);
            accepted.Disposition.Should().Be(OwnershipDisposition.Accepted);
            accepted.Current!.AcceptanceGuardAtUtc.Should().NotBeNull();
            accepted.Current.Owner.Should().Be(reservation.Reservation.Owner);
            accepted.Current.IsEffective(DateTimeOffset.UtcNow).Should().BeTrue();
        }
        if (populateFlow) await SeedScopedPassiveFlowRowsAsync(database, history.TenantId, ct);
        var tables = new List<HistoricalTable>();
        await using (var query = new NpgsqlCommand("SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname='public' AND tablename<>'__EFMigrationsHistory' ORDER BY tablename COLLATE \"C\"", connection))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) tables.Add(new(reader.GetString(0), []));
        return new(database, plan, history, tables.ToArray(), await HistoricalSnapshotsAsync(connection, tables, ct),
            await MigrationHistorySnapshotAsync(connection, preceding.MigrationIds, ct),
            await GuardDefinitionsAsync(connection, ct), await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: false, ct));
    }

    private static async Task AssertPreceding151MigrationStateAsync(string database, Preceding151 prior,
        bool flowPresent, CancellationToken ct)
    {
        await using var db = Context(database);
        var expected = flowPresent ? prior.History.MigrationIds : prior.History.MigrationIds
            .Where(id => id != FlowPreceding149PendingMigration).ToArray();
        (await db.Database.GetAppliedMigrationsAsync(ct)).Should().Equal(expected);
        var pending = flowPresent ? new[] { HistoricalConnectorMigration, ReceiverEvidenceMigration, NativeRefreshExchangeMigration,
                PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                HistoricalMetricsMigration, ProtectSecretValuesMigration }
            : new[] { FlowPreceding149PendingMigration, HistoricalConnectorMigration, ReceiverEvidenceMigration, NativeRefreshExchangeMigration,
                PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                HistoricalMetricsMigration, ProtectSecretValuesMigration };
        (await db.Database.GetPendingMigrationsAsync(ct)).Should().Equal(
            pending.Concat(TenantSecretVaultPostgresTests.MigrationIds).Append(ManagedJobRunAsGrantsMigration)
                .Append(RecurringJobSchedulesMigration).Append(IncidentDeliveryRecoveryMigration)
                .Append(AddSensorsMigration).Append(AddSensorClientTestsMigration).Append(AddRemoteSupportV3LifecycleMigration)
                .Append(RecordFlowPublicationProvenanceMigration)
                .Append(AddAttendedRemoteSupportV3ControllerMigration).Append(AddAttendedRemoteSupportSettingsMigration)
                .Append(AddRemoteSupportV3ManagedDesktopEnrollmentMigration)
                .Append(AddRemoteSupportSessionLimitsMigration).Append(AddRemoteSupportV3RelayEdgesMigration)
                .Append(ScopeCanonicalScriptLibraryMigration).Append(RatelDeskReadinessReconciliationMigration)
                .Append(AddJobDetailedDescriptionMigration).Append(AddTenantJobRetentionMigration)
                .Append(AddMcpRecurringJobAdmissionMigration)
                .Append(AddManagedRemoteAccessMigration).Append(QueueSoftwareInventoryMigration)
                .Append(AddIncidentReportLibraryMigration).Append(AddSensorFlowAuthorityMigration).Append(PairingRecoveryMigration)
                .Append(TenantRemoteSupportExtensionsMigration).Append(GatewayCapabilityLeasesMigration)
                .Append(GatewayBrowserTerminalRoutesMigration).Append(GatewayCapabilityReadinessMigration).Append(GatewayLogCapabilityMigration));
        // This checks source/snapshot agreement; this staged schema deliberately has pending IDs.
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    private static async Task AssertPreceding151PreservedAsync(NpgsqlConnection connection, Preceding151 prior,
        CancellationToken ct)
    {
        await AssertScopedRetainedRowsAsync(connection, prior.Tables, prior.Rows, ct);
        (await MigrationHistorySnapshotAsync(connection, prior.History.MigrationIds, ct)).Should().Equal(prior.MigrationHistory);
        var guards = await GuardDefinitionsAsync(connection, ct);
        foreach (var function in GuardFunctions) guards[function].Should().Equal(prior.GuardDefinitions[function]);
        (await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: false, ct)).Should().Equal(prior.RetainedPrograms);
    }

    private const string ReceiverDownResource = "ReceiverEvidenceOnlyDown.sql";
    private const string ReceiverUpResource = "ReceiverEvidenceOnlyUp.sql";
    private const string ReceiverDownSha256 = "a702c2517bf3bfdefedfd4c36a31160e5d70ebce0ab799cf5ae077cbe1285793";
    private const string ReceiverUpSha256 = "9340a0328834ef436d57529d73192246966571720590ff3cb55db905202c4690";

    [Fact]
    public async Task True_preceding_flow_upgrade_and_receiver_only_down_reup_preserve_prior_rows_history_and_guards()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = budget.Token;
        var down = await ReadScopedReceiverRangeAsync(ReceiverDownResource, ReceiverDownSha256, down: true, ct);
        var up = await ReadScopedReceiverRangeAsync(ReceiverUpResource, ReceiverUpSha256, down: false, ct);
        var prior = await PreparePreceding151Async(populateFlow: true, ct);
        prior.Plan.CurrentMigration.Should().Be(NativeRefreshExchangeMigration);
        prior.Plan.CurrentMigrationIds.Should().Equal(prior.History.MigrationIds
            .Append(HistoricalConnectorMigration).Append(ReceiverEvidenceMigration).Append(NativeRefreshExchangeMigration).Order(StringComparer.Ordinal));
        await using var connection = new NpgsqlConnection(prior.Database);
        await connection.OpenAsync(ct);

        await MigrateAsync(prior.Database, prior.Plan.CurrentMigration, ct);

        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await AssertPreceding151PreservedAsync(connection, prior, ct);
        await AssertScopedReceiverSchemaAsync(connection, present: true, ct);
        foreach (var table in new[] { "RatelDeskConnectors", "FlowReceiverEvidence" })
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", connection);
            ((long)(await count.ExecuteScalarAsync(ct))!).Should().Be(0,
                "schema upgrade must not manufacture connector configuration or receiver evidence from prior owner and Flow rows");
        }
        var fullSchema = await CompleteSchemaAsync(connection, ct);
        var receiverPrograms = await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: true, ct);
        var retainedPrograms = await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: false, ct);
        retainedPrograms.Should().Equal(prior.RetainedPrograms);

        await SeedScopedReceiverFixturesAndAssertGuardsAsync(connection, ct);
        HistoricalTable[] connectorBase =
        [ new("RatelDeskConnectors", ["AuthenticationJson", "ReadinessJson"]) ];
        var connectorRows = await HistoricalSnapshotsAsync(connection, connectorBase, ct);
        var retainedIds = prior.Plan.CurrentMigrationIds.Where(id => id != ReceiverEvidenceMigration).ToArray();
        retainedIds.Should().Equal(prior.History.MigrationIds.Append(HistoricalConnectorMigration)
            .Append(NativeRefreshExchangeMigration).Order(StringComparer.Ordinal));
        var retainedHistory = await MigrationHistorySnapshotAsync(connection, retainedIds, ct);

        // Execute only the genuine receiver range. The lower Connector and Flow
        // migrations, their data, and all original owner/Monitoring guards remain.
        await ApplyScopedFlowRangeAsync(connection, down, ct);

        (await AppliedAsync(prior.Database, ct)).Should().Equal(retainedIds);
        (await MigrationHistorySnapshotAsync(connection, retainedIds, ct)).Should().Equal(retainedHistory);
        await using (var db = Context(prior.Database))
            (await db.Database.GetPendingMigrationsAsync(ct)).Should().Equal(
                [ReceiverEvidenceMigration, PairingCutoverMigration, ClientMetadataAndOffboardingMigration, NotificationConnectorsMigration, ClientOperationsAndNetclawMigration, TenantPromptsAndAiFlowContinuationsMigration, LocalClientReleaseDeletionMigration, ExecutionContextAndLifecycleReceiptsMigration, ClientUpdateReconciliationEvidenceMigration, ProtectJobRunInputsMigration, ProtectTaskOutputsMigration, ScopeOrchestrationExecutionAttemptsMigration, PairedCatalogInputPresentationMigration, CallbackTerminalRejectionMigration, RetainJobDefinitionHistoryMigration, ComputerUseSessionsMigration, IntegrationPolicyHierarchyMigration, SoftwareInventoryMigration, ConversationTraceAndScriptPlacementMigration, TenantAndUpdateRetirementMigration, ExecutionAdmissionsMigration, FlowExecutionPinsMigration, ScriptExecutionDispatchMigration, ScriptExecutionReplayMigration, FlowDeletionMigration, FlowDeletionAuditCorrelationMigration, JobTargetPlansMigration, ExecutionGroupsMigration, AgentTenantMetadataMutableMigration, McpReviewedJobAdmissionsAndQuotasMigration, HaGroupWorkerCursorMigration, ManagedAggregateBindingsMigration, AutomationTraceabilityMigration,
                 HistoricalMetricsMigration, ProtectSecretValuesMigration, .. TenantSecretVaultPostgresTests.MigrationIds,
                 ManagedJobRunAsGrantsMigration, RecurringJobSchedulesMigration, IncidentDeliveryRecoveryMigration,
                 AddSensorsMigration, AddSensorClientTestsMigration, AddRemoteSupportV3LifecycleMigration, RecordFlowPublicationProvenanceMigration,
                 AddAttendedRemoteSupportV3ControllerMigration, AddAttendedRemoteSupportSettingsMigration,
                 AddRemoteSupportV3ManagedDesktopEnrollmentMigration,
                 AddRemoteSupportSessionLimitsMigration, AddRemoteSupportV3RelayEdgesMigration, ScopeCanonicalScriptLibraryMigration,
                 RatelDeskReadinessReconciliationMigration, AddJobDetailedDescriptionMigration, AddTenantJobRetentionMigration,
                 AddMcpRecurringJobAdmissionMigration,
                 AddManagedRemoteAccessMigration, QueueSoftwareInventoryMigration,
                 AddIncidentReportLibraryMigration, AddSensorFlowAuthorityMigration, PairingRecoveryMigration,
                 TenantRemoteSupportExtensionsMigration, GatewayCapabilityLeasesMigration,
                 GatewayBrowserTerminalRoutesMigration, GatewayCapabilityReadinessMigration, GatewayLogCapabilityMigration]);
        await AssertScopedReceiverSchemaAsync(connection, present: false, ct);
        await AssertPreceding151PreservedAsync(connection, prior, ct);
        await AssertScopedRetainedRowsAsync(connection, connectorBase, connectorRows, ct);
        (await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: false, ct)).Should().Equal(retainedPrograms);

        await ApplyScopedFlowRangeAsync(connection, up, ct);

        await AssertCurrentModelAsync(prior.Database, prior.Plan, ct);
        await AssertScopedReceiverSchemaAsync(connection, present: true, ct);
        await AssertPreceding151PreservedAsync(connection, prior, ct);
        await AssertScopedRetainedRowsAsync(connection, connectorBase, connectorRows, ct);
        (await MigrationHistorySnapshotAsync(connection, retainedIds, ct)).Should().Equal(retainedHistory);
        (await CompleteSchemaAsync(connection, ct)).Should().Equal(fullSchema);
        (await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: true, ct)).Should().Equal(receiverPrograms);
        (await ScopedReceiverProgramObjectsAsync(connection, receiverOnly: false, ct)).Should().Equal(retainedPrograms);
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM \"FlowReceiverEvidence\"", connection))
            ((long)(await count.ExecuteScalarAsync(ct))!).Should().Be(0,
                "receiver Down destroys sidecar data; re-Up restores schema and history, not lost evidence");
        await using (var nullable = new NpgsqlCommand("SELECT count(*) FROM \"RatelDeskConnectors\" WHERE \"AuthenticationJson\" IS NULL AND \"ReadinessJson\" IS NULL", connection))
            ((long)(await nullable.ExecuteScalarAsync(ct))!).Should().Be(1,
                "the retained historical connector gains nullable fields without invented authentication or readiness");

        var fresh = await _fixture.CreateDatabaseAsync(ct);
        await MigrateAsync(fresh, prior.Plan.CurrentMigration, ct);
        await AssertCurrentModelAsync(fresh, prior.Plan, ct);
        await using var freshConnection = new NpgsqlConnection(fresh);
        await freshConnection.OpenAsync(ct);
        await AssertScopedReceiverSchemaAsync(freshConnection, present: true, ct);
        (await CompleteSchemaAsync(freshConnection, ct)).Should().Equal(fullSchema);
        (await ScopedReceiverProgramObjectsAsync(freshConnection, receiverOnly: true, ct)).Should().Equal(receiverPrograms);
        (await ScopedReceiverProgramObjectsAsync(freshConnection, receiverOnly: false, ct)).Should().Equal(retainedPrograms);
    }

    private static async Task<string> ReadScopedReceiverRangeAsync(string resource, string expectedSha256,
        bool down, CancellationToken ct)
    {
        await using var stream = typeof(CommittedConnectionOwnershipMigrationPostgresTests).Assembly
            .GetManifestResourceStream(ResourcePrefix + resource)
            ?? throw new InvalidOperationException($"Missing genuine embedded receiver range: {resource}");
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Should().Be(expectedSha256);
        var sql = Encoding.UTF8.GetString(bytes);
        if (sql.Length > 0 && sql[0] == '\uFEFF') sql = sql[1..];
        var inserts = Regex.Matches(sql,
            """INSERT INTO "__EFMigrationsHistory" \("MigrationId", "ProductVersion"\)\s*VALUES \('([^']+)', '([^']+)'\);""");
        var deletes = Regex.Matches(sql,
            """DELETE FROM "__EFMigrationsHistory"\s+WHERE "MigrationId"\s*=\s*'([^']+)'\s*;""");
        if (down)
        {
            inserts.Should().BeEmpty();
            deletes.Select(match => match.Groups[1].Value).Should().Equal([ReceiverEvidenceMigration]);
            Regex.Matches(sql, """DROP TABLE "([^"]+)";""")
                .Select(match => match.Groups[1].Value).Should().Equal(["FlowReceiverEvidence"]);
        }
        else
        {
            deletes.Should().BeEmpty();
            inserts.Select(match => match.Groups[1].Value).Should().Equal([ReceiverEvidenceMigration]);
            inserts.Select(match => match.Groups[2].Value).Should().OnlyContain(version => version == "10.0.12");
        }
        return sql;
    }

    private static async Task AssertScopedReceiverSchemaAsync(NpgsqlConnection connection, bool present,
        CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT to_regclass('public."FlowReceiverEvidence"') IS NOT NULL,
              to_regprocedure('public.nr_receiver_evidence_immutable_inputs()') IS NOT NULL,
              (SELECT count(*) FROM pg_catalog.pg_trigger tr JOIN pg_catalog.pg_class rel ON rel.oid=tr.tgrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid=rel.relnamespace
                WHERE ns.nspname='public' AND rel.relname='FlowReceiverEvidence'
                  AND tr.tgname='TR_FlowReceiverEvidence_ImmutableInputs' AND NOT tr.tgisinternal
                  AND tr.tgenabled='O' AND tr.tgtype=19),
              (SELECT count(*) FROM information_schema.columns WHERE table_schema='public'
                AND table_name='RatelDeskConnectors' AND column_name IN ('AuthenticationJson','ReadinessJson')
                AND data_type='jsonb' AND is_nullable='YES' AND column_default IS NULL),
              (SELECT count(*) FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class rel ON rel.oid=con.conrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid=rel.relnamespace WHERE ns.nspname='public'
                  AND rel.relname='FlowActions' AND con.conname='AK_FlowActions_TenantId_RunId_NodeId' AND con.contype='u'),
              (SELECT count(*) FROM pg_catalog.pg_indexes WHERE schemaname='public' AND tablename='FlowActions'
                AND indexname='IX_FlowActions_TenantId_RunId'),
              (SELECT count(*) FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class rel ON rel.oid=con.conrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid=rel.relnamespace WHERE ns.nspname='public'
                  AND rel.relname='FlowReceiverEvidence' AND con.convalidated
                  AND con.conname IN ('CK_FlowReceiverEvidence_V2','FK_FlowReceiverEvidence_FlowActions_TenantId_RunId_NodeId'))
            """, connection);
        await using var reader = await query.ExecuteReaderAsync(ct);
        (await reader.ReadAsync(ct)).Should().BeTrue();
        reader.GetBoolean(0).Should().Be(present);
        reader.GetBoolean(1).Should().Be(present);
        reader.GetInt64(2).Should().Be(present ? 1 : 0);
        reader.GetInt64(3).Should().Be(present ? 2 : 0);
        reader.GetInt64(4).Should().Be(present ? 1 : 0);
        reader.GetInt64(5).Should().Be(present ? 0 : 1);
        reader.GetInt64(6).Should().Be(present ? 2 : 0);
    }

    private sealed record ScopedReceiverAction(int TenantId, Guid RunId, Guid NodeId);

    private static async Task SeedScopedReceiverFixturesAndAssertGuardsAsync(NpgsqlConnection connection,
        CancellationToken ct)
    {
        ScopedReceiverAction action;
        await using (var query = new NpgsqlCommand("SELECT \"TenantId\",\"RunId\",\"NodeId\" FROM \"FlowActions\"", connection))
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            (await reader.ReadAsync(ct)).Should().BeTrue();
            action = new(reader.GetInt32(0), reader.GetGuid(1), reader.GetGuid(2));
            (await reader.ReadAsync(ct)).Should().BeFalse("the preceding helper seeds one passive relational Flow action");
        }
        // Explicitly inert bytes populate only the eight historical Connector fields.
        // They are not usable credentials, executable configuration or receiver proof.
        await using (var connector = new NpgsqlCommand("""
            INSERT INTO "RatelDeskConnectors" ("TenantId","Id","Revision","RowVersion","OwnerPrincipalId",
              "ConfigurationJson","ProtectedCredential","CredentialRevision")
            VALUES (@tenant,@connector,1,1,@principal,'{"passiveMigrationFixture":{"unknown":[null,true,1]}}'::jsonb,
              'passive-migration-not-a-protected-credential',1)
            """, connection))
        {
            Add(connector, ("tenant", action.TenantId), ("connector", Guid.NewGuid()), ("principal", Guid.NewGuid().ToString("N")));
            (await connector.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }
        await using (var foreign = ScopedReceiverInsertCommand(connection, action, checked(action.TenantId + 1)))
            await AssertScopedReceiverRejectedAsync(foreign, PostgresErrorCodes.ForeignKeyViolation,
                "FK_FlowReceiverEvidence_FlowActions_TenantId_RunId_NodeId", guardMessage: false, ct);
        await using (var wrongVersion = ScopedReceiverInsertCommand(connection, action, action.TenantId, schemaVersion: 1))
            await AssertScopedReceiverRejectedAsync(wrongVersion, PostgresErrorCodes.CheckViolation,
                "CK_FlowReceiverEvidence_V2", guardMessage: false, ct);
        await using (var replay = ScopedReceiverInsertCommand(connection, action, action.TenantId, replayHours: 25))
            await AssertScopedReceiverRejectedAsync(replay, PostgresErrorCodes.CheckViolation,
                "CK_FlowReceiverEvidence_V2", guardMessage: false, ct);
        await using (var insert = ScopedReceiverInsertCommand(connection, action, action.TenantId))
            (await insert.ExecuteNonQueryAsync(ct)).Should().Be(1);
        await AssertScopedReceiverRejectedUpdateAsync(connection, action,
            "\"PreparationJson\"='{\"tampered\":true}'::jsonb,\"RowVersion\"=2", ct);
    }

    private static NpgsqlCommand ScopedReceiverInsertCommand(NpgsqlConnection connection, ScopedReceiverAction action,
        int tenant, int schemaVersion = 2, int replayHours = 1)
    {
        var command = new NpgsqlCommand("""
            INSERT INTO "FlowReceiverEvidence" ("RunId","NodeId","TenantId","SchemaVersion","PreparationJson",
              "EvidenceFingerprint","ReceiverIdempotencyKey","ReceiverFingerprint","OriginalCreatedAtUtc",
              "AutomaticReplayUntilUtc","MayHaveCommitted","FinalReconciliationAttempted","RowVersion")
            VALUES (@run,@node,@tenant,@schema,'{"passiveReceiverMigrationFixture":true}'::jsonb,
              @evidence,@key,@receiver,@created,@replay,FALSE,FALSE,1)
            """, connection);
        var created = new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
        Add(command, ("run", action.RunId), ("node", action.NodeId), ("tenant", tenant), ("schema", schemaVersion),
            ("evidence", new string('a', 64)), ("key", "passive-receiver-migration-" + action.RunId.ToString("N")),
            ("receiver", new string('b', 64)), ("created", created), ("replay", created.AddHours(replayHours)));
        return command;
    }

    private static async Task AssertScopedReceiverRejectedUpdateAsync(NpgsqlConnection connection,
        ScopedReceiverAction action, string assignments, CancellationToken ct)
    {
        // Assignments are fixed literals above; identities remain parameters.
        await using var update = new NpgsqlCommand($"UPDATE \"FlowReceiverEvidence\" SET {assignments} WHERE \"RunId\"=@run AND \"NodeId\"=@node", connection);
        Add(update, ("run", action.RunId), ("node", action.NodeId));
        await AssertScopedReceiverRejectedAsync(update, PostgresErrorCodes.CheckViolation,
            "receiver-evidence-immutable-input-conflict", guardMessage: true, ct);
    }

    private static async Task AssertScopedReceiverRejectedAsync(NpgsqlCommand command, string sqlState,
        string expectedIdentity, bool guardMessage, CancellationToken ct)
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(async () => { await command.ExecuteNonQueryAsync(ct); });
        exception.SqlState.Should().Be(sqlState);
        if (guardMessage) exception.MessageText.Should().Be(expectedIdentity);
        else exception.ConstraintName.Should().Be(expectedIdentity);
    }

    private static async Task<byte[]> ScopedReceiverProgramObjectsAsync(NpgsqlConnection connection,
        bool receiverOnly, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT convert_to(jsonb_build_object(
              'functions',(SELECT jsonb_agg(jsonb_build_array(p.proname,pg_get_function_identity_arguments(p.oid),pg_get_functiondef(p.oid))
                ORDER BY p.proname COLLATE "C",pg_get_function_identity_arguments(p.oid) COLLATE "C")
                FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname='public' AND p.prokind IN ('f','p') AND
                  (p.proname='nr_receiver_evidence_immutable_inputs' AND pg_get_function_identity_arguments(p.oid)='')=@receiver_only),
              'triggers',(SELECT jsonb_agg(jsonb_build_array(rel.relname,tr.tgname,pg_get_triggerdef(tr.oid),tr.tgenabled)
                ORDER BY rel.relname COLLATE "C",tr.tgname COLLATE "C") FROM pg_catalog.pg_trigger tr
                JOIN pg_catalog.pg_class rel ON rel.oid=tr.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=rel.relnamespace
                WHERE n.nspname='public' AND NOT tr.tgisinternal AND (rel.relname='FlowReceiverEvidence')=@receiver_only)
            )::text,'UTF8')
            """, connection);
        query.Parameters.AddWithValue("receiver_only", receiverOnly);
        return (byte[])(await query.ExecuteScalarAsync(ct))!;
    }
}
