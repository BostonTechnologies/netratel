using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Diagnostics;
using MudBlazor;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Web.Services.Authentication;
using System.Net;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Contracts.Tasks;

namespace NetRatel.Web.Services.Search;

public sealed class GlobalSearchService : IGlobalSearchService
{
    private const int PerGroupLimit = 5;
    private const int FetchLimit = PerGroupLimit + 1;
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromMilliseconds(1200);

    private static readonly SectionDefinition[] Sections =
    [
        new("tenants", "Tenants", Icons.Material.Filled.Business, "/tenants"),
        new("clients", "Clients", Icons.Material.Filled.Devices, "/clients"),
        new("scripts", "Scripts", Icons.Material.Filled.Terminal, "/scriptlibrary"),
        new("jobs", "Jobs", Icons.Material.Filled.Work, "/jobs"),
        new("requests", "Requests", Icons.Material.Filled.Hub, "/requests"),
        new("automation", "Related automation", Icons.Material.Filled.Link, "/search"),
        new("tasks", "Tasks", Icons.Material.Filled.TaskAlt, "/tasks/history"),
        new("alerts", "Monitoring alerts", Icons.Material.Filled.NotificationsActive, "/monitoring"),
        new("flows", "Flows", Icons.Material.Filled.AccountTree, "/flows"),
        new("investigations", "AI Ops", Icons.Material.Filled.Psychology, "/ai/ops")
    ];

    private readonly IHttpClientFactory _clientFactory;
    private readonly ILogger<GlobalSearchService> _logger;

    public GlobalSearchService(IHttpClientFactory clientFactory, ILogger<GlobalSearchService> logger)
    {
        _clientFactory = clientFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<GlobalSearchGroup>> SearchAsync(string? query, CancellationToken cancellationToken = default)
    {
        var groups = new Dictionary<string, GlobalSearchGroup>(StringComparer.Ordinal);
        await foreach (var group in SearchIncrementalAsync(query, cancellationToken))
        {
            groups[group.Key] = group;
        }

        return Sections.Where(s => groups.TryGetValue(s.Key, out var group) && !group.Suppressed)
            .Select(s => groups[s.Key]).ToList();
    }

    public async Task<WorkspaceReadCapabilities?> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            return await _clientFactory.CreateClient("OrchestratorApi")
                .GetFromJsonAsync<WorkspaceReadCapabilities>("/api/v1/global-search/capabilities", timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or ReauthRequiredException or System.Text.Json.JsonException)
        {
            _logger.LogDebug("Search capabilities could not be verified ({FailureType}).", error.GetType().Name);
            return null;
        }
    }

    public async IAsyncEnumerable<GlobalSearchGroup> SearchIncrementalAsync(
        string? query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var term = query?.Trim();
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        var admitted = Sections.Where(section => capabilities?.SearchSections?.Contains(section.Key, StringComparer.Ordinal) == true).ToArray();
        if (admitted.Length == 0) yield break;
        if (string.IsNullOrWhiteSpace(term))
        {
            foreach (var section in admitted)
            {
                yield return EmptyGroup(section);
            }

            yield break;
        }

        var overall = Stopwatch.StartNew();
        var queryHash = QueryHash(term);
        _logger.LogInformation(
            "Global search started. QueryLength={QueryLength} QueryHash={QueryHash}",
            term.Length,
            queryHash);

        var http = _clientFactory.CreateClient("OrchestratorApi");
        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        foreach (var section in admitted)
        {
            yield return LoadingGroup(section, term);
        }

        var tasks = admitted
            .Select(section => SearchSectionWithTimeoutAsync(http, section, term, queryHash, searchCts.Token))
            .ToList();

        try
        {
            while (tasks.Count > 0)
            {
                var completed = await Task.WhenAny(tasks).WaitAsync(cancellationToken);
                tasks.Remove(completed);
                yield return await completed;
            }
        }
        finally
        {
            overall.Stop();
            await searchCts.CancelAsync();
            _logger.LogInformation(
                "Global search completed. QueryLength={QueryLength} QueryHash={QueryHash} ElapsedMs={ElapsedMs}",
                term.Length,
                queryHash,
                overall.ElapsedMilliseconds);
        }
    }

