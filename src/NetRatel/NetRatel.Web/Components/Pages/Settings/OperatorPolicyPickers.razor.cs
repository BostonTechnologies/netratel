using Microsoft.AspNetCore.Components;
using MudBlazor;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.Application.Operations;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Web.Components.Shared.OperatorPolicy;
using NetRatel.Web.Services.OperatorPolicy;

namespace NetRatel.Web.Components.Pages.Settings;

public partial class OperatorPolicies
{
    private McpPolicyDirectory _directory = new([], [], [], [], false);
    private readonly HashSet<Guid> _expandedPolicies = [];
    private HashSet<McpOperatorPolicy> _bulkSelection = [];
    private readonly List<(McpOperatorPolicy Policy, PreparedPolicyChange Change, PolicyMutationPreview Preview)> _bulkPlans = [];
    private readonly List<string> _bulkResults = [];
    private bool _bulkOpen, _bulkConfirmed;
    private readonly Dictionary<Guid, JobNodeInventoryDto> _policyClients = [];
    private string _consolidationCredential = "";
    private McpPolicyConsolidationPlan? _consolidationPlan;
    private bool _consolidationConfirmed;
    private Task<IEnumerable<string>> SearchConsolidationCredentials(string search, CancellationToken ct) => Task.FromResult(_credentials.Where(c => Match(c.Name, search)).Select(c => c.Id));
    private string ConsolidationCredentialName(string id) => _credentials.FirstOrDefault(c => c.Id == id)?.Name ?? id;
    private async Task PreviewConsolidationAsync()
    {
        if (_busy || string.IsNullOrEmpty(_consolidationCredential)) return;
        _consolidationConfirmed = false;
        await RunAsync(async () => _consolidationPlan = await PolicyApi.PreviewConsolidationAsync(_consolidationCredential, _lifetime.Token));
    }
    private async Task ConfirmConsolidationAsync()
    {
        if (_busy || !_consolidationConfirmed || _consolidationPlan is null) return;
        await RunAsync(async () => {
            await PolicyApi.ConfirmConsolidationAsync(_consolidationCredential, _consolidationPlan.PlanToken, _lifetime.Token);
            _consolidationPlan = null;
            _policies = (await PolicyApi.ListAsync(_environment, _tenantFilter, _lifetime.Token)).Items;
            _success = "Legacy policies consolidated. Existing restrictions and audit references were preserved.";
        });
    }
    private int BulkAffectedCount => _bulkPlans.Sum(item => 1 + DeleteChildCount(item.Policy));
    private int DeleteChildCount(McpOperatorPolicy policy) => Children(policy).Count(child => child.LifecycleState != McpOperatorPolicyLifecycleState.Deleted);
    private IEnumerable<McpOperatorPolicy> VisibleChildren(McpOperatorPolicy policy) => Children(policy).Where(child => _lifecycleFilter is null || child.LifecycleState == _lifecycleFilter && (_lifecycleFilter != McpOperatorPolicyLifecycleState.Active || child.ExpiresAtUtc is null || child.ExpiresAtUtc > DateTimeOffset.UtcNow));
    private IEnumerable<McpOperatorPolicy> Children(McpOperatorPolicy policy) => _policies.Where(p => p.ParentPolicyId == policy.PolicyId);
    private void ToggleChildren(Guid id) { if (!_expandedPolicies.Add(id)) _expandedPolicies.Remove(id); }
    private string TenantName(int id) => id == 0 ? "Server / instance" : _directory.Tenants.FirstOrDefault(t => t.Id == id)?.Name ?? $"Unavailable tenant (ID {id})";
    private string TenantOptionName(int? id) => id is { } value ? TenantName(value) : "All tenants and server";
    private string PrincipalName(McpOperatorPrincipalSelector selector) => _directory.Principals.FirstOrDefault(p => p.Kind == selector.Kind && p.Id == selector.Value) is { } p
        ? $"{p.Name} · {p.Detail}" : $"Unresolved {selector.Kind}: {selector.Value}";
    private string PrincipalOptionName(string? value) => string.IsNullOrEmpty(value) ? "" : PrincipalName(new(_editor.PrincipalKind, value));
    private string ClientOptionName(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (Guid.TryParse(value, out var id) && _policyClients.TryGetValue(id, out var client))
            return $"{client.DisplayName} · {id.ToString()[..8]}" + (client.IsEnabled ? "" : $" · {client.UnavailableReason ?? "Unavailable"}");
        return $"Unresolved client: {value}";
    }
    private string ClientsLabel(McpOperatorTargetSelector selector)
    {
        if (selector.Kind == McpOperatorTargetSelectorKind.ControlPlane) return "Instance operations";
        var tags = (selector.ClientTag is { } tag ? new[] { tag } : []).Concat(selector.ClientTags ?? []).Distinct().ToArray();
        if (selector.AgentId is { } id) return ClientOptionName(id.ToString());
        if (selector.AgentIds is { } ids)
        {
            var clients = ids.Count == 0 ? "0 selected clients" : string.Join(", ", ids.Select(client => ClientOptionName(client.ToString())));
            return tags.Length == 0 ? clients : $"{clients} · AND matching any tag: {string.Join(", ", tags)}";
        }
        return tags.Length == 0 ? "All clients in scope" : $"Clients matching any tag: {string.Join(", ", tags)}";
    }
    private IReadOnlyCollection<string> EditorShells => _editor.Shells.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private IEnumerable<string> KnownShells => McpIntegrationPolicyCatalog.BoundedDefaults.AllowedShells!.Concat(EditorShells).Distinct();

