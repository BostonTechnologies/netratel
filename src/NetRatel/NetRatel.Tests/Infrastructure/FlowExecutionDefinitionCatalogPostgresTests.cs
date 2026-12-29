using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Flows;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class FlowExecutionDefinitionCatalogPostgresTests(PostgreSqlPersistenceFixture postgres) : IAsyncLifetime
{
    private DbContextOptions<OrchestratorDbContext> _options = null!;
    public async ValueTask InitializeAsync()
    {
        _options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(await postgres.CreateDatabaseAsync()).Options;
        await using var db = new OrchestratorDbContext(_options);
        await db.Database.MigrateAsync();
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Search_is_tenant_scoped_paged_and_named_and_selection_returns_actual_schema_and_bound_target()
    {
        await using var db = new OrchestratorDbContext(_options);
        var target = Guid.NewGuid();
        db.Agents.Add(new() { Id = target, TenantId = 7, Name = "synthetic-host", FriendlyName = "Synthetic worker", CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var scripts = new ScriptService(db);
        const string source = "printf synthetic-secret-source";
        var script = await scripts.CreateAsync(new("Synthetic repair", "/", null, source, "bash", null));
        var jobs = new JobDefinitionService(db);
        var first = await jobs.CreateAsync(new("Synthetic repair first", "/", null, 7, "", AgentId: target));
        var next = await jobs.CreateAsync(new("Synthetic repair second", "/", null, 7, "", AgentId: target));
        await jobs.CreateAsync(new("Synthetic repair another tenant", "/", null, 8, "", AgentId: target));
        await jobs.AddStepAsync(new(first.Id, 1, JobStepKind.LibraryScript, null, null, script.Id, null, true));
        var service = Catalog(db, new Access(true));
        var page = await service.ListAsync(7, new("operator"), FlowExecutionSourceKind.Job, "REPAIR", limit: 1);
        page.Items.Should().ContainSingle();
        page.Items[0].Definition.Id.Should().Be(first.Id.ToString());
        page.Items[0].Definition.Name.Should().Be("Synthetic repair first");
        page.Items[0].Target!.AgentId.Should().Be(target);
        page.Items[0].Target!.DisplayName.Should().Be("Synthetic worker");
        page.NextAfterId.Should().Be(first.Id.ToString());
        var second = await service.ListAsync(7, new("operator"), FlowExecutionSourceKind.Job, "repair", page.NextAfterId, 1);
        second.Items.Should().ContainSingle().Which.Definition.Id.Should().Be(next.Id.ToString());
        second.NextAfterId.Should().BeNull();
        var detail = await service.GetAsync(7, new("operator"), FlowExecutionSourceKind.Job, first.Id.ToString());
        detail!.Target!.AgentId.Should().Be(target);
        detail.Definition.Revision.Should().HaveLength(64);
        detail.Definition.ContentHash.Should().Be(detail.Definition.Revision);
        detail.PinnedSnapshotReference.Should().BeNull();
        System.Text.Json.JsonSerializer.Serialize(detail).Should().NotContain(source);
        (await service.GetAsync(7, new("operator"), FlowExecutionSourceKind.Script, script.Id.ToString()))!.Definition.Name.Should().Be(script.Name);
    }

    [Fact]
    public async Task Current_permissions_and_supported_source_are_required_before_discovery()
    {
        await using var db = new OrchestratorDbContext(_options);
        var denied = () => Catalog(db, new Access(false)).ListAsync(7, new("operator"), FlowExecutionSourceKind.Script);
        await denied.Should().ThrowAsync<ExecutionAdmissionDeniedException>();
        var unsupported = () => Catalog(db, new Access(true)).ListAsync(7, new("operator"), FlowExecutionSourceKind.Request);
        await unsupported.Should().ThrowAsync<NotSupportedException>();
        var invalid = () => Catalog(db, new Access(true)).ListAsync(7, new("operator"), FlowExecutionSourceKind.Job, afterId: "9e15");
        await invalid.Should().ThrowAsync<ArgumentException>();
    }


    [Fact]
    public async Task Target_names_exclude_foreign_revoked_disabled_and_superseded_targets_and_keep_presence_unasserted()
    {
        await using var db = new OrchestratorDbContext(_options);
        var now = DateTimeOffset.UtcNow;
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        db.Agents.AddRange(
            new() { Id = first, TenantId = 7, Name = "synthetic-host-one", FriendlyName = "Repair worker one", CreatedAtUtc = now },
            new() { Id = second, TenantId = 7, Name = "synthetic-host-two", FriendlyName = "Repair worker two", CreatedAtUtc = now },
            new() { Id = Guid.NewGuid(), TenantId = 8, Name = "foreign", FriendlyName = "Repair foreign", CreatedAtUtc = now },
            new() { Id = Guid.NewGuid(), TenantId = 7, Name = "disabled", FriendlyName = "Repair disabled", IsEnabled = false, CreatedAtUtc = now },
            new() { Id = Guid.NewGuid(), TenantId = 7, Name = "revoked", FriendlyName = "Repair revoked", RevokedAtUtc = now, CreatedAtUtc = now },
            new() { Id = Guid.NewGuid(), TenantId = 7, Name = "superseded", FriendlyName = "Repair superseded", SupersededByAgentId = first, CreatedAtUtc = now });
        await db.SaveChangesAsync();
        var service = Catalog(db, new Access(true));
        var page = await service.ListTargetsAsync(7, new("operator"), FlowExecutionSourceKind.Script, "REPAIR", limit: 1);
        page.Items.Should().ContainSingle();
        page.Items[0].DisplayName.Should().StartWith("Repair worker");
        page.NextAfterId.Should().NotBeNull();
        var next = await service.ListTargetsAsync(7, new("operator"), FlowExecutionSourceKind.Script, "repair", page.NextAfterId, 1);
        next.Items.Should().ContainSingle();
        new[] { page.Items[0].AgentId, next.Items[0].AgentId }.Should().BeEquivalentTo(new Guid?[] { first, second });
        next.NextAfterId.Should().BeNull();
    }


    [Fact]
    public async Task Metadata_hostname_is_searchable_and_survives_paging_and_selection()
    {
        await using var db = new OrchestratorDbContext(_options);
        var first = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var second = Guid.Parse("20000000-0000-0000-0000-000000000002");
        db.Agents.AddRange(
            new() { Id = first, TenantId = 7, Name = "first", CreatedAtUtc = DateTimeOffset.UtcNow },
            new() { Id = second, TenantId = 7, Name = " ", FriendlyName = "", CreatedAtUtc = DateTimeOffset.UtcNow,
                DeviceInfoJson = """{"hostName":"worker.example"}""" });
        await db.SaveChangesAsync();
        var service = Catalog(db, new Access(true));
        var authority = new FlowExecutionAuthorityDto("operator");
        const FlowExecutionSourceKind kind = FlowExecutionSourceKind.Job;
        var page = await service.ListTargetsAsync(7, authority, kind, limit: 1);
        var next = await service.ListTargetsAsync(7, authority, kind, afterId: page.NextAfterId, limit: 1);
        var expected = new FlowExecutionTargetDto(second, "worker.example", "worker.example");
        next.Items.Should().ContainSingle().Which.Should().Be(expected);
        (await service.ListTargetsAsync(7, authority, kind, "WORKER.EXAMPLE")).Items.Should().ContainSingle().Which.Should().Be(expected);
        var selection = await service.GetSelectedTargetsAsync(7, authority, kind, [second, second]);
        selection.Should().ContainSingle().Which.Target.Should().Be(expected);
    }

    [Fact]
    public async Task Selected_target_lookup_retains_unavailable_ids_without_revealing_other_tenant_names()
    {
        await using var db = new OrchestratorDbContext(_options);
        var disabled = Guid.NewGuid(); var foreign = Guid.NewGuid(); var missing = Guid.NewGuid();
        db.Agents.AddRange(
            new() { Id = disabled, TenantId = 7, Name = "synthetic-disabled", FriendlyName = "Retained selection", IsEnabled = false, CreatedAtUtc = DateTimeOffset.UtcNow },
            new() { Id = foreign, TenantId = 8, Name = "foreign-hidden-host", CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var values = await Catalog(db, new Access(true)).GetSelectedTargetsAsync(7, new("operator"),
            FlowExecutionSourceKind.Script, [disabled, foreign, missing]);
        values.Should().HaveCount(3);
        values.Should().OnlyContain(value => !value.Eligible);
        values[0].Target.DisplayName.Should().Be("Retained selection");
        values[1].Target.AgentId.Should().Be(foreign);
        values[1].Target.DisplayName.Should().BeNull();
        values[2].Target.AgentId.Should().Be(missing);
        System.Text.Json.JsonSerializer.Serialize(values).Should().NotContain("foreign-hidden-host");
    }

    [Fact]
    public async Task Native_names_within_source_bounds_remain_exact_and_oversized_definition_selection_is_explicitly_unavailable()
    {
        await using var db = new OrchestratorDbContext(_options);
        var target = Guid.NewGuid();
        db.Agents.Add(new() { Id = target, TenantId = 7, Name = "synthetic-name-bound-target", CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var scripts = new ScriptService(db);
        var scriptName = new string('s', 200);
        var script = await scripts.CreateAsync(new(scriptName, "/", null, "printf synthetic", "bash", null));
        var jobs = new JobDefinitionService(db);
        var jobName = new string('j', 512);
        var oversizedName = new string('x', 513);
        var job = await jobs.CreateAsync(new(jobName, "/", null, 7, "", AgentId: target));
        var oversized = await jobs.CreateAsync(new(oversizedName, "/", null, 7, "", AgentId: target));
        await jobs.AddStepAsync(new(job.Id, 1, JobStepKind.LibraryScript, null, null, script.Id, null, true));
        await jobs.AddStepAsync(new(oversized.Id, 1, JobStepKind.LibraryScript, null, null, script.Id, null, true));
        var service = Catalog(db, new Access(true));
        (await service.GetAsync(7, new("operator"), FlowExecutionSourceKind.Script, script.Id.ToString()))!
            .Definition.Name.Should().Be(scriptName);
        var selected = await service.GetAsync(7, new("operator"), FlowExecutionSourceKind.Job, job.Id.ToString());
        selected!.Definition.Name.Should().Be(jobName);
        selected.Target!.AgentId.Should().Be(target);
        var page = await service.ListAsync(7, new("operator"), FlowExecutionSourceKind.Job);
        var visible = Assert.Single(page.Items, option => option.Definition.Id == oversized.Id.ToString());
        visible.Definition.Name.Should().Be(oversizedName);
        var unavailable = () => service.GetAsync(7, new("operator"), FlowExecutionSourceKind.Job, oversized.Id.ToString());
        (await unavailable.Should().ThrowAsync<FlowExecutionPinException>()).Which.Code.Should().Be("execution-definition-name-limit");
        (await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == (long)oversized.Id)).Name.Should().Be(oversizedName);
        Assert.Empty(await db.FlowVersions.AsNoTracking().ToArrayAsync());
    }

    private static FlowExecutionDefinitionCatalog Catalog(OrchestratorDbContext db, Access access)
    {
        var scripts = new ScriptService(db);
        var pins = new FlowExecutionDefinitionPins(db, new PinnedJobExecutionSnapshotCapture(db, new JobDefinitionService(db), scripts),
            scripts, new Authority(), access, new EphemeralDataProtectionProvider());
        return new(db, new Authority(), access, pins);
    }
    private sealed class Authority : IFlowExecutionAuthorityVerifier
    {
        public Task<bool> AuthorizeAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken ct = default)
            => Task.FromResult(tenantId == 7 && authority.PrincipalId == "operator");
    }
    private sealed class Access(bool allowed) : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken ct = default)
            => Task.FromResult(allowed && tenantId == 7);
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