    private async Task<GlobalSearchGroup> SearchSectionWithTimeoutAsync(
        HttpClient http,
        SectionDefinition section,
        string term,
        string queryHash,
        CancellationToken cancellationToken)
    {
        var source = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(SourceTimeout);

        try
        {
            var group = await SearchSectionAsync(http, section.Key, term, timeoutCts.Token);
            source.Stop();
            _logger.LogInformation(
                "Global search source completed. Section={Section} QueryLength={QueryLength} QueryHash={QueryHash} ResultCount={ResultCount} Continue={Continue} TimedOut={TimedOut} ElapsedMs={ElapsedMs}",
                section.Key,
                term.Length,
                queryHash,
                group.Results.Count,
                group.ContinueHref is not null,
                false,
                source.ElapsedMilliseconds);
            return group;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            source.Stop();
            _logger.LogWarning(
                "Global search source timed out. Section={Section} QueryLength={QueryLength} QueryHash={QueryHash} ResultCount={ResultCount} Continue={Continue} TimedOut={TimedOut} ElapsedMs={ElapsedMs}",
                section.Key,
                term.Length,
                queryHash,
                0,
                true,
                true,
                source.ElapsedMilliseconds);
            return TimeoutGroup(section, term);
        }
        catch (Exception error) when (error is ReauthRequiredException or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
        {
            return EmptyGroup(section) with { Suppressed = true };
        }
        catch (Exception ex)
        {
            source.Stop();
            _logger.LogWarning(
                ex,
                "Global search source completed. Section={Section} QueryLength={QueryLength} QueryHash={QueryHash} ResultCount={ResultCount} Continue={Continue} TimedOut={TimedOut} ElapsedMs={ElapsedMs}",
                section.Key,
                term.Length,
                queryHash,
                0,
                false,
                false,
                source.ElapsedMilliseconds);
            return BuildGroup(section.Key, term, [], totalCount: 0);
        }
    }

    private async Task<GlobalSearchGroup> SearchSectionAsync(HttpClient http, string key, string term, CancellationToken cancellationToken)
    {
        return key switch
        {
            "tenants" => BuildGroup(key, term, await ReadPageAsync<TenantDto>(http, BuildUrl(key, term), cancellationToken), MatchTenants),
            "clients" => BuildGroup(key, term, await ReadPageAsync<GlobalSearchAgentDto>(http, BuildUrl(key, term), cancellationToken), MatchClients),
            "scripts" => BuildGroup(key, term, await ReadPageAsync<ScriptDto>(http, BuildUrl(key, term), cancellationToken), MatchScripts),
            "jobs" => BuildGroup(key, term, await ReadPageAsync<JobDto>(http, BuildUrl(key, term), cancellationToken), MatchJobs),
            "requests" => BuildGroup(key, term, await ReadPageAsync<GlobalSearchRequestDto>(http, BuildUrl(key, term), cancellationToken), MatchRequests),
            "automation" => BuildGroup(key, term, await ReadPageAsync<AutomationResourceSearchDto>(http, BuildUrl(key, term), cancellationToken), MatchAutomation),
            "tasks" => BuildGroup(key, term, await ReadPageAsync<TaskDto>(http, BuildUrl(key, term), cancellationToken), MatchTasks),
            "alerts" => BuildGroup(key, term, await ReadPageAsync<GlobalSearchAlertDto>(http, BuildUrl(key, term), cancellationToken), MatchAlerts),
            "flows" => BuildGroup(key, term, await ReadPageAsync<GlobalSearchFlowDto>(http, BuildUrl(key, term), cancellationToken), MatchFlows),
            "investigations" => BuildGroup(key, term, await ReadPageAsync<GlobalSearchInvestigationDto>(http, BuildUrl(key, term), cancellationToken), MatchInvestigations),
            _ => BuildGroup(key, term, [], totalCount: 0)
        };
    }

    private async Task<PagedResult<T>> ReadPageAsync<T>(HttpClient http, string url, CancellationToken cancellationToken)
    {
        try
        {
            return await http.GetFromJsonAsync<PagedResult<T>>(url, cancellationToken)
                ?? new PagedResult<T>([], 1, FetchLimit, 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } or ReauthRequiredException))
        {
            _logger.LogWarning(ex, "Global search source {Url} failed.", url);
            return new PagedResult<T>([], 1, FetchLimit, 0);
        }
    }

