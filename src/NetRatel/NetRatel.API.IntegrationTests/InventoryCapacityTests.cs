using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure.Persistence;
using NetRatel.API.Services;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.SoftwareInventory;
using Xunit;

/// <summary>Opt-in, disposable. Uses the real host, bearer validation, wire codec, queue and PostgreSQL.</summary>
[Collection(ApiIntegrationCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class InventoryCapacityTests(ApiFactory factory, ITestOutputHelper output)
{
    [Fact]
    public async Task Ten_tenants_enrol_replay_drain_and_poll()
    {
        static int Setting(string name, int fallback, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable("INVENTORY_" + name), out var n) && n > 0 && n <= max ? n : fallback;
        var size = Setting("AGENTS", 100, 5000);
        var count = Setting("PACKAGES", 110, 2000);
        var rounds = Setting("ROUNDS", 3, 100);
        var concurrent = Setting("CONCURRENCY", 8, 128);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var ct = timeout.Token;
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?> { ["NetRatelAkka:ActorSystemName"] = "InventoryCapacity" });
        using var client = host.CreateClient();
        using var admin = await host.CreateLocalAdministratorClientAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenants = Enumerable.Range(1, 10).Select(i => new Tenant { Name = $"Load {i}" }).ToArray();
        db.AddRange(tenants);
        await db.SaveChangesAsync(ct);
        var agents = Enumerable.Range(0, size).Select(i => new Agent { Id = Guid.NewGuid(), TenantId = tenants[i % 10].Id,
            Name = $"Synthetic {i}", CreatedAtUtc = DateTimeOffset.UtcNow }).ToArray();
        db.AddRange(agents);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var ids = tenants.Select(t => t.Id).ToArray();
        var progress = new ConcurrentDictionary<Guid, long>();
        var idle = new ConcurrentBag<double>();
        var uploads = new ConcurrentBag<double>();
        var claims = new ConcurrentBag<double>();
        var completed = new ConcurrentBag<double>();
        var busy = 0;
        var peak = 0;
        var connections = 0;
        var locks = 0;
        var memory = 0L;
        var maxSlots = 0;
        var disk = 0L;
        var reserved = 0;
        var maxStaged = 0L;
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = concurrent, CancellationToken = ct };
        var packages = Enumerable.Range(0, count).Select(i => new SoftwarePackage($"Tool {i}", "1.0", "Example", "x64",
            $"package{i}", "registry")).ToArray();
        var linux = packages.Select(p => p with { Source = "dpkg" }).ToArray();
        var initial = Stopwatch.GetTimestamp();
        Task Enrol() => Parallel.ForEachAsync(Enumerable.Range(0, size), parallel, async (i, token) =>
        {
            var a = agents[i];
            var work = await SendAsync<SoftwareScanWork>(a, null, claims, token);
            var chunks = SoftwareInventoryWire.Encode(work.CollectionId!.Value,
                i % 2 == 0 ? new(packages, true, "windows", []) : new(linux, true, "linux", []), DateTimeOffset.UtcNow);
            progress[a.Id] = Stopwatch.GetTimestamp();
            foreach (var chunk in (i % 4 == 0 ? chunks.Reverse() : chunks).Append(chunks[0]))
            {
                var receipt = await SendAsync<SoftwareChunkAcknowledgement>(a, chunk, uploads, token);
                Assert.True(receipt.Accepted);
                Assert.Equal(chunk.CollectionId, receipt.CollectionId);
                Assert.Equal(chunk.Index, receipt.Index);
            }
        });
        var burst = Enrol();
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        var seen = new HashSet<Guid>();
        while (seen.Count < size)
        {
            if (burst.IsFaulted) await burst;
            var rows = await db.Set<SoftwareInventoryScanRecord>().AsNoTracking().Where(s => ids.Contains(s.TenantId))
                .Select(s => new { s.AgentId, s.Status, s.StagedBytes }).ToListAsync(ct);
            peak = Math.Max(peak, rows.Count(s => s.Status is "Queued" or "Finalizing"));
            maxStaged = Math.Max(maxStaged, rows.Sum(s => s.StagedBytes));
            foreach (var row in rows.Where(r => r.Status == "Complete" && seen.Add(r.AgentId)))
                completed.Add(Stopwatch.GetElapsedTime(progress[row.AgentId]).TotalMilliseconds);
            Assert.DoesNotContain(rows, r => r.Status is "Partial" or "Error");
            await SampleAsync();
            if (seen.Count < size) await clock.WaitForNextTickAsync(ct);
        }
        await burst;
        var elapsed = Stopwatch.GetElapsedTime(initial);
        Assert.Equal(size * count, await db.Set<SoftwareInstallationRecord>().CountAsync(x => ids.Contains(x.TenantId), ct));
        Assert.Equal(size * count, await db.Set<SoftwareInventoryChangeRecord>().CountAsync(x => ids.Contains(x.TenantId), ct));
        for (var r = 0; r < rounds; r++)
        {
            await Parallel.ForEachAsync(agents, parallel, async (a, token) =>
                Assert.Null((await SendAsync<SoftwareScanWork>(a, null, idle, token)).CollectionId));
            await SampleAsync();
        }
        var duration = watch.Elapsed.TotalSeconds;
        var manual = new ConcurrentBag<double>();
        var requested = new Dictionary<Guid, long>();
        var scheduler = scope.ServiceProvider.GetRequiredService<SoftwareInventoryService>();
        var hints = scope.ServiceProvider.GetRequiredService<InventoryPipeline>();
        var sample = agents.Take(20).ToArray();
        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
        foreach (var a in sample)
        {
            requested.Add(a.Id, Stopwatch.GetTimestamp());
            await scheduler.RefreshAsync(a.TenantId, a.Id, true, ct);
        }
        // Sample the same per-replica hint used by a presence acknowledgement
        // on the default heartbeat cadence. This excludes actual gRPC transport.
        await heartbeat.WaitForNextTickAsync(ct);
        await Parallel.ForEachAsync(sample, parallel, async (a, token) =>
        {
            Assert.True(hints.Pending(a.TenantId, a.Id));
            Assert.NotNull((await SendAsync<SoftwareScanWork>(a, null, new(), token)).CollectionId);
            manual.Add(Stopwatch.GetElapsedTime(requested[a.Id]).TotalMilliseconds);
        });
        var receipt = JsonSerializer.Serialize(new
        {
            agents = size, packages = count, concurrent, rounds, retries = busy, queuePeak = peak, maxStaged,
            sampledConnections = connections, maxSlots, reserved, sampledLocks = locks, databaseBytes = disk,
            appWorkingSet = memory, appCpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            seconds = duration, manualHintToClaimMs = Stats(manual), scansPerSecond = size / elapsed.TotalSeconds,
            claimMs = Stats(claims), idleMs = Stats(idle), chunkMs = Stats(uploads), observedCompletionMs = Stats(completed)
        });
        output.WriteLine(receipt);
        if (Environment.GetEnvironmentVariable("INVENTORY_RECEIPT") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, receipt, ct);

        async Task SampleAsync()
        {
            process.Refresh();
            memory = Math.Max(memory, process.WorkingSet64);
            using var response = await admin.GetAsync("/api/v1/cluster/snapshot", ct);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return;
            response.EnsureSuccessStatusCode();
            var snapshot = await response.Content.ReadFromJsonAsync<ClusterSnapshot>(ct);
            if (snapshot?.Database is { } pg) { maxSlots = pg.MaxConnections; reserved = pg.Reserved; }
            disk = Math.Max(disk, await db.Database.SqlQuery<long>($"""
                SELECT pg_database_size(current_database()) AS "Value"
                """).SingleAsync(ct));
            connections = Math.Max(connections, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE backend_type='client backend'
                """).SingleAsync(ct));
            locks = Math.Max(locks, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE wait_event_type='Lock'
                """).SingleAsync(ct));
        }

        async Task<T> SendAsync<T>(Agent a, SoftwareChunkUpload? chunk, ConcurrentBag<double> timings, CancellationToken token)
        {
            var bearer = host.CreateAgentBearerToken(a.TenantId, a.Id);
            var started = Stopwatch.GetTimestamp();
            for (var attempt = 0; ; attempt++)
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v2/agent/software-inventory/" + (chunk == null ? "work" : "chunks"));
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (chunk != null) message.Content = JsonContent.Create(chunk);
                using var response = await client.SendAsync(message, token);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < 10)
                {
                    Interlocked.Increment(ref busy);
                    using var retry = new PeriodicTimer(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5));
                    await retry.WaitForNextTickAsync(token);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return (await response.Content.ReadFromJsonAsync<T>(token))!;
            }
        }

        static object Stats(ConcurrentBag<double> values)
        {
            var sorted = values.Order().ToArray();
            double P(double f) => Math.Round(sorted[(int)Math.Ceiling(f * sorted.Length) - 1], 2);
            return new { n = sorted.Length, p50 = P(.5), p95 = P(.95), p99 = P(.99) };
        }
    }
}
