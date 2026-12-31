using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.Events;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Events;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Scripts;
using NetRatel.Application.Tenants;
using NetRatel.Infrastructure.Events;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class ManagedOperationIngressTests
{
    [Fact]
    public async Task Tenant_job_read_admits_only_canonical_metadata_and_cannot_edit_or_read_another_tenant()
    {
        await using var scenario = await Scenario.CreateAsync(includeDefinitions: true);
        var saved = await scenario.CreateViaRestAsync("/api/v1/jobs/",
            new CreateJobRequest("Metadata only", "/Ops/", "Tenant read", 7, ""), HttpStatusCode.Created);
        var job = saved.Deserialize<JobDto>(JsonSerializerOptions.Web)!;
        await using var scope = scenario.App.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var role = await identity.AccessRoles.Include(row => row.Permissions).SingleAsync(row => row.Name == "Tenant definition operator");
        role.Permissions.Clear();
        role.Permissions.Add(new AccessRolePermission { Permission = NetRatelPermissions.JobRead });
        await identity.SaveChangesAsync();
        using var list = await scenario.DefinitionAsync("netratel_jobs", "definition_list",
            new { tenantId = 7, data = new JobDefinitionQuery() }, tenantActor: true);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var item = Assert.Single((await list.Content.ReadFromJsonAsync<JobDefinitionPage>())!.Items);
        Assert.Equal(job.Id, item.Id);
        Assert.False(item.CanManage);
        using var foreign = await scenario.DefinitionAsync("netratel_jobs", "definition_list",
            new { tenantId = 8, data = new JobDefinitionQuery() }, tenantActor: true, tenantId: 8);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var edit = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description",
            new { tenantId = 7, data = new { jobId = job.Id.ToString(), expectedRevision = job.DefinitionRevision, description = "Forbidden" } },
            tenantActor: true);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
    }

    [Fact]
    public async Task Independent_production_delegations_read_canonical_ids_and_confirm_only_the_observed_job_edit()
    {
        await using var scenario = await Scenario.CreateAsync(includeDefinitions: true);
        var source = await scenario.CreateViaRestAsync("/api/v1/script-library/",
            new CreateScriptRequest("Shared marker", "/Linux/", null, "printf marker", "Bash") { Scope = ScriptDefinitionScope.Shared }, HttpStatusCode.OK);
        var scriptId = source.GetProperty("id").GetUInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var scripts = await scenario.DefinitionAsync("netratel_scripts", "shared_get", new { data = new { scriptId } });
        Assert.Equal(HttpStatusCode.OK, scripts.StatusCode);
        Assert.Equal(scriptId, (await scripts.Content.ReadFromJsonAsync<ScriptResponse>())!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var saved = await scenario.CreateViaRestAsync("/api/v1/jobs/", new CreateJobRequest("Canonical job", "/Ops/", "REST description", 7, ""), HttpStatusCode.Created);
        var jobId = saved.Deserialize<JobDto>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var initial = new { tenantId = 7, data = new { jobId } };
        var response = await scenario.DefinitionAsync("netratel_jobs", "definition_get", initial);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var job = (await response.Content.ReadFromJsonAsync<JobDto>())!;
        Assert.Equal(jobId, job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("REST description", job.Description);

        var data = new { jobId, expectedRevision = job.DefinitionRevision, description = "Edited through Production MCP" };
        var previewRequest = new { tenantId = 7, data };
        var denied = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", previewRequest, readOnly: true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var preview = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", previewRequest);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        var planToken = plan.GetProperty("planToken").GetString();
        var idempotencyKey = plan.GetProperty("idempotencyKey").GetString();
        var confirm = new { tenantId = 7, data, planToken, idempotencyKey };
        var tampered = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description",
            new { tenantId = 7, data = new { data.jobId, data.expectedRevision, description = "Different intent" }, planToken, idempotencyKey }, confirm: true);
        Assert.Equal(HttpStatusCode.Conflict, tampered.StatusCode);
        var transferred = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", confirm, confirm: true, client: "second-client");
        Assert.Equal(HttpStatusCode.Conflict, transferred.StatusCode);
        var edited = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", confirm, confirm: true);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);

        var replayed = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", confirm, confirm: true);
        Assert.True((await replayed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("replayed").GetBoolean());
        var other = await scenario.DefinitionAsync("netratel_jobs", "definition_get", initial, client: "second-client");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        var readback = (await other.Content.ReadFromJsonAsync<JobDto>())!;
        Assert.Equal(data.description, readback.Description);
        Assert.NotEqual(job.DefinitionRevision, readback.DefinitionRevision);
        var stale = await scenario.DefinitionAsync("netratel_jobs", "definition_update_description", previewRequest);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var tenantRead = await scenario.DefinitionAsync("netratel_jobs", "definition_get", initial, tenantActor: true);
        Assert.Equal(HttpStatusCode.OK, tenantRead.StatusCode);
        Assert.Equal(job.Id, (await tenantRead.Content.ReadFromJsonAsync<JobDto>())!.Id);
        var tenantEdit = await scenario.ConfirmDefinitionAsync("definition_update_description",
            new { jobId, expectedRevision = readback.DefinitionRevision, description = "Edited by tenant operator" }, tenantActor: true);
        Assert.Equal(jobId, tenantEdit.GetProperty("id").GetString());
        using var finalRead = await scenario.DefinitionAsync("netratel_jobs", "definition_get", initial, client: "second-client");
        var finalJob = Assert.IsType<JobDto>(await finalRead.Content.ReadFromJsonAsync<JobDto>());
        Assert.Equal("Edited by tenant operator", finalJob.Description);
        Assert.Equal(tenantEdit.GetProperty("revision").GetString(), finalJob.DefinitionRevision);
        await using var verification = scenario.App.Services.CreateAsyncScope();
        var db = verification.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var receipts = await db.McpOperatorIdempotencyRecords.AsNoTracking().ToArrayAsync();
        Assert.Equal(2, receipts.Length);
        Assert.Equal(2, receipts.Select(row => row.Subject).Distinct().Count());
        foreach (var receipt in receipts)
        {
            Assert.Equal(7, receipt.TenantId);
            Assert.Null(receipt.AgentId);
            Assert.Equal(McpOperatorIdempotencyOutcome.Succeeded, receipt.Outcome);
            Assert.True(await db.McpOperatorAcceptedAudits.AnyAsync(audit => audit.TenantId == receipt.TenantId &&
                audit.PolicyId == receipt.PolicyId && audit.Subject == receipt.Subject && audit.ClientId == receipt.ClientId));
        }
        Assert.Contains(receipts, row => row.ResultReference == $"definition:{jobId}:{finalJob.DefinitionRevision}");
        Assert.Empty(await db.JobRuns.ToArrayAsync());
        using var otherTenant = await scenario.DefinitionAsync("netratel_jobs", "definition_get", new { tenantId = 8, data = new { jobId } },
            tenantActor: true, tenantId: 8);
        Assert.Equal(HttpStatusCode.Forbidden, otherTenant.StatusCode);
        using var sharedWrite = await scenario.DefinitionAsync("netratel_scripts", "shared_create",
            new { data = new { name = "Forbidden shared write", content = "printf fixture", scriptType = "Bash" } }, tenantActor: true);
        Assert.Equal(HttpStatusCode.Forbidden, sharedWrite.StatusCode);
    }

    [Fact]
    public async Task Canonical_search_pages_have_stable_folder_totals_and_never_dispatch_inert_jobs()
    {
        await using var scenario = await Scenario.CreateAsync(includeDefinitions: true);
        foreach (var (name, folder) in new[] { ("Quarterly Z", "/West/"), ("Quarterly B", "/East/"),
            ("Quarterly A", "/East/"), ("Unrelated", "/South/") })
            await scenario.ConfirmDefinitionAsync("definition_create", new { name, folderPath = folder }, tenantActor: true);

        async Task<JobDefinitionPage> ReadPageAsync(int page)
        {
            using var response = await scenario.DefinitionAsync("netratel_jobs", "definition_list",
                new { tenantId = 7, data = new JobDefinitionQuery("QUARTERLY", Page: page, PageSize: 2) }, tenantActor: true);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.IsType<JobDefinitionPage>(await response.Content.ReadFromJsonAsync<JobDefinitionPage>());
        }

        var first = await ReadPageAsync(0);
        var second = await ReadPageAsync(1);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(first.TotalCount, second.TotalCount);
        Assert.Equal(new[] { "Quarterly A", "Quarterly B" }, first.Items.Select(item => item.Name));
        Assert.Equal("Quarterly Z", Assert.Single(second.Items).Name);
        Assert.Equal(new[] { new JobDefinitionFolderCount(7, "/East/", 2), new JobDefinitionFolderCount(7, "/West/", 1) }, first.Folders);
        Assert.Equal(first.Folders, second.Folders);
        Assert.All(first.Items.Concat(second.Items), item => Assert.False(item.HasTarget));
        await using var scope = scenario.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Empty(await db.JobRuns.ToArrayAsync());
    }

    [Fact]
    public async Task Shared_creation_confirms_exact_content_once_without_a_tenant()
    {
        await using var scenario = await Scenario.CreateAsync(includeDefinitions: true);
        const string content = "printf 'shared fixture\\n'\n";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
        var data = new { name = "Shared confirmation fixture", scriptType = "Bash", content, contentHash = hash };
        using var preview = await scenario.DefinitionAsync("netratel_scripts", "shared_create", new { data });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, plan.GetProperty("tenantId").ValueKind);
        Assert.Equal(hash, plan.GetProperty("contentHash").GetString(), ignoreCase: true);
        var confirmation = new { data, planToken = plan.GetProperty("planToken").GetString(), idempotencyKey = plan.GetProperty("idempotencyKey").GetString() };

        using var confirm = await scenario.DefinitionAsync("netratel_scripts", "shared_create", confirmation, confirm: true);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var created = await confirm.Content.ReadFromJsonAsync<JsonElement>();
        var scriptId = created.GetProperty("id").GetString();
        Assert.Equal("1", created.GetProperty("revision").GetString());
        using var replay = await scenario.DefinitionAsync("netratel_scripts", "shared_create", confirmation, confirm: true);
        var replayed = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(scriptId, replayed.GetProperty("id").GetString());
        Assert.True(replayed.GetProperty("replayed").GetBoolean());
        using var read = await scenario.DefinitionAsync("netratel_scripts", "shared_get", new { data = new { scriptId } });
        var source = Assert.IsType<ScriptResponse>(await read.Content.ReadFromJsonAsync<ScriptResponse>());
        Assert.Equal(content, source.Content);
        Assert.Null(source.TenantId);
    }

    [Fact]
    public async Task Tenant_definition_link_binds_source_scope_and_revision_and_advances_job_revision()
    {
        await using var scenario = await Scenario.CreateAsync(includeDefinitions: true);
        var job = await scenario.ConfirmDefinitionAsync("definition_create", new { name = "Read a marker" });
        var jobId = job.GetProperty("id").GetString();
        var revision = job.GetProperty("revision").GetString();
        var other = await scenario.CreateViaRestAsync("/api/v1/script-library/",
            new CreateScriptRequest("Other tenant source", "/", null, "printf fixture", "Bash") { Scope = ScriptDefinitionScope.Tenant, TenantId = 8 }, HttpStatusCode.OK);
        var otherSourceId = other.GetProperty("id").GetUInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var outside = await scenario.DefinitionAsync("netratel_jobs", "definition_link_script",
            new { tenantId = 7, data = new { jobId, expectedRevision = revision, scriptId = otherSourceId, expectedSourceRevision = "1" } });
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);

        var shared = await scenario.CreateViaRestAsync("/api/v1/script-library/",
            new CreateScriptRequest("Shared marker", "/", null, "printf fixture", "Bash") { Scope = ScriptDefinitionScope.Shared }, HttpStatusCode.OK);
        var sharedSourceId = shared.GetProperty("id").GetUInt64();
        var updated = await scenario.ConfirmDefinitionAsync("definition_link_script", new
        {
            jobId, expectedRevision = revision,
            scriptId = sharedSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture), expectedSourceRevision = "1"
        });
        var changedRevision = updated.GetProperty("revision").GetString();
        Assert.NotEqual(revision, changedRevision);
        using var details = await scenario.DefinitionAsync("netratel_jobs", "definition_details", new { tenantId = 7, data = new { jobId } });
        Assert.Equal(HttpStatusCode.OK, details.StatusCode);
        var step = Assert.Single((await details.Content.ReadFromJsonAsync<JobWithDetailsDto>())!.Steps);
        Assert.Equal(sharedSourceId, step.ScriptId);

        var sibling = await scenario.ConfirmDefinitionAsync("definition_create", new { name = "Sibling definition" });
        var stepId = step.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var wrongParent = await scenario.DefinitionAsync("netratel_jobs", "definition_step_delete", new
        {
            tenantId = 7,
            data = new { jobId = sibling.GetProperty("id").GetString(), expectedRevision = sibling.GetProperty("revision").GetString(), stepId }
        });
        Assert.Equal(HttpStatusCode.NotFound, wrongParent.StatusCode);
        var disabledStep = await scenario.ConfirmDefinitionAsync("definition_step_update",
            new { jobId, expectedRevision = changedRevision, stepId, enabled = false });
        changedRevision = disabledStep.GetProperty("revision").GetString();
        using var invalidAddition = await scenario.DefinitionAsync("netratel_jobs", "definition_parameter_add", new
        {
            tenantId = 7,
            data = new
            {
                jobId, expectedRevision = changedRevision,
                parameter = new AddJobParamRequest("count", "unsupported", false, "synthetic-unpublished", null, null)
            }
        });
        await AssertParameterFailureAsync(invalidAddition, "job_parameter_type_invalid", "parameter.type");

        var withParameter = await scenario.ConfirmDefinitionAsync("definition_parameter_add", new
        {
            jobId, expectedRevision = changedRevision, parameter = new AddJobParamRequest("count", "int", false, "2", null, null)
        });
        changedRevision = withParameter.GetProperty("revision").GetString();
        using var readback = await scenario.DefinitionAsync("netratel_jobs", "definition_details", new { tenantId = 7, data = new { jobId } });
        var current = (await readback.Content.ReadFromJsonAsync<JobWithDetailsDto>())!;
        Assert.False(Assert.Single(current.Steps).Enabled);
        var parameter = Assert.Single(current.Params);
        Assert.Equal("2", parameter.Default);
        var parameterId = parameter.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var invalidUpdate = await scenario.DefinitionAsync("netratel_jobs", "definition_parameter_update", new
        {
            tenantId = 7,
            data = new
            {
                jobId, expectedRevision = changedRevision, parameterId,
                parameter = new UpdateJobParamRequest(null, null, null, "synthetic-unpublished", null, null)
            }
        });
        await AssertParameterFailureAsync(invalidUpdate, "job_parameter_default_invalid", "parameter.default");

        static async Task AssertParameterFailureAsync(HttpResponseMessage response, string code, string field)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.DoesNotContain("synthetic-unpublished", error.GetRawText());
            Assert.Equal("job_invalid", error.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("correlationId").GetString()));
            var issue = error.GetProperty("validation");
            Assert.Equal(code, issue.GetProperty("code").GetString());
            Assert.Equal(field, issue.GetProperty("field").GetString());
            Assert.False(string.IsNullOrWhiteSpace(issue.GetProperty("remediation").GetString()));
        }

        using var otherParameter = await scenario.DefinitionAsync("netratel_jobs", "definition_parameter_delete", new
        {
            tenantId = 7,
            data = new { jobId = sibling.GetProperty("id").GetString(), expectedRevision = sibling.GetProperty("revision").GetString(), parameterId }
        });
        Assert.Equal(HttpStatusCode.NotFound, otherParameter.StatusCode);

        var target = await scenario.ConfirmDefinitionAsync("definition_target_set", new
        {
            jobId, expectedRevision = changedRevision, target = JobTargetDefinition.FromLegacy(scenario.AgentId), threadCount = 1
        });
        changedRevision = target.GetProperty("revision").GetString();
        var duplicated = await scenario.ConfirmDefinitionAsync("definition_duplicate", new { jobId, expectedRevision = changedRevision, name = "Inert copy" });
        var copiedId = duplicated.GetProperty("id").GetString();
        Assert.NotEqual(jobId, copiedId);
        using var copyResponse = await scenario.DefinitionAsync("netratel_jobs", "definition_details", new { tenantId = 7, data = new { jobId = copiedId } });
        var copied = (await copyResponse.Content.ReadFromJsonAsync<JobWithDetailsDto>())!;
        Assert.Null(copied.Job.Target);
        Assert.Null(copied.Job.Schedule);
        Assert.NotEqual(step.Id, Assert.Single(copied.Steps).Id);
        Assert.Equal("2", Assert.Single(copied.Params).Default);

        using var stale = await scenario.DefinitionAsync("netratel_jobs", "definition_retire",
            new { tenantId = 7, data = new { jobId, expectedRevision = revision } });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await scenario.ConfirmDefinitionAsync("definition_retire", new { jobId, expectedRevision = changedRevision });
        using var retired = await scenario.DefinitionAsync("netratel_jobs", "definition_get", new { tenantId = 7, data = new { jobId } });
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
    }

    private sealed partial class Scenario
    {
        private const string ExternalIssuer = "https://identity.example.test";
        private const string ExternalSubject = "definition-operator";
        private const string TenantSubject = "tenant-definition-operator";
        private readonly string _tenantOwner = Guid.NewGuid().ToString("D");

        public void AddDefinitionServices(IServiceCollection services)
        {
            services.AddSingleton<IApplicationPrincipalResolver>(new DefinitionPrincipalResolver(Owner, _tenantOwner));
            services.AddScoped<IJobDefinitionService, JobDefinitionService>();
            services.AddScoped<IScriptService, ScriptService>();
            services.AddScoped<IMcpOperatorConfirmationService, McpOperatorConfirmationService>();
            services.AddScoped<ITenantService, TenantService>();
            services.AddHttpContextAccessor();
            services.AddScoped<ICorrelationContext, HttpCorrelationContext>();
            services.AddScoped<IEventRecorder, OutboxEventRecorder>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<JobScheduleCron>();
            services.AddScoped<JobScheduleClock>();
            services.AddScoped<JobScheduleConfiguration>();
            services.AddAuthorization(options =>
            {
                options.AddPolicy(ScriptLibraryAuthorization.PolicyName, policy => policy.RequireAuthenticatedUser());
                options.AddPolicy(JobEndpoints.ScheduleAccessPolicy, policy => policy.RequireAuthenticatedUser());
            });
        }

        public void MapDefinitionRoutes()
        {
            App.MapJobEndpoints();
            App.MapScriptEndpoints();
        }

        public async Task<JsonElement> CreateViaRestAsync(string path, object body, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Boundary", "Human");
            using var response = await Client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task SeedDefinitionGrantsAsync()
        {
            await using var scope = App.Services.CreateAsyncScope();
            var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            (await identity.Users.SingleAsync(user => user.PrincipalId == Owner)).IsInstanceAdministrator = true;
            identity.ApplicationPrincipals.Add(new ApplicationPrincipal { Id = _tenantOwner });
            identity.Users.Add(new LocalUser { Id = Guid.NewGuid().ToString("D"), PrincipalId = _tenantOwner, UserName = "fixture-tenant-operator", IsEnabled = true });
            var role = new AccessRole { Name = "Tenant definition operator" };
            foreach (var permission in new[] { NetRatelPermissions.JobManagement, NetRatelPermissions.ScriptEdit, NetRatelPermissions.ScriptExecute })
                role.Permissions.Add(new AccessRolePermission { Permission = permission });
            identity.PrincipalRoleAssignments.Add(new PrincipalRoleAssignment { PrincipalId = _tenantOwner, Role = role, RoleId = role.Id, TenantId = 7 });
            await identity.SaveChangesAsync();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.Add(new Tenant { Id = 8, Name = "Other fixture tenant" });
            foreach (var descriptor in ManagedOperationCatalog.Operations.Where(operation => operation.DurableConfirmation ||
                operation.Operation is "shared_get" or "definition_get" or "definition_details" or "definition_list" or "definition_list_accessible"))
            {
                var policy = McpOperatorOperationCatalog.Find(descriptor.Tool, descriptor.Operation)!;
                var subjects = descriptor.ControlPlane ? new[] { ExternalSubject } : [ExternalSubject, TenantSubject];
                foreach (var subject in subjects)
                    db.McpOperatorPolicies.Add(new McpOperatorPolicyRecord
                {
                    Id = Guid.NewGuid(), Name = descriptor.Operation, Environment = McpOperatorEnvironment.Production, Effect = McpOperatorPolicyEffect.Allow,
                    PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthSubject, PrincipalSelectorValue = subject,
                    TargetSelectorKind = descriptor.ControlPlane ? McpOperatorTargetSelectorKind.ControlPlane : McpOperatorTargetSelectorKind.Tenant,
                    TenantId = descriptor.ControlPlane ? 0 : 7, OperationFamily = policy.OperationFamily,
                    Operation = $"{descriptor.Tool}/{descriptor.Operation}", ConstraintsJson = "{}", CreatedAtUtc = DateTimeOffset.UtcNow,
                    CreatedBy = "fixture-owner", Version = 1
                });
            }
            await db.SaveChangesAsync();
        }

        public async Task<JsonElement> ConfirmDefinitionAsync(string operation, object data, bool tenantActor = false)
        {
            using var preview = await DefinitionAsync("netratel_jobs", operation, new { tenantId = 7, data }, tenantActor: tenantActor);
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
            var planToken = plan.GetProperty("planToken").GetString();
            var idempotencyKey = plan.GetProperty("idempotencyKey").GetString();
            using var confirm = await DefinitionAsync("netratel_jobs", operation, new { tenantId = 7, data, planToken, idempotencyKey }, confirm: true, tenantActor: tenantActor);
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
            return await confirm.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task<HttpResponseMessage> DefinitionAsync(string tool, string operation, object payload, bool confirm = false,
            bool readOnly = false, string client = "first-client", bool tenantActor = false, int tenantId = 7)
        {
            var descriptor = ManagedOperationCatalog.Find(tool, operation)!;
            var scopes = new[] { McpOperationAccessScopeNames.Canonical(readOnly ? McpOperationAccessScope.Observe : descriptor.Scope) };
            var assertion = new McpOperatorDelegationTokenService(_delegation).Create(
                new McpOperatorDelegationIdentity(tenantActor ? TenantSubject : ExternalSubject, client, null, [], ["Operator"], scopes) { ExternalIssuer = ExternalIssuer },
                new McpOperatorDelegationRequest(tool, operation, Guid.NewGuid().ToString("N"), Resource, "prod", descriptor.ControlPlane ? null : tenantId));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/mcp/operator/application/{tool}/{operation}")
            { Content = JsonContent.Create(new { request = payload, confirm }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", M2mToken());
            request.Headers.Add(McpOperatorDelegationOptions.HeaderName, assertion);
            return await Client.SendAsync(request);
        }

        private sealed class DefinitionPrincipalResolver(string owner, string tenantOwner) : IApplicationPrincipalResolver
        {
            public Task<string?> ResolveExternalAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) =>
                Task.FromResult(principal.HasClaim("iss", ExternalIssuer) ? principal.FindFirstValue("sub") switch
                {
                    ExternalSubject => owner,
                    TenantSubject => tenantOwner,
                    _ => null
                } : null);
        }
    }
}