    private static GlobalSearchGroup BuildGroup<T>(string key, string term, PagedResult<T> page, Func<IReadOnlyList<T>, string, IEnumerable<ScoredResult>> matcher) =>
        BuildGroup(key, term, matcher(page.Items, term), page.TotalCount);

    private static GlobalSearchGroup BuildGroup(string key, string term, IEnumerable<ScoredResult> results, int totalCount)
    {
        var section = Sections.First(s => s.Key == key);
        var ordered = results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Result.Title, StringComparer.OrdinalIgnoreCase)
            .Take(PerGroupLimit + 1)
            .Select(r => r.Result)
            .ToList();
        var hasMore = totalCount > PerGroupLimit || ordered.Count > PerGroupLimit;

        return new GlobalSearchGroup(
            section.Key,
            section.Title,
            section.Icon,
            section.Href,
            ordered.Take(PerGroupLimit).ToList(),
            hasMore ? ContinueHref(section, term) : null,
            totalCount);
    }

    private static GlobalSearchGroup EmptyGroup(SectionDefinition section) =>
        new(section.Key, section.Title, section.Icon, section.Href, []);

    private static GlobalSearchGroup LoadingGroup(SectionDefinition section, string term) =>
        new(section.Key, section.Title, section.Icon, section.Href, [], ContinueHref(section, term), null, IsLoading: true);

    private static GlobalSearchGroup TimeoutGroup(SectionDefinition section, string term) =>
        new(section.Key, section.Title, section.Icon, section.Href, [], ContinueHref(section, term), null, IsLoading: false, TimedOut: true);

    private static string BuildUrl(string key, string term) =>
        $"/api/v1/global-search/{key}?q={Escape(term)}&pageSize={FetchLimit}";

    private static string ContinueHref(SectionDefinition section, string term)
    {
        if (section.Key is "alerts" or "flows" or "investigations" or "automation")
            return $"/search?section={section.Key}&search={Escape(term)}";
        var separator = section.Href.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{section.Href}{separator}search={Escape(term)}";
    }

    // Matching includes metadata that the server deliberately does not repeat in every
    // snippet. Retain its authorized matches while giving title matches higher rank.
    private static IEnumerable<ScoredResult> MatchAlerts(IEnumerable<GlobalSearchAlertDto> rows, string term) =>
        rows.Select(row => new ScoredResult(Math.Max(1, Score(term, row.Title, [row.Title, row.TenantName, row.ClientName, row.Resource, row.Severity, row.State])),
            new GlobalSearchResult("Monitoring alerts", row.Title, Join(row.TenantName, row.ClientName), Join(row.Severity, row.State, row.Resource),
                $"/monitoring?tenantId={row.TenantId}&alert={row.OccurrenceId:D}", Icons.Material.Filled.NotificationsActive)));

    private static IEnumerable<ScoredResult> MatchFlows(IEnumerable<GlobalSearchFlowDto> rows, string term) =>
        rows.Select(row => new ScoredResult(Math.Max(1, Score(term, row.Title, [row.Title, row.TenantName, row.FlowId.ToString()])),
            new GlobalSearchResult("Flows", row.Title, row.TenantName,
                Join(row.Enabled ? "Enabled" : "Disabled", row.PublishedVersionNumber > 0 ? $"Published v{row.PublishedVersionNumber}" : "Draft"),
                $"/flows?tenantId={row.TenantId}&draftId={row.FlowId:D}", Icons.Material.Filled.AccountTree)));

    private static IEnumerable<ScoredResult> MatchInvestigations(IEnumerable<GlobalSearchInvestigationDto> rows, string term) =>
        rows.Select(row => new ScoredResult(Math.Max(1, Score(term, row.Title, [row.Title, row.TenantName, row.ClientContext, row.State])),
            InvestigationResult(row)));

    internal static GlobalSearchResult InvestigationResult(GlobalSearchInvestigationDto row) => row.IsGeneralChat
        ? new("Chat", row.Title, row.TenantName, Join("Chat", row.State),
            $"/ai/chat?tenantId={row.TenantId}&chat={row.InvestigationId:D}", Icons.Material.Filled.ChatBubbleOutline)
        : new("AI investigations", row.Title, Join(row.TenantName, row.ClientContext), row.State,
            $"/ai/ops?tenantId={row.TenantId}&investigation={row.InvestigationId:D}", Icons.Material.Filled.Psychology);

    private static IEnumerable<ScoredResult> MatchTenants(IEnumerable<TenantDto> tenants, string term)
    {
        foreach (var tenant in tenants)
        {
            var fields = new[]
            {
                tenant.Name,
                tenant.Description,
                tenant.Location,
                tenant.ContactPerson,
                tenant.ContactEmail,
                tenant.TenantId.ToString(CultureInfo.InvariantCulture)
            }.Concat(tenant.Domains ?? []);

            var score = Score(term, tenant.Name, fields);
            if (score <= 0)
            {
                continue;
            }

            yield return new ScoredResult(score, new GlobalSearchResult(
                "Tenants",
                tenant.Name,
                tenant.Location,
                tenant.ContactPerson ?? tenant.ContactEmail,
                $"/tenants?search={Escape(tenant.Name)}",
                Icons.Material.Filled.Business));
        }
    }

    private static IEnumerable<ScoredResult> MatchClients(IEnumerable<GlobalSearchAgentDto> clients, string term)
    {
        foreach (var client in clients)
        {
            var title = FirstNonEmpty(client.DisplayName, client.HostName) ?? "Unnamed Agent";
            var fields = new[]
            {
                client.DisplayName,
                client.HostName,
                client.TenantName,
                client.OperatingSystem,
                client.AgentVersion,
                client.AgentId.ToString()
            };

            var score = Score(term, title, fields);
            if (score <= 0)
            {
                continue;
            }

            yield return new ScoredResult(score, new GlobalSearchResult(
                "Clients",
                title,
                client.TenantName,
                FirstNonEmpty(client.HostName, client.OperatingSystem),
                $"/clients?search={Escape(FirstNonEmpty(client.DisplayName, client.HostName) ?? title)}",
                Icons.Material.Filled.Devices));
        }
    }

    private static IEnumerable<ScoredResult> MatchScripts(IEnumerable<ScriptDto> scripts, string term)
    {
        foreach (var script in scripts)
        {
            var fields = new[] { script.Name, script.FolderPath, script.Description, script.ScriptType };
            var score = Score(term, script.Name, fields);
            if (score <= 0)
            {
                continue;
            }

            yield return new ScoredResult(score, new GlobalSearchResult(
                "Scripts",
                script.Name,
                NormalizeFolder(script.FolderPath),
                script.ScriptType,
                $"/scriptlibrary?search={Escape(script.Name)}",
                Icons.Material.Filled.Terminal));
        }
    }

    private static IEnumerable<ScoredResult> MatchJobs(IEnumerable<JobDto> jobs, string term)
    {
        foreach (var job in jobs)
        {
            var fields = new[]
            {
                job.Name,
                job.FolderPath,
                job.Description,
                job.TenantDisplayName,
                job.ClientDisplayName,
                job.AgentId?.ToString(),
                job.ClientIdentity
            };
            var score = Score(term, job.Name, fields);
            if (score <= 0)
            {
                continue;
            }

            yield return new ScoredResult(score, new GlobalSearchResult(
                "Jobs",
                job.Name,
                NormalizeFolder(job.FolderPath),
                FirstNonEmpty(job.TenantDisplayName, job.ClientDisplayName),
                $"/jobs?search={Escape(job.Name)}",
                Icons.Material.Filled.Work));
        }
    }

    private static IEnumerable<ScoredResult> MatchAutomation(IEnumerable<AutomationResourceSearchDto> rows, string term) =>
        rows.Select(row => new ScoredResult(row.Reference.Equals(term, StringComparison.OrdinalIgnoreCase) ? 100 : 60,
            new GlobalSearchResult("Related automation", row.Title, row.ReferenceKind + " · " + row.Reference,
                row.ResourceKind, row.Url, Icons.Material.Filled.Link)));

    private static IEnumerable<ScoredResult> MatchRequests(IEnumerable<GlobalSearchRequestDto> requests, string term)
    {
        foreach (var request in requests)
        {
            var title = $"Request #{request.Id}";
            var summary = FirstNonEmpty(request.JobDefinitionId, request.ResultMessage, request.AgentDisplayName);
            var fields = new[]
            {
                request.Id.ToString(CultureInfo.InvariantCulture),
                request.SourceSystem,
                request.JobDefinitionId,
                request.ExecutionId,
                request.Status,
                request.ResultMessage,
                request.TenantName,
                request.AgentDisplayName,
                request.AgentHostName,
                request.AgentId?.ToString(),
                request.LegacyTargetIdentity
            };

            var score = Score(term, title, fields);
            if (score <= 0)
            {
                continue;
            }

            var searchValue = request.Id.ToString(CultureInfo.InvariantCulture);
            yield return new ScoredResult(score, new GlobalSearchResult(
                "Requests",
                title,
                summary,
                request.Status,
                $"/requests?search={Escape(searchValue)}",
                Icons.Material.Filled.Hub));
        }
    }

    private static IEnumerable<ScoredResult> MatchTasks(IEnumerable<TaskDto> tasks, string term)
    {
        foreach (var task in tasks)
        {
            var fields = new[]
            {
                task.RequestId,
                task.TaskType,
                task.Status,
                task.ClientIdentity,
                task.ClientDisplayName,
                task.ClientHostName,
                task.ClientName,
                task.StatusMessage,
                task.AgentId?.ToString()
            };
            var score = Score(term, task.TaskType, fields);
            if (score <= 0)
            {
                continue;
            }

            yield return new ScoredResult(score, new GlobalSearchResult(
                "Tasks",
                task.TaskType,
                task.RequestId,
                FirstNonEmpty(task.Status, task.ClientDisplayName, task.ClientName),
                $"/tasks/request/{Escape(task.RequestId)}",
                Icons.Material.Filled.TaskAlt));
        }
    }

    private static int Score(string term, string? title, IEnumerable<string?> fields)
    {
        var score = 0;
        if (StartsWith(title, term))
        {
            score += 100;
        }
        else if (Contains(title, term))
        {
            score += 70;
        }

        foreach (var field in fields)
        {
            if (StartsWith(field, term))
            {
                score += 30;
            }
            else if (Contains(field, term))
            {
                score += 15;
            }
        }

        return score;
    }

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool StartsWith(string? value, string term) =>
        !string.IsNullOrWhiteSpace(value) && value.StartsWith(term, StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string Join(params string?[] values) => string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string NormalizeFolder(string? folder) =>
        string.IsNullOrWhiteSpace(folder) ? "Root" : folder.Trim('/');

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string QueryHash(string term)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(term.ToUpperInvariant()));
        return Convert.ToHexString(bytes.AsSpan(0, 6));
    }

    private sealed record SectionDefinition(string Key, string Title, string Icon, string Href);

    private sealed record ScoredResult(int Score, GlobalSearchResult Result);
}
