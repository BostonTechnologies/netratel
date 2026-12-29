using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using Microsoft.JSInterop;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Web.Services.Monitoring;

namespace NetRatel.Web.Components.Pages.Monitoring;

public partial class MonitoringPage
{
    [Inject] private Microsoft.Extensions.Logging.ILogger<MonitoringPage> Logger { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "tenantId")] public int? RequestedTenantId { get; set; }
    [SupplyParameterFromQuery(Name = "clientId")] public Guid? RequestedClientId { get; set; }
    [SupplyParameterFromQuery(Name = "state")] public string? RequestedState { get; set; }
    [SupplyParameterFromQuery(Name = "alert")] public Guid? RequestedAlertId { get; set; }
    [SupplyParameterFromQuery(Name = "search")] public string? RequestedSearch { get; set; }
    [SupplyParameterFromQuery(Name = "severity")] public string? RequestedSeverity { get; set; }
    [SupplyParameterFromQuery(Name = "source")] public string? RequestedSource { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public string? RequestedFrom { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? RequestedTo { get; set; }
    [SupplyParameterFromQuery(Name = "pageSize")] public int? RequestedPageSize { get; set; }
    [SupplyParameterFromQuery(Name = "view")] public string? RequestedView { get; set; }
    [SupplyParameterFromQuery(Name = "timeZone")] public string? RequestedTimeZone { get; set; }
    [SupplyParameterFromQuery(Name = "metricsClient")] public Guid? RequestedMetricsClient { get; set; }
    [SupplyParameterFromQuery(Name = "metricsRange")] public string? RequestedMetricsRange { get; set; }
    [SupplyParameterFromQuery(Name = "metricsFrom")] public string? RequestedMetricsFrom { get; set; }
    [SupplyParameterFromQuery(Name = "metricsTo")] public string? RequestedMetricsTo { get; set; }
    [SupplyParameterFromQuery(Name = "metricsInterface")] public string? RequestedMetricsInterface { get; set; }
    [SupplyParameterFromQuery(Name = "metricsDiskKey")] public string? RequestedMetricsDiskKey { get; set; }
    [SupplyParameterFromQuery(Name = "metricsDisk")] public long? RequestedMetricsDisk { get; set; }
    [SupplyParameterFromQuery(Name = "metricsService")] public long? RequestedMetricsService { get; set; }
    [SupplyParameterFromQuery(Name = "metricsResource")] public string? RequestedMetricsResource { get; set; }
    private string? _appliedFilters;
    private string? _severity, _fromDate, _toDate, _filterError;
    private int _pageSize = 20;
    private bool _filtersOpen;
    private ElementReference _filtersSummary;
    private void ToggleFilters() => _filtersOpen = !_filtersOpen;
    private async Task FiltersKey(KeyboardEventArgs args)
    {
        if (args.Key != "Escape" || !_filtersOpen) return;
        _filtersOpen = false;
        try { await _filtersSummary.FocusAsync(); }
        catch (JSDisconnectedException) { return; }
    }
    private readonly HashSet<DisclosureKey> _expanded = [];
    private sealed record DisclosureKey(int TenantId, Guid RuleId, Guid AgentId, string Resource, Guid? OccurrenceId);
    private static DisclosureKey DetailKey(MonitoringSeriesState row) => new(row.Series.TenantId, row.Series.RuleId, row.Series.AgentId, row.Series.ResourceKey, row.Occurrence?.OccurrenceId);
    private static string DetailId(MonitoringSeriesState row) => "monitoring-detail-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{row.Series.TenantId}/{row.Series.RuleId:D}/{row.Series.AgentId:D}/{row.Series.ResourceKey}/{row.Occurrence?.OccurrenceId:D}")))[..24].ToLowerInvariant();
    private bool Expanded(MonitoringSeriesState row) => _expanded.Contains(DetailKey(row));
    private void ToggleDetails(MonitoringSeriesState row) { var key = DetailKey(row); if (!_expanded.Remove(key)) _expanded.Add(key); }
    private ElementReference _scrollRegion;
    private IJSObjectReference? _resultsModule, _resultsSizer;
    private Guid? _appliedQueryAlert;
    private string? _appliedQuerySearch;
    private MonitoringAlertDetailDto? _selectedAlert;
    private CancellationTokenSource? _alertRead;
    private long _alertGeneration;
    private bool _loadingAlert;
    private string? _alertError;
    private TimeZoneInfo _timeZone = TimeZoneInfo.Utc;
    private int? _appliedQueryTenant;
    private Guid? _appliedQueryClient;
    private string? _appliedQueryState;
    private string _stateFilter = "firing";
    private bool _conflict, _reviewedConflict;
    private string? _reviewDescription;
    private ulong _editorConfigurationRevision;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    private MonitoringPageState? _state;
    private MonitoringPageState State => _state ??= new(Api);
    private IReadOnlyList<MonitoringTenantDto> _tenants = [];
    private readonly CancellationTokenSource _lifetime = new();
    private string? _startupError, _editor, _editorError, _invalidField, _successMessage;
    private bool _focusInvalid;
    private ElementReference _editorRoot;
    private void IgnoreFormSubmit() { }
    private Dictionary<string, object> FieldAttributes(string field) => new()
    {
        ["data-monitoring-field"] = field,
        ["aria-invalid"] = _invalidField == field ? "true" : "false",
        ["aria-describedby"] = _invalidField == field ? $"monitoring-field-error-{field}" : ""
    };
    private RenderFragment FieldFeedback(string field) => builder =>
    {
        if (_invalidField != field || _editorError is null) return;
        builder.OpenElement(0, "small");
        builder.AddAttribute(1, "id", $"monitoring-field-error-{field}");
        builder.AddAttribute(2, "class", "monitoring-field-error");
        builder.AddContent(3, _editorError);
        builder.CloseElement();
    };
    private readonly MonitoringManagementWorkspace _managementWorkspace = new();
    private readonly NetRatel.Web.Services.Clients.ClientToolReadiness _clientToolReadiness = new();
    private string _tab = "Active", _search = "", _reason = "", _groupName = "", _deleteName = "", _deleteCollection = "";
    private string? _sourceFilter;
    private bool _interactive, _busy, _formDirty;
    private MonitoringRuleDraft? _draft;
    private MonitoringGroupDto? _originalGroup;
    private HashSet<Guid> _groupMembers = [];
    private MonitoringSeriesState? _operatorSeries;
    private Guid _deleteId, _bypassId;
    private Guid? _bypassRule, _bypassGroup, _bypassAgent, _inventoryAgent;
    private string _bypassResource = "";
    private int? _bypassMinutes = 60;
    private long _editorGeneration, _inventoryGeneration;
    private ulong? _pendingWatchAtSaveRevision;
    private int _pendingWatchAtSaveTenant;
    private CancellationTokenSource? _inventoryRead;
    private string _inventoryNote = "Suggestions read cached inventory only. No collection is requested.";
    private IReadOnlyList<ClientServiceObservation> _serviceSuggestions = [];
    private static readonly ClientServiceState[] ExpectedStateOptions = [ClientServiceState.Running, ClientServiceState.Stopped, ClientServiceState.Failed, ClientServiceState.Starting, ClientServiceState.Stopping, ClientServiceState.Paused];
    private string TenantName => _tenants.FirstOrDefault(tenant => tenant.TenantId == State.TenantId)?.Name ?? "Tenant";
    private string SubmitText => _editor switch { "ack" => "Acknowledge", "clear" => "Clear alert", "delete" => "Remove", "bypass" => "Apply bypass", _ => "Save changes" };
    private string EditorTitle => _editor switch { "rule" => _draft?.Original is null ? "New monitoring rule" : $"Edit {_draft!.Name}", "group" => _originalGroup is null ? "New client group" : $"Edit {_groupName}", "ack" => "Acknowledge occurrence", "clear" => "Clear occurrence", "delete" => "Remove configuration", _ => "Bypass" };
    // Matching and ordering belong to the persistence query. Never filter a downloaded page here.
    private IEnumerable<MonitoringSeriesState> ActiveRows => State.Snapshot?.Series.Items ?? [];
    private int HistoryCount => State.Snapshot is { } snapshot ? snapshot.History.Items.Length + (snapshot.History.Audits.IsDefault ? 0 : snapshot.History.Audits.Length) : 0;
    private int FilterCount => (State.ClientFilter is null ? 0 : 1) + (string.IsNullOrWhiteSpace(_search) ? 0 : 1) + (_severity is null ? 0 : 1) + (_sourceFilter is null ? 0 : 1) + (string.IsNullOrEmpty(_fromDate) ? 0 : 1) + (string.IsNullOrEmpty(_toDate) ? 0 : 1);
    private string QuerySignature => string.Join("|", RequestedSeverity, RequestedSource, RequestedFrom, RequestedTo, RequestedPageSize, RequestedView, RequestedTimeZone);
    private void ReadQueryFields()
    {
        _stateFilter = NormalizeStateFilter(RequestedState); _search = RequestedSearch ?? "";
        _severity = Enum.TryParse<MonitoringSeverity>(RequestedSeverity, true, out var severity) && Enum.IsDefined(severity) ? severity.ToString() : null;
        _sourceFilter = Enum.TryParse<MonitoringSource>(RequestedSource, true, out var source) && Enum.IsDefined(source) ? source.ToString() : null;
        _fromDate = RequestedFrom; _toDate = RequestedTo; _pageSize = RequestedPageSize is 20 or 50 or 100 ? RequestedPageSize.Value : 20;
        _tab = RequestedView?.ToUpperInvariant() switch { "HISTORY" => "History", "MANAGE" => "Manage", "METRICS" => "Metrics", _ => "Active" };
        if (!string.IsNullOrWhiteSpace(RequestedTimeZone))
            try { _timeZone = TimeZoneInfo.FindSystemTimeZoneById(RequestedTimeZone); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { _filterError = "The linked timezone is unavailable. Choose dates in the displayed timezone."; }
    }
    private MonitoringQueryDto BuildQuery(int tenant)
    {
        var dates = MonitoringDateRange.ToUtc(_fromDate, _toDate, _timeZone);
        return new(tenant, _stateFilter switch { "all" => MonitoringView.Active, "pending" => MonitoringView.Pending, "unknown" => MonitoringView.Unknown, "suppressed" => MonitoringView.Suppressed, "offline" => MonitoringView.Offline, _ => MonitoringView.Firing },
            State.ClientFilter, Enum.TryParse<MonitoringSeverity>(_severity, out var severity) ? severity : null, _search, dates.FromUtc, dates.ToExclusiveUtc, MonitoringSort.SeriesIdentity, _pageSize)
            { Source = Enum.TryParse<MonitoringSource>(_sourceFilter, out var source) ? source : null };
    }
    private string FilterUrl(bool includeAlert = false)
    {
        var pairs = new List<KeyValuePair<string, string>> { new("tenantId", State.TenantId.ToString()), new("state", _stateFilter), new("pageSize", _pageSize.ToString()), new("view", _tab.ToLowerInvariant()), new("timeZone", _timeZone.Id) };
        if (State.ClientFilter is { } client) pairs.Add(new("clientId", client.ToString("D")));
        if (!string.IsNullOrWhiteSpace(_search)) pairs.Add(new("search", _search));
        if (_severity is not null) pairs.Add(new("severity", _severity));
        if (_sourceFilter is not null) pairs.Add(new("source", _sourceFilter));
        if (!string.IsNullOrEmpty(_fromDate)) pairs.Add(new("from", _fromDate));
        if (!string.IsNullOrEmpty(_toDate)) pairs.Add(new("to", _toDate));
        if (includeAlert && RequestedAlertId is { } alert) pairs.Add(new("alert", alert.ToString("D")));
        var currentQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        if (!int.TryParse(currentQuery.GetValueOrDefault("tenantId"), out var linkedTenant) || linkedTenant == State.TenantId)
            foreach (var pair in currentQuery.Where(pair => pair.Key.StartsWith("manage", StringComparison.Ordinal) || pair.Key.StartsWith("metrics", StringComparison.Ordinal)))
                pairs.Add(new(pair.Key, pair.Value.ToString()));
        return "monitoring?" + string.Join("&", pairs.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
    }
    private void PersistFilters(bool includeAlert = false)
    {
        RequestedTenantId = State.TenantId; RequestedClientId = State.ClientFilter; RequestedState = _stateFilter; RequestedSearch = _search;
        RequestedSeverity = _severity; RequestedFrom = _fromDate; RequestedTo = _toDate; RequestedPageSize = _pageSize; RequestedView = _tab.ToLowerInvariant(); RequestedTimeZone = _timeZone.Id;
        RequestedSource = _sourceFilter;
        if (!includeAlert) RequestedAlertId = null;
        RememberQuery(); Navigation.NavigateTo(FilterUrl(includeAlert));
    }
    private async Task ApplyFilters()
    {
        try
        {
            var query = BuildQuery(State.TenantId).Normalize();
            _filterError = null; FenceAlert(); PersistFilters();
            await State.SetQueryAsync(query);
        }
        catch (ArgumentException error) { FenceAlert(); _expanded.Clear(); State.ClearScope(State.TenantId); _filterError = error.Message == "invalid_monitoring_query" ? "Check the selected filters and dates." : error.Message; }
    }
    private Task SearchChanged(ChangeEventArgs args) { _search = args.Value?.ToString() ?? ""; return ApplyFilters(); }
    private Task SeverityChanged(ChangeEventArgs args) { _severity = string.IsNullOrWhiteSpace(args.Value?.ToString()) ? null : args.Value!.ToString(); return ApplyFilters(); }
    private Task SourceChanged(ChangeEventArgs args) { _sourceFilter = string.IsNullOrWhiteSpace(args.Value?.ToString()) ? null : args.Value!.ToString(); return ApplyFilters(); }
    private Task FromChanged(ChangeEventArgs args) { _fromDate = args.Value?.ToString(); return ApplyFilters(); }
    private Task ToChanged(ChangeEventArgs args) { _toDate = args.Value?.ToString(); return ApplyFilters(); }
    private Task ClientChanged(Guid? id) { State.ClientFilter = id; return ApplyFilters(); }
    private Task PageSizeChanged(ChangeEventArgs args) { _pageSize = int.TryParse(args.Value?.ToString(), out var size) && size is 20 or 50 or 100 ? size : 20; return ApplyFilters(); }
    private Task ClearFilters() { _search = ""; _severity = _sourceFilter = _fromDate = _toDate = null; State.ClientFilter = null; _stateFilter = "firing"; return ApplyFilters(); }
    private async Task ChangeTab(string tab)
    {
        if (_tab == tab || !TabAvailable(tab, VisiblePermissions)) return;
        _tab = tab;
        if (tab == "Metrics") FenceAlert();
        PersistFilters(includeAlert: true);
        if (tab != "Metrics") await LoadRequestedAlert();
    }

    private string MetricsLink(int tenant, Guid agent, string resource, MonitoringOccurrenceDto occurrence)
    {
        var at = occurrence.RaisedAtUtc;
        var from = at.AddHours(-1);
        var to = at.AddHours(1) < DateTimeOffset.UtcNow ? at.AddHours(1) : DateTimeOffset.UtcNow;
        return Navigation.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            ["view"] = "metrics", ["tenantId"] = tenant, ["metricsClient"] = agent, ["metricsRange"] = "custom",
            ["metricsDiskKey"] = occurrence.RaisedEvidence.DiskFacts?.Metadata?.CapacityKey,
            ["metricsResource"] = resource, ["metricsFrom"] = from.ToString("O"), ["metricsTo"] = to.ToString("O"),
            ["metricsInterface"] = null, ["metricsDisk"] = null, ["metricsService"] = null
        });
    }

    private async Task LoadAlertWorkspaceAsync(int tenant)
    {
        try { State.Query = BuildQuery(tenant).Normalize(); _filterError = null; }
        catch (ArgumentException error) { State.ClearScope(tenant); _filterError = error.Message; return; }
        await State.SelectTenantAsync(tenant);
        if (State.Snapshot is { } snapshot && !TabAvailable(_tab, snapshot.Permissions))
            _tab = new[] { "Active", "History", "Metrics", "Manage" }.FirstOrDefault(tab => TabAvailable(tab, snapshot.Permissions)) ?? "Active";
        await LoadRequestedAlert();
    }

    private MonitoringPermissionsDto? VisiblePermissions => State.Loading ? null : State.Snapshot?.Permissions;

    private static bool TabAvailable(string tab, MonitoringPermissionsDto? permissions) => permissions is not null && tab switch
    {
        "Active" => permissions.CanReadAlerts ?? permissions.CanRead,
        "History" => permissions.CanReadAlertHistory ?? permissions.CanRead,
        "Metrics" => permissions.CanReadMetrics ?? permissions.CanRead,
        "Manage" => permissions.CanRead,
        _ => false
    };

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _tenants = await Api.GetTenantsAsync(_lifetime.Token);
            if (_tenants.Count > 0)
            {
                State.ClientFilter = RequestedClientId; ReadQueryFields();
                var tenant = RequestedTenantId is { } requested ? _tenants.Any(item => item.TenantId == requested) ? requested : 0 : _tenants[0].TenantId;
                if (tenant == 0) { _startupError = "The linked tenant does not grant Monitoring access."; RememberQuery(); return; }
                await LoadAlertWorkspaceAsync(tenant);
                RememberQuery();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException) { _startupError = "Could not load authorized monitoring tenants. Refresh to try again."; }
    }
    protected override async Task OnParametersSetAsync() { await ApplyRequestedScope(); }
    private void RememberQuery()
    {
        _appliedQueryTenant = RequestedTenantId;
        _appliedQueryClient = RequestedClientId;
        _appliedQueryState = RequestedState;
        _appliedQueryAlert = RequestedAlertId;
        _appliedQuerySearch = RequestedSearch;
        _appliedFilters = QuerySignature;
    }
    private async Task<bool> ApplyRequestedScope()
    {
        if (_busy || _tenants.Count == 0 ||
            (_appliedQueryTenant == RequestedTenantId && _appliedQueryClient == RequestedClientId && _appliedQueryState == RequestedState && _appliedQueryAlert == RequestedAlertId && _appliedQuerySearch == RequestedSearch && _appliedFilters == QuerySignature)) return false;
        FenceAlert();
        var tenant = RequestedTenantId is { } requested ? _tenants.Any(item => item.TenantId == requested) ? requested : 0 : _tenants[0].TenantId;
        var stateChanged = _appliedQueryState != RequestedState;
        RememberQuery();
        CloseEditor(); ReadQueryFields();
        if (State.TenantId != tenant) _expanded.Clear();
        if (tenant == 0) { _startupError = "The linked tenant does not grant Monitoring access."; _state?.Dispose(); _state = new(Api); return true; }
        _startupError = null;
        if (stateChanged || State.TenantId != tenant) _stateFilter = NormalizeStateFilter(RequestedState);
        State.ClientFilter = RequestedClientId;
        if (State.TenantId != tenant) { _pendingWatchAtSaveRevision = null; State.ClearScope(tenant); }
        await LoadAlertWorkspaceAsync(tenant);
        return true;
    }
    private void FenceAlert()
    {
        ++_alertGeneration; _alertRead?.Cancel(); _alertRead?.Dispose(); _alertRead = null;
        _selectedAlert = null; _alertError = null; _loadingAlert = false;
    }
    private async Task LoadRequestedAlert()
    {
        FenceAlert();
        if (RequestedAlertId is not { } id) return;
        var permissions = State.Snapshot?.Permissions;
        if (id == Guid.Empty || RequestedTenantId != State.TenantId || permissions is null ||
            !(TabAvailable("Active", permissions) || TabAvailable("History", permissions)))
        { _alertError = "The alert link needs its authorized tenant and occurrence."; return; }
        var tenant = State.TenantId; var generation = _alertGeneration;
        _alertRead = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, State.Token);
        var token = _alertRead.Token; _loadingAlert = true;
        try
        {
            var alert = await Api.GetAlertAsync(tenant, id, token);
            if (token.IsCancellationRequested || generation != _alertGeneration || State.TenantId != tenant || RequestedAlertId != id) return;
            if (alert.TenantId != tenant || alert.Occurrence.OccurrenceId != id || alert.Occurrence.PinnedRule.TenantId != tenant)
            { _alertError = "The linked alert could not be verified."; return; }
            _selectedAlert = alert;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (HttpRequestException error) { if (generation == _alertGeneration) _alertError = error.Message; }
        finally { if (generation == _alertGeneration) _loadingAlert = false; }
    }
    private void CloseSelectedAlert() { FenceAlert(); PersistFilters(); }
    private Task ClearClientFilter() => ClientChanged(null);

    protected override void OnAfterRender(bool firstRender) { if (firstRender) { _interactive = true; StateHasChanged(); } }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            try
            {
                await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/operator-time.js");
                var name = await module.InvokeAsync<string>("getTimeZone");
                if (string.IsNullOrWhiteSpace(RequestedTimeZone) && !string.IsNullOrWhiteSpace(name))
                {
                    _timeZone = TimeZoneInfo.FindSystemTimeZoneById(name);
                    if (!string.IsNullOrEmpty(_fromDate) || !string.IsNullOrEmpty(_toDate)) await ApplyFilters();
                }
                StateHasChanged();
            }
            catch (Exception error) when (error is JSException or JSDisconnectedException or TimeZoneNotFoundException or InvalidTimeZoneException) { _timeZone = TimeZoneInfo.Utc; }
        }
        if (await ApplyRequestedScope()) { StateHasChanged(); return; }
        try
        {
            if (!_resultsUnavailable && State.Snapshot is not null && _tab is "Active" or "History")
            {
                _resultsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/monitoring-results.js");
                if (_resultsSizer is null && _resultsModule is not null) _resultsSizer = await _resultsModule.InvokeAsync<IJSObjectReference>("observeResults", _scrollRegion);
                else if (_resultsSizer is not null) await _resultsSizer.InvokeVoidAsync("setElement", _scrollRegion);
            }
            else if (!_resultsUnavailable && _resultsSizer is not null) await _resultsSizer.InvokeVoidAsync("setElement", (object?)null);
        }
        catch (Exception error) when (error is JSException or JSDisconnectedException or OperationCanceledException)
        { _resultsUnavailable = true; Logger.LogDebug(error, "Monitoring uses CSS viewport sizing because browser sizing is unavailable."); }
        if (_focusInvalid && _editor is not null)
        {
            _focusInvalid = false;
            try
            {
                await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/monitoring-editor.js");
                await module.InvokeVoidAsync("focusInvalidField", _editorRoot);
            }
            catch (Exception error) when (error is JSException or JSDisconnectedException) { Logger.LogDebug("Optional browser focus failed ({FailureType}).", error.GetType().Name); }
        }
        if (_restoreManagementLauncher is { } managementLauncher && _editor is null)
        {
            _restoreManagementLauncher = null;
            if (!_disposed && State.TenantId == _managementLauncherTenant && _tab == "Manage")
            {
                try
                {
                    await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/operator-policy-dialog.js");
                    await module.InvokeVoidAsync("restoreFocus", managementLauncher, "manage-search", "manage-tab-rules");
                }
                catch (Exception error) when (error is JSException or JSDisconnectedException or OperationCanceledException) { Logger.LogDebug("Optional browser operation failed ({FailureType}).", error.GetType().Name); }
            }
        }

    }
    private async Task ChangeTenant(int tenant)
    {
        if (_editor is not null || tenant == State.TenantId || !_tenants.Any(t => t.TenantId == tenant)) return;
        FenceAlert(); CloseEditor(); _expanded.Clear(); _search = ""; _severity = _fromDate = _toDate = _filterError = null; _stateFilter = "firing"; RequestedTenantId = tenant; RequestedClientId = null; RequestedState = null; RequestedAlertId = null; RequestedSearch = null;
        State.ClientFilter = null; State.Query = BuildQuery(tenant); _pendingWatchAtSaveRevision = null; _successMessage = null;
        if (_tab == "Metrics")
        {
            RequestedMetricsClient = null; RequestedMetricsInterface = null; RequestedMetricsDisk = RequestedMetricsService = null;
            RequestedMetricsDiskKey = RequestedMetricsResource = RequestedMetricsFrom = RequestedMetricsTo = RequestedMetricsRange = null;
        }
        await LoadAlertWorkspaceAsync(tenant);
        PersistFilters();
    }
    private async Task Refresh()
    {
        try { State.Query = BuildQuery(State.TenantId).Normalize(); _filterError = null; }
        catch (ArgumentException error) { FenceAlert(); State.ClearScope(State.TenantId); _filterError = error.Message; return; }
        FenceAlert(); await State.RefreshAsync(); await LoadRequestedAlert();
    }
    private Task PageSeries(string? cursor) => State.NextSeriesPageAsync(cursor);
    private Task PreviousSeries() => State.PreviousSeriesPageAsync();
    private Task PageHistory(string? cursor) => State.NextHistoryPageAsync(cursor);
    private Task PreviousHistory() => State.PreviousHistoryPageAsync();

    private bool Contains(string? text) => string.IsNullOrWhiteSpace(_search) || text?.Contains(_search, StringComparison.OrdinalIgnoreCase) == true;
    private sealed record HistoryRow(DateTimeOffset AtUtc, MonitoringEventIntent? Event = null, MonitoringHistoryAuditDto? Audit = null);
    private IEnumerable<HistoryRow> HistoryRows => State.Snapshot is { } snapshot
        ? snapshot.History.Items.Select(item => new HistoryRow(item.AtUtc, Event: item))
            .Concat((snapshot.History.Audits.IsDefault ? [] : snapshot.History.Audits)
                .Select(audit => new HistoryRow(audit.AtUtc, Audit: audit))).OrderByDescending(row => row.AtUtc).ThenByDescending(row => row.Event?.EventId ?? row.Audit!.AuditId)
        : [];
    private static string ExplainCode(string? code) => code switch
    {
        "platform-mismatch" => "The client platform does not match this rule",
        "capability-not-negotiated" => "The client has not enabled service telemetry",
        "collection-unsupported" => "Service collection is unsupported",
        "cached-service-evidence" or "cached-metric-evidence" or "cached_evidence_only" => "Cached evidence is available; current health still requires fresh observations",
        "evidence-unavailable" or "stream_unavailable" => "Current evidence is unavailable",
        "stale" => "The latest observation is stale",
        "partial" => "The latest collection is incomplete",
        "unsupported" => "This observation is unsupported",
        "numeric_uncertainty" => "Measurement precision overlaps a threshold",
        "before_evaluation_fence" or "before_receipt_fence" => "A new observation is required after the configuration or clear",
        "future_clock" or "invalid_clock" or "reordered_clock" => "Observation timing could not be validated",
        "stale_watch_policy" => "The current selected service policy is not yet reflected in this observation",
        "unknown_service" or "unproven_missing" => "Current service state is unknown",
        null or "" => "",
        _ => "Current support or evidence has not been confirmed"
    };
    private string RuleName(Guid id) => State.Snapshot?.Configuration.Rules.FirstOrDefault(r => r.RuleId == id)?.Name ?? "Removed rule";
    private string ClientName(Guid id) => id == Guid.Empty ? "Monitored clients" : ClientIdentityPresentation.Name(State.ClientIdentity(id));
    private string ClientContext(Guid id) => ClientIdentityPresentation.Context(State.ClientIdentity(id));
    private string Time(DateTimeOffset? at) => at is { } value ? TimeZoneInfo.ConvertTime(value, _timeZone).ToString("yyyy-MM-dd HH:mm:ss zzz") : "—";
    private static string NormalizeStateFilter(string? filter) => filter?.Trim().ToLowerInvariant() switch
    {
        "all" => "all",
        "offline" => "offline",
        "pending" => "pending",
        "unknown" => "unknown",
        "suppressed" => "suppressed",
        _ => "firing"
    };
    private string ActiveFilterLabel => _stateFilter switch
    {
        "all" => "All alert states",
        "offline" => "Offline clients",
        "pending" => "Pending alerts",
        "unknown" => "Unknown states",
        "suppressed" => "Suppressed alerts",
        _ => "Firing alerts"
    };
    private Task FilterState(string filter) { _stateFilter = NormalizeStateFilter(filter); _tab = "Active"; return ApplyFilters(); }
    private static string HistoryActor(MonitoringEventIntent item) => item.OperatorDisplayName ??
        (item.Kind is MonitoringEventKind.AlertCleared or MonitoringEventKind.AlertAcknowledged ? "Recorded operator unavailable" : "System");
    private static string ActionName(string action) => action.Replace('_', '-') switch { "rule-upsert" => "Rule changed", "group-upsert" => "Group changed", "bypass-upsert" => "Bypass applied", "rule-delete" => "Rule removed", "group-delete" => "Group removed", "bypass-delete" => "Bypass revoked", "save-rule" => "Rule changed", "save-group" => "Group changed", "save-bypass" => "Bypass applied", "delete-rule" => "Rule removed", "delete-group" => "Group removed", "delete-bypass" => "Bypass revoked", "ack" => "Acknowledged", "clear" => "Alert cleared", _ => action.Replace('_', ' ').Replace('-', ' ') };
    private static string Label(Enum? value) => value switch
    {
        MonitoringEventKind.AlertRaised => "Alert raised", MonitoringEventKind.AlertResolved => "Recovered", MonitoringEventKind.AlertCleared => "Alert cleared", MonitoringEventKind.AlertSuspended => "Alert suspended", MonitoringEventKind.AlertAcknowledged => "Acknowledged",
        MonitoringPhase.NotApplicable => "Not applicable",
        MonitoringFlowDispatchDisposition.PartiallySucceeded => "Partially succeeded", MonitoringFlowOutcomeKind.PartiallySucceeded => "Partially succeeded",
        MonitoringFlowDispatchDisposition.NoFlowSelected => "Display only", MonitoringFlowDispatchDisposition.DeliveryUnknown => "Delivery unconfirmed",
        MonitoringClosureDisposition.ManuallyCleared => "Manually cleared", MonitoringClosureDisposition.RuleDisabled => "Rule disabled", MonitoringClosureDisposition.TargetRemoved => "Target removed", MonitoringClosureDisposition.ConfigurationChanged => "Configuration changed",
        MonitoringMetricKind.CpuUsagePercent => "CPU usage", MonitoringMetricKind.DiskFreePercent => "Disk free %", MonitoringMetricKind.DiskFreeSpace => "Disk free space", MonitoringMetricKind.ServiceExpectedState => "Selected service state",
        null => "—", _ => value.ToString()
    };
    private string Health(MonitoringSeriesState row)
    {
        var now = DateTimeOffset.UtcNow;
        var budget = State.Snapshot?.Configuration.Rules.FirstOrDefault(rule => rule.RuleId == row.Series.RuleId)?.FreshnessBudget ?? TimeSpan.Zero;
        if (MonitoringOfflinePresentation.IsSeries(row.Series)) budget = MonitoringOfflinePresentation.SnapshotFreshness;
        var evidence = row.LatestEvidence;
        return row.EvidenceQuality == MonitoringEvidenceQuality.Unknown || evidence is null || evidence.ObservedAtUtc > now || evidence.ReceivedAtUtc > now ||
            now - evidence.ObservedAtUtc > budget || now - evidence.ReceivedAtUtc > budget ? "Unknown" : evidence.Classification.ToString();
    }
    private static string DiskClassification(string reason) => reason switch { "package-image" => "Read-only package image excluded by default", "pseudo-filesystem" => "System pseudo filesystem excluded by default", "duplicate-capacity" => "Duplicate backing-capacity view excluded by default", _ => reason };
    private MonitoringSeverity? SeverityFor(MonitoringSeriesState row) => row.Occurrence?.PinnedRule.Severity ?? State.Snapshot?.Configuration.Rules.FirstOrDefault(rule => rule.RuleId == row.Series.RuleId)?.Severity;
    private static Color SeverityColor(MonitoringSeverity? severity) => severity switch { MonitoringSeverity.Critical => Color.Error, MonitoringSeverity.Warning => Color.Warning, MonitoringSeverity.Information => Color.Info, _ => Color.Default };
    private string EvidenceValue(MonitoringSeriesState row) => FormatEvidenceValue(row.LatestEvidence,
        row.Occurrence?.PinnedRule.Condition.Kind ?? State.Snapshot?.Configuration.Rules.FirstOrDefault(rule => rule.RuleId == row.Series.RuleId)?.Condition.Kind);
    private static string FormatEvidenceValue(MonitoringEvidenceDto? evidence, MonitoringMetricKind? kind)
    {
        if (evidence is null) return "Unknown";
        if (evidence.OfflineSummary is { } offline) return offline.Summary;
        if (evidence.ServiceState is { } service) return service.ToString();
        if (evidence.NumericValue is not { } value) return "Unknown";
        var number = kind == MonitoringMetricKind.DiskFreeSpace ? $"{value / Math.Pow(1024, 3):G6} GiB free" : kind == MonitoringMetricKind.DiskFreePercent ? $"{value:0.##}% free" : $"{value:G6}%";
        return number + (evidence.NumericResolution > 0 ? " · precision interval retained" : "");
    }
    private IEnumerable<MonitoringBypassDto> AppliedBypasses(MonitoringSeriesState row) => State.Snapshot?.Configuration.Bypasses.Where(b =>
        !row.ApplicableBypassIds.IsDefault && row.ApplicableBypassIds.Contains(b.BypassId)) ?? [];

    private string? _managementLauncher, _restoreManagementLauncher;
    private int _managementLauncherTenant;
    private void RememberManagementLauncher(string id) { _managementLauncher = id; _managementLauncherTenant = State.TenantId; }

    private void BeginEditor(string kind)
    {
        if (_busy) return;
        CloseEditor(); _restoreManagementLauncher = null; _conflict = _reviewedConflict = false; _reviewDescription = null; _editorConfigurationRevision = State.Snapshot?.Configuration.Revision ?? 0; _editor = kind; _editorGeneration++; _reason = ""; _formDirty = false; _editorError = null; _invalidField = null; _focusInvalid = false; _successMessage = null;
    }
    private void OpenRule(MonitoringRuleDto? rule) { if (_busy || rule is not null && rule.TenantId != State.TenantId) return; BeginEditor("rule"); _draft = MonitoringRuleDraft.Create(rule); }
    private void OpenGroup(MonitoringGroupDto? group) { if (_busy || group is not null && group.TenantId != State.TenantId) return; BeginEditor("group"); _originalGroup = group; _groupName = group?.Name ?? ""; _groupMembers = group?.AgentIds.ToHashSet() ?? []; }
    private void OpenOperator(MonitoringSeriesState series, string operation)
    {
        if (_busy || series.Series.TenantId != State.TenantId || !CanOperate(series, operation)) return;
        BeginEditor(operation); _operatorSeries = series;
        if (operation == "bypass") { _bypassId = Guid.NewGuid(); _bypassRule = series.Series.RuleId; _bypassAgent = MonitoringOfflinePresentation.IsSeries(series.Series) ? null : series.Series.AgentId; _bypassGroup = null; _bypassResource = series.Series.ResourceKey; _bypassMinutes = 60; }
    }
    private MonitoringOccurrenceCapabilities? ActionsFor(Guid occurrenceId) =>
        State.Snapshot?.Series.OccurrenceCapabilities is { IsDefault: false } actions
            ? actions.FirstOrDefault(action => action.OccurrenceId == occurrenceId) : null;

    private bool CanOpenMetrics(Guid occurrenceId) => VisiblePermissions is { } permissions &&
        (ActionsFor(occurrenceId)?.CanReadMetrics ?? permissions.CanRead);

    private bool CanOperate(MonitoringSeriesState row, string operation)
    {
        if (VisiblePermissions is not { } permissions || row.Occurrence is not { EndedAtUtc: null } occurrence) return false;
        var actions = ActionsFor(occurrence.OccurrenceId);
        return operation switch
        {
            "ack" => actions?.CanAcknowledge ?? permissions.CanAcknowledge,
            "clear" => actions?.CanClear ?? permissions.CanClear,
            "bypass" => row.Series.Sensor is null && permissions.CanBypass,
            _ => false
        };
    }
    private void OpenBypass() { BeginEditor("bypass"); _bypassId = Guid.NewGuid(); _bypassRule = _bypassAgent = _bypassGroup = null; _bypassResource = ""; _bypassMinutes = 60; }
    private void OpenDelete(string collection, Guid id, string name) { BeginEditor("delete"); _deleteCollection = collection; _deleteId = id; _deleteName = name; }
    private void CloseEditor()
    {
        if (_busy) return;
        if (_editor is not null) { _restoreManagementLauncher = _managementLauncher; _managementLauncher = null; }
        _inventoryRead?.Cancel(); _editorGeneration++; _inventoryGeneration++;
        _editor = null; _draft = null; _operatorSeries = null; _invalidField = null; _focusInvalid = false;
        _serviceSuggestions = []; _inventoryAgent = null; _inventoryNote = "Suggestions read cached inventory only. No collection is requested.";
    }
    private void HandleKey(KeyboardEventArgs args) { if (args.Key == "Escape" && !_busy) CloseEditor(); }
    private void MarkDirty() => _formDirty = true;
    private void MetricChanged(ChangeEventArgs args) { if (_draft is not null && Enum.TryParse<MonitoringMetricKind>(args.Value?.ToString(), out var kind)) _draft.SelectMetric(kind); }
    private void Toggle<T>(HashSet<T> values, T value, ChangeEventArgs args) { if (args.Value is true) values.Add(value); else values.Remove(value); MarkDirty(); }
    private void SelectionChanged() => MarkDirty();
    private async Task ReviewConflict()
    {
        if (_busy) return;
        var previousOccurrence = _operatorSeries?.Occurrence?.OccurrenceId;
        await State.RefreshAsync();
        if (State.Snapshot is not { } snapshot) return;
        if (_operatorSeries is { } original)
        {
            var current = snapshot.Series.Items.FirstOrDefault(row => row.Series == original.Series);
            if (current?.Occurrence is not { EndedAtUtc: null } occurrence || occurrence.OccurrenceId != previousOccurrence)
            { _editorError = "This occurrence is no longer active. Your reason is retained; close the drawer and review the current alert."; return; }
            _operatorSeries = current;
        }
        _reviewDescription = _draft?.Original is not null
            ? snapshot.Configuration.Rules.FirstOrDefault(rule => rule.RuleId == _draft.RuleId) is { } currentRule
                ? $"Latest saved rule: {currentRule.Name}; {Label(currentRule.Condition.Kind)}; breach {currentRule.Condition.BreachThreshold}, recovery {currentRule.Condition.RecoveryThreshold}; {currentRule.Severity}; {currentRule.Targets.AgentIds.Length} explicit clients and {currentRule.Targets.GroupIds.Length} groups. Your draft below is retained."
                : "This rule was removed. Close the drawer and create a new rule if needed."
            : _originalGroup is not null
                ? snapshot.Configuration.Groups.FirstOrDefault(group => group.GroupId == _originalGroup.GroupId) is { } currentGroup
                    ? $"Latest saved group: {currentGroup.Name}; {currentGroup.AgentIds.Length} members. Your draft below is retained."
                    : "This group was removed. Close the drawer and create a new group if needed."
                : _operatorSeries is { } currentSeries
                    ? $"Current alert: {RuleName(currentSeries.Series.RuleId)} on {ClientName(currentSeries.Series.AgentId)}; {Label(currentSeries.Phase)}; {(currentSeries.Occurrence?.AcknowledgedAtUtc is null ? "Unacknowledged" : "Acknowledged")}."
                    : "The latest saved configuration is loaded. Your draft below is retained.";
        _reviewedConflict = !(_draft?.Original is not null && !snapshot.Configuration.Rules.Any(rule => rule.RuleId == _draft.RuleId)) &&
            !(_originalGroup is not null && !snapshot.Configuration.Groups.Any(group => group.GroupId == _originalGroup.GroupId));
        _editorError = "Fresh state is loaded. Review the current rule or alert before choosing Use reviewed state. Your draft and reason are retained.";
    }
    private void AcceptReviewedState()
    {
        if (!_reviewedConflict || State.Snapshot is null) return;
        if (_draft?.Original is not null)
        {
            var current = State.Snapshot.Configuration.Rules.FirstOrDefault(rule => rule.RuleId == _draft.RuleId);
            if (current is null) return;
            _draft.AdoptReviewedRevision(current);
        }
        if (_originalGroup is not null)
        {
            var current = State.Snapshot.Configuration.Groups.FirstOrDefault(group => group.GroupId == _originalGroup.GroupId);
            if (current is null) return;
            _originalGroup = current;
        }
        _editorConfigurationRevision = State.Snapshot.Configuration.Revision;
        _reviewDescription = null;
        _conflict = _reviewedConflict = false; _editorError = null;
    }

    private async Task ReadInventory(ChangeEventArgs args)
    {
        _inventoryRead?.Cancel(); _inventoryRead?.Dispose(); _inventoryRead = CancellationTokenSource.CreateLinkedTokenSource(State.Token);
        var token = _inventoryRead.Token; var generation = ++_inventoryGeneration; var editor = _editorGeneration; var tenant = State.TenantId; var scope = State.Generation;
        _serviceSuggestions = []; _inventoryAgent = Guid.TryParse(args.Value?.ToString(), out var agent) ? agent : null;
        if (_inventoryAgent is null) return;
        _inventoryNote = "Reading cached inventory…";
        try
        {
            var model = await ServicesApi.GetAsync(tenant, agent, token);
            if (!State.IsCurrent(tenant, scope) || editor != _editorGeneration || generation != _inventoryGeneration) return;
            if (model is null || model.TenantId != tenant || model.AgentId != agent) { _inventoryNote = "No cached inventory is available. Enter the exact stable name manually."; return; }
            _serviceSuggestions = model.LastCompleteInventory?.Services ?? [];
            _inventoryNote = model.LastCompleteInventory is { } inventory ? $"Cached inventory observed {Time(inventory.ObservedAtUtc)} · {(model.Connected ? "connected" : "offline / stale")}. Suggestions do not establish current service health." : "No complete inventory. Exact names can be entered manually.";
            if (!model.SupportsServices) _inventoryNote += " Service collection is unsupported or has not been negotiated.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (HttpRequestException)
        { if (State.IsCurrent(tenant, scope) && editor == _editorGeneration && generation == _inventoryGeneration) _inventoryNote = "Inventory access is unavailable or not permitted. Enter the exact stable name manually."; }
    }
    private async Task Save()
    {
        if (_busy || _editor is null || State.Snapshot is not { } snapshot) return;
        var tenant = State.TenantId; var scope = State.Generation; var editor = _editorGeneration; var token = State.Token;
        var reason = _draft?.Reason ?? _reason;
        _editorError = null; _invalidField = null;
        if (_draft is not null)
            _editorError = _draft.Validate(tenant, snapshot.Permissions, snapshot.PublishedFlows, out _invalidField);
        else if (string.IsNullOrWhiteSpace(reason) || reason.Length > 512)
        { _editorError = "Enter a reason (up to 512 characters)."; _invalidField = nameof(MonitoringRuleDraft.Reason); }
        else if (_editor == "group" && (string.IsNullOrWhiteSpace(_groupName) || _groupName.Length > 128))
        { _editorError = "Enter a group name (up to 128 characters)."; _invalidField = "GroupName"; }
        if (_editorError is not null) { _focusInvalid = _invalidField is not null; return; }
        _busy = true;
        try
        {
            MonitoringConfigurationDto? saved = null;
            switch (_editor)
            {
                case "rule":
                    var rule = _draft!.Build(tenant);
                    saved = await Api.SaveRuleAsync(tenant, new(rule, _editorConfigurationRevision, reason,
                        _draft.ResetConfirmed ? MonitoringConditionResetPolicy.SuspendOccurrenceAndRequireNewWindow : null)
                    { ChangeFlowBinding = _draft.FlowBindingChanged, UseCurrentExecutionAuthority = _draft.UseCurrentExecutionAuthority }, token); break;
                case "group":
                    if (string.IsNullOrWhiteSpace(_groupName) || _groupName.Length > 128 || _groupMembers.Count == 0) throw new HttpRequestException("Enter a group name and select at least one tenant client.");
                    saved = await Api.SaveGroupAsync(tenant, new(new(tenant, _originalGroup?.GroupId ?? Guid.NewGuid(), (_originalGroup?.Revision ?? 0) + 1, _groupName.Trim(), _groupMembers.Order().ToImmutableArray()), _editorConfigurationRevision, reason), token); break;
                case "ack":
                    if (State.Snapshot?.Permissions.CanRead == true)
                        await Api.AcknowledgeOccurrenceAsync(tenant, _operatorSeries!, _editorConfigurationRevision, reason, token);
                    else
                        await Api.AcknowledgeAsync(tenant, _operatorSeries!, reason, token);
                    break;
                case "clear":
                    if (State.Snapshot?.Permissions.CanRead == true)
                        await Api.ClearOccurrenceAsync(tenant, _operatorSeries!, _editorConfigurationRevision, reason, token);
                    else
                        await Api.ClearAsync(tenant, _operatorSeries!, reason, token);
                    break;
                case "delete": saved = await Api.DeleteAsync(tenant, _deleteCollection, _deleteId, new(_editorConfigurationRevision, reason), token); break;
                default:
                    if (_bypassMinutes is <= 0 or > 525600) throw new HttpRequestException("Bypass expiry must be 1–525600 minutes or blank.");
                    saved = await Api.SaveBypassAsync(tenant, _bypassId, new(_editorConfigurationRevision, reason, _bypassRule, _bypassAgent,
                        string.IsNullOrWhiteSpace(_bypassResource) ? null : _bypassResource.Trim(), _bypassMinutes is { } minutes ? DateTimeOffset.UtcNow.AddMinutes(minutes) : null, _bypassGroup), token); break;
            }
            if (saved is not null && (saved.TenantId != tenant || _editorConfigurationRevision == ulong.MaxValue || saved.Revision != _editorConfigurationRevision + 1))
                throw new HttpRequestException("The saved configuration could not be verified. Your edits are retained; refresh to check the result before retrying.");
            if (State.IsCurrent(tenant, scope) && editor == _editorGeneration)
            {
                _pendingWatchAtSaveTenant = tenant;
                _pendingWatchAtSaveRevision = saved?.WatchPolicyUpdatePending == true ? saved.Revision : null;
                _successMessage = $"{EditorTitle} saved successfully.";
                _busy = false; CloseEditor(); await State.RefreshAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        { if (State.IsCurrent(tenant, scope) && editor == _editorGeneration) _editorError = "The save timed out. Your edits are retained; refresh to check the result before retrying."; }
        catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException)
        { if (State.IsCurrent(tenant, scope) && editor == _editorGeneration) { _conflict = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Conflict }; _editorError = error is HttpRequestException ? error.Message : "Could not confirm the save. Your edits are retained; refresh before retrying."; } }
        finally { _busy = false; }
    }
    public async ValueTask DisposeAsync()
    {
        Dispose();
        var observer = _resultsSizer; var module = _resultsModule;
        _resultsSizer = _resultsModule = null;
        await NetRatel.Web.Services.BrowserInteropCleanup.ReleaseAsync(Logger, observer, module);
    }
    private bool _resultsUnavailable;
    private bool _disposed;
    public void Dispose() { if (_disposed) return; _disposed = true; FenceAlert(); _lifetime.Cancel(); _lifetime.Dispose(); _inventoryRead?.Cancel(); _inventoryRead?.Dispose(); _state?.Dispose(); }
}