    private async Task LoadDirectoryAsync(string? search = null, int? tenant = null, CancellationToken ct = default)
    {
        var loaded = await PolicyApi.GetDirectoryAsync(search, tenant, ct);
        _directory = loaded with {
            Tenants = _directory.Tenants.Concat(loaded.Tenants).DistinctBy(t => t.Id).ToArray(),
            Clients = _directory.Clients.Concat(loaded.Clients).DistinctBy(c => c.Id).ToArray(),
            Principals = _directory.Principals.Concat(loaded.Principals).DistinctBy(p => (p.Kind, p.Id)).ToArray()
        };
    }
    private async Task<IEnumerable<int?>> SearchTenantsAsync(string search, CancellationToken ct)
    {
        await LoadDirectoryAsync(search, ct: ct);
        return new int?[] { 0 }.Concat(_directory.Tenants.Where(t => Match(t.Name, search)).Select(t => (int?)t.Id));
    }
    private async Task<IEnumerable<string>> SearchPrincipalsAsync(string search, CancellationToken ct)
    {
        try { await LoadDirectoryAsync(search, _editor.TenantId, ct); }
        catch (HttpRequestException) { _error = "Could not load the identity directory. Your existing selection is retained."; throw; }
        return _directory.Principals.Where(p => p.Kind == _editor.PrincipalKind && (Match(p.Name, search) || Match(p.Id, search))).Select(p => p.Id);
    }
    private async Task<IEnumerable<string>> SearchTagsAsync(string search, CancellationToken ct)
    {
        return _editor.TenantId > 0 ? await PolicyApi.SearchTagsAsync(_editor.TenantId, search, ct) : [];
    }
    private static Task<IEnumerable<string>> SearchAdmissionOperations(string search, CancellationToken ct) => Task.FromResult(
        McpOperatorOperationCatalog.Operations.Select(op => op.ToolName + "/" + op.OperationName).Where(op => Match(op, search)));
    private void SelectAdmissionOperation(string? value) {
        if (string.IsNullOrEmpty(value)) return;
        var separator = value.IndexOf('/'); if (separator <= 0) return;
        var tool = value[..separator]; var operation = value[(separator + 1)..];
        if (McpOperatorOperationCatalog.Find(tool, operation) is null) return;
        _admissionTool = tool; _admissionOperation = operation;
    }
    private static bool Match(string value, string? search) => string.IsNullOrWhiteSpace(search) || value.Contains(search, StringComparison.OrdinalIgnoreCase);
    private void PrincipalKindChanged(McpOperatorPrincipalSelectorKind kind) { _editor.PrincipalKind = kind; _editor.PrincipalValue = ""; }
    private async Task EditorTenantChangedAsync(int? id)
    {
        if (_editExisting || _editor.ParentPolicyId is not null) return;
        _editor.TenantId = id ?? 0; _editor.AgentId = ""; _editor.AgentIds = null; _editor.ClientTags = null; _editor.ClientTag = "";
        await LoadDirectoryAsync(tenant: id, ct: _lifetime.Token);
    }
    private async Task ChooseOperationsAsync()
    {
        if (_busy || !_editing) return;
        var editor = _editor;
        var credential = editor.PrincipalKind == McpOperatorPrincipalSelectorKind.OAuthClientId
            ? _credentials.FirstOrDefault(option => option.Id == editor.PrincipalValue) : null;
        IReadOnlyList<McpOperatorOperationDescriptor> catalogue = credential is not null
            ? McpIntegrationPolicyCatalog.Supported(editor.TenantId, editor.TenantId == 0 ? credential.InstancePermissions :
                credential.Grants.Where(grant => grant.TenantId == editor.TenantId).Select(grant => grant.Permission))
            : editor.IntegrationCredentialId is not null
                ? McpOperatorOperationCatalog.Operations.Where(op => editor.Families.Contains(op.OperationFamily) &&
                    (editor.Operations is null || editor.Operations.Contains($"{op.ToolName}/{op.OperationName}"))).ToArray()
                : McpOperatorOperationCatalog.Operations;
        var parameters = new DialogParameters<PolicyOperationDialog>
        {
            { dialog => dialog.Catalogue, catalogue },
            { dialog => dialog.Operations, editor.Operations },
            { dialog => dialog.ExactOperation, editor.Operation },
            { dialog => dialog.Families, editor.Families.Aggregate(McpOperatorOperationFamily.None, (current, family) => current | family) },
            { dialog => dialog.IncludeFuture, editor.Constraints.AllOperations && editor.ParentPolicyId is null && editor.Effect == McpOperatorPolicyEffect.Allow },
            { dialog => dialog.CanIncludeFuture, credential is not null && editor.ParentPolicyId is null && editor.Effect == McpOperatorPolicyEffect.Allow }
        };
        var dialog = await Dialogs.ShowAsync<PolicyOperationDialog>("Operation catalogue", parameters,
            new DialogOptions { FullWidth = true, MaxWidth = MaxWidth.Medium, CloseOnEscapeKey = true });
        var result = await dialog.Result;
        if (!_disposed && ReferenceEquals(editor, _editor) && result is { Canceled: false, Data: PolicyOperationDialog.Selection selection })
            editor.SelectOperations(catalogue, selection.Operations, selection.IncludeFuture);
    }
    private async Task ChooseClientsAsync()
    {
        var editor = _editor;
        if (_busy || !_editing || editor.TenantId <= 0) return;
        var single = editor.TargetKind == McpOperatorTargetSelectorKind.ExactAgent;
        IReadOnlyList<Guid> selected = single ? Guid.TryParse(editor.AgentId, out var id) ? [id] : [] : editor.AgentIds ?? [];
        var parameters = new DialogParameters<PolicyClientDialog>
        {
            { dialog => dialog.TenantId, editor.TenantId },
            { dialog => dialog.MaximumSelection, single ? 1 : (int?)null },
            { dialog => dialog.Clients, selected }
        };
        var dialog = await Dialogs.ShowAsync<PolicyClientDialog>(single ? "Select client" : "Select clients", parameters,
            new DialogOptions { FullWidth = true, MaxWidth = MaxWidth.Large, CloseOnEscapeKey = true });
        var result = await dialog.Result;
        if (_disposed || !ReferenceEquals(editor, _editor) || result is not { Canceled: false, Data: IReadOnlyList<Guid> clients }) return;
        if (single) editor.AgentId = clients.Count > 0 ? clients[0].ToString("D") : "";
        else editor.AgentIds = clients;
        await RunAsync(() => ResolvePolicyClientsAsync(editor.TenantId, clients));
    }

