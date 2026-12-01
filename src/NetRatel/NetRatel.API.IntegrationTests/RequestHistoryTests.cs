using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Requests;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class RequestHistoryTests(ApiFactory factory, ITestOutputHelper output)
{
    [Fact]
    public async Task History_pages_visible_rows_and_searches_deep_links_without_protecting_unrelated_history()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory,
            [NetRatelPermissions.JobManagement], [NetRatelPermissions.JobManagement], ct: ct);
        var tenantId = authority.TenantId;
        var now = DateTimeOffset.UtcNow;
        int oldestId, unreadId, unauthorizedId, serverId;
        long oldRunId;
        await using (var seed = authority.Host.Services.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var job = new JobDefinition { Name = "Historical Fabric Synchronization", TenantId = tenantId, CreatedAtUtc = now, UpdatedAtUtc = now };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
            var run = new JobRunRecord { Id = 68910237, TenantId = tenantId, JobId = job.Id, CreatedAtUtc = now };
            db.JobRuns.Add(run);
            await db.SaveChangesAsync(ct);
            oldRunId = run.Id;
            var oldest = MakeRequest(tenantId, now.AddDays(-4), status: "Failed");
            oldest.Logs = [$"Legacy linked JobRun {run.Id}."];
            oldest.ProtectedJobInputsJson = "synthetic write-sanitized fixture";
            oldest.JobInputs = "{\"ordinary\":\"sanitized sample\"}";
            var unread = MakeRequest(tenantId, now.AddDays(-3));
            unread.JobInputs = "{\"input\":{\"example\":\"synthetic-legacy-value\"}}";
            unread.ResultMessage = "Synthetic diagnostic awaiting legacy redaction";
            var unauthorized = MakeRequest(authority.ForeignTenantId, now.AddDays(1));
            var server = MakeRequest(null, now.AddDays(1));
            server.TargetClientIdentity = "server-history-fixture";
            db.Requests.AddRange(oldest, unread, unauthorized, server);
            db.Requests.AddRange(Enumerable.Range(0, 620).Select(_ => MakeRequest(tenantId, now)));
            await db.SaveChangesAsync(ct);
            oldestId = oldest.Id;
            unreadId = unread.Id;
            unauthorizedId = unauthorized.Id;
            serverId = server.Id;
            db.Set<ExternalResourceReferenceRecord>().AddRange(
                new ExternalResourceReferenceRecord { Id = Guid.NewGuid(), TenantId = tenantId, ResourceKind = "request", NativeRequestId = oldestId, Reference = "INC_SYNTH-072" },
                new ExternalResourceReferenceRecord { Id = Guid.NewGuid(), TenantId = authority.ForeignTenantId, ResourceKind = "request", NativeRequestId = oldestId, Reference = "foreign-reference" });
            await db.SaveChangesAsync(ct);
        }

        var client = authority.LocalAccount;
        var elapsed = Stopwatch.StartNew();
        var pageBytes = await client.GetByteArrayAsync("/api/v1/requests/history", ct);
        var pageMs = elapsed.Elapsed.TotalMilliseconds;
        var first = JsonSerializer.Deserialize<RequestHistoryPage>(pageBytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(first);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(622, first.TotalMatches);
        Assert.Equal(new RequestHistoryCounts(622, 621, 0, 1), first.Counts);
        Assert.Equal(first.Items.OrderByDescending(row => row.Id), first.Items);
        Assert.All(first.Items, row => Assert.Equal(tenantId, row.TargetTenantId));

        var next = await ReadAsync("/api/v1/requests/history?page=2&pageSize=50");
        Assert.Equal(50, next.Items.Count);
        Assert.True(next.Items[0].Id < first.Items[^1].Id);
        var last = await ReadAsync("/api/v1/requests/history?page=99&pageSize=100");
        Assert.Equal(7, last.Page);
        Assert.Equal(22, last.Items.Count);
        Assert.Equal(unreadId, last.Items[^2].Id);
        Assert.Null(last.Items[^2].LatestEvent);
        Assert.Equal(oldestId, last.Items[^1].Id);

        foreach (var query in new[] { "inc_synth-072", "FABRIC synchronization" })
        {
            var match = await ReadAsync($"/api/v1/requests/history?status=Failed&search={Uri.EscapeDataString(query)}");
            var item = Assert.Single(match.Items);
            Assert.Equal(oldestId, item.Id);
            Assert.Equal((ulong)oldRunId, item.JobRunId);
            Assert.Equal(622, match.Counts.Total);
        }
        Assert.Empty((await ReadAsync("/api/v1/requests/history?search=foreign-reference")).Items);
        Assert.Empty((await ReadAsync($"/api/v1/requests/history?tenantId={authority.ForeignTenantId}")).Items);
        using var integration = authority.CredentialClient();
        using var rejectedCredential = await integration.GetAsync("/api/v1/requests/history", ct);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedCredential.StatusCode);
        using var forbidden = await client.GetAsync($"/api/v1/requests/{unauthorizedId}", ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var badSize = await client.GetAsync("/api/v1/requests/history?pageSize=75", ct);
        Assert.Equal(HttpStatusCode.BadRequest, badSize.StatusCode);

        await using (var check = authority.Host.Services.CreateAsyncScope())
        {
            var db = check.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            Assert.Null(await db.Requests.Where(row => row.Id == unreadId).Select(row => row.ProtectedJobInputsJson).SingleAsync(ct));
        }
        var detail = await client.GetStringAsync($"/api/v1/requests/{unreadId}", ct);
        Assert.DoesNotContain("synthetic-legacy-value", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic diagnostic awaiting legacy redaction", detail, StringComparison.Ordinal);

        elapsed.Restart();
        var legacyBytes = await client.GetByteArrayAsync("/api/v1/requests", ct);
        var legacyMs = elapsed.Elapsed.TotalMilliseconds;
        using var legacy = JsonDocument.Parse(legacyBytes);
        Assert.Equal(622, legacy.RootElement.GetArrayLength());
        Assert.True(pageBytes.Length < legacyBytes.Length);
        output.WriteLine($"Synthetic HTTP history on 622 authorized rows. Array {legacyBytes.Length} bytes, {legacyMs:F0} ms. Page {pageBytes.Length} bytes, {pageMs:F0} ms for {first.Items.Count} rows.");

        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        var serverHistory = await administrator.GetFromJsonAsync<RequestHistoryPage>("/api/v1/requests/history?search=server-history-fixture", ct);
        Assert.Equal(serverId, Assert.Single(Assert.IsType<RequestHistoryPage>(serverHistory).Items).Id);

        async Task<RequestHistoryPage> ReadAsync(string path) =>
            Assert.IsType<RequestHistoryPage>(await client.GetFromJsonAsync<RequestHistoryPage>(path, ct));
    }

    private static RequestRecord MakeRequest(int? tenant, DateTimeOffset date, string status = "Pending") =>
        new() { SourceSystem = "synthetic-intake", TargetClientIdentity = "synthetic-host", TargetTenantId = tenant,
            JobDefinitionId = "", Status = status, CreatedAtUtc = date, UpdatedAtUtc = date };
}