    private async Task ResolvePolicyClientsAsync(int tenantId, IReadOnlyList<Guid> clients)
    {
        if (tenantId <= 0 || clients.Count == 0) return;
        foreach (var client in await PolicyApi.ResolveClientsAsync(tenantId, clients, _lifetime.Token))
            _policyClients[client.AgentId] = client;
    }

    private async Task ChooseTagsAsync()
    {
        var editor = _editor;
        if (_busy || !_editing || editor.TenantId <= 0) return;
        var parameters = new DialogParameters<PolicyTagDialog>
        {
            { dialog => dialog.TenantId, editor.TenantId },
            { dialog => dialog.Tags, editor.ClientTags ?? [] }
        };
        var dialog = await Dialogs.ShowAsync<PolicyTagDialog>("Select target tags", parameters,
            new DialogOptions { FullWidth = true, MaxWidth = MaxWidth.Small, CloseOnEscapeKey = true });
        var result = await dialog.Result;
        if (!_disposed && ReferenceEquals(editor, _editor) && result is { Canceled: false, Data: string[] tags })
            editor.ClientTags = tags;
    }

    private string OperationSelectionSummary => _editor.Constraints.AllOperations && _editor.Effect == McpOperatorPolicyEffect.Allow && _editor.ParentPolicyId is null
        ? "Current and future eligible catalogue operations"
        : _editor.Operations is { } operations ? $"{operations.Count} selected operations"
        : _editor.Operation.Length > 0 ? _editor.Operation : $"Family-wide · {string.Join(", ", _editor.Families)}";

    private string DraftTargetSummary => _editor.TargetKind == McpOperatorTargetSelectorKind.Tenant ? _editor.TenantScope switch
    {
        PolicyTenantTargetScope.SelectedClients => $"{_editor.AgentIds?.Count ?? 0} selected clients",
        PolicyTenantTargetScope.MatchingTags => $"Clients matching any of {_editor.ClientTags?.Count ?? 0} selected tags",
        PolicyTenantTargetScope.ClientsAndTags => $"{_editor.AgentIds?.Count ?? 0} selected clients AND any of {_editor.ClientTags?.Count ?? 0} selected tags",
        _ => "All clients in this tenant"
    } : TargetLabel(_editor.TargetKind);

    private async Task NewException()
    {
        if (!CanReplace || _selected is not { ParentPolicyId: null } parent) return;
        _editor = OperatorPolicyDraftEditor.From(parent);
        _editor.ParentPolicyId = parent.PolicyId; _editor.IsContainer = false;
        _editor.Name = parent.Name + " · Exception"; _editor.Effect = McpOperatorPolicyEffect.Deny;
        _editor.Operation = ""; _editor.Operations = [];
        _editorPanel = 0;
        _editExisting = false; _editing = true; ResetPreview();
        await LoadDirectoryAsync(tenant: parent.TargetSelector.TenantId, ct: _lifetime.Token);
    }

    private async Task PrepareBulkDeleteAsync()
    {
        if (_busy || _bulkSelection.Count == 0) return;
        _bulkPlans.Clear(); _bulkResults.Clear(); _bulkConfirmed = false;
        await RunAsync(async () => {
            foreach (var policy in _bulkSelection.Where(p => FilteredPolicies.Any(current => current.PolicyId == p.PolicyId) && p.LifecycleState != McpOperatorPolicyLifecycleState.Deleted)) {
                var change = new PreparedPolicyChange(PolicyChangeAction.Delete, null, policy.PolicyId, policy.Version, policy.TargetSelector);
                _bulkPlans.Add((policy, change, await PolicyApi.PreviewAsync(change, _lifetime.Token)));
            }
            _bulkOpen = _bulkPlans.Count > 0;
        });
    }
    private async Task ConfirmBulkDeleteAsync()
    {
        if (_busy || !_bulkConfirmed || _bulkResults.Count > 0) return;
        await RunAsync(async () => {
            foreach (var item in _bulkPlans) {
                try {
                    await PolicyApi.ConfirmAsync(item.Change, item.Preview, _lifetime.Token);
                    _bulkResults.Add($"{item.Policy.Name}: deleted with child exceptions.");
                    _bulkSelection.Remove(item.Policy);
                } catch (HttpRequestException error) { _bulkResults.Add($"{item.Policy.Name}: not confirmed ({error.StatusCode}); refresh and review before retrying."); }
            }
            _policies = (await PolicyApi.ListAsync(_environment, _tenantFilter, _lifetime.Token)).Items;
            _bulkSelection = _policies.Where(p => p.LifecycleState != McpOperatorPolicyLifecycleState.Deleted && _bulkSelection.Any(old => old.PolicyId == p.PolicyId)).ToHashSet();
        });
    }

    private void PersistFilters() => Navigation.NavigateTo(Navigation.GetUriWithQueryParameters(new Dictionary<string, object?> {
        ["policyState"] = _lifecycleFilter?.ToString() ?? "History", ["policySearch"] = _search.Length == 0 ? null : _search,
        ["policyTenant"] = _tenantFilter, ["policyEnvironment"] = _environment.ToString(), ["policyTarget"] = _targetFilter?.ToString()
    }), replace: true);
    private void RestoreFilters()
    {
        var query = QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        if (query.TryGetValue("policyState", out var state)) _lifecycleFilter = Enum.TryParse<McpOperatorPolicyLifecycleState>(state, out var parsed) ? parsed : McpOperatorPolicyLifecycleState.Active;
        if (state == "History") _lifecycleFilter = null;
        if (query.TryGetValue("policySearch", out var search)) _search = search.ToString()[..Math.Min(200, search.ToString().Length)];
        if (query.TryGetValue("policyTenant", out var tenant) && int.TryParse(tenant, out var tenantId) && tenantId >= 0) _tenantFilter = tenantId;
        if (query.TryGetValue("policyEnvironment", out var environment) && Enum.TryParse<McpOperatorEnvironment>(environment, out var env) && Enum.IsDefined(env)) _environment = env;
        if (query.TryGetValue("policyTarget", out var target) && Enum.TryParse<McpOperatorTargetSelectorKind>(target, out var kind) && Enum.IsDefined(kind)) _targetFilter = kind;
    }

    private async Task OpenLinkedPolicyAsync()
    {
        if (_authority is null || _disposed) return;
        var query = QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        if (!query.TryGetValue("policyId", out var id) || !Guid.TryParse(id, out var policyId) || policyId == Guid.Empty)
            return;
        await SelectAsync(policyId);
        if (_selected is { } policy && query.TryGetValue("policyVersion", out var version) &&
            long.TryParse(version, out var linkedVersion) && linkedVersion != policy.Version)
            _readbackWarning = $"This link referred to version {linkedVersion}. You are viewing version {policy.Version}.";
    }
}
