using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutomationTrace.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using NetRatel.Shared.Contracts.RatelDesk;
using static NetRatel.Shared.Contracts.RatelDesk.IncidentReportRenderer;

namespace NetRatel.Web.Components.Pages.Flows;

public partial class IncidentReportDesigner : IAsyncDisposable
{
    [Parameter, EditorRequired] public int TenantId { get; set; }
    [Parameter, EditorRequired] public string SourceKind { get; set; } = "";
    [Parameter] public string? QueueName { get; set; }
    [Parameter] public Guid? ReportId { get; set; }
    [Parameter] public EventCallback<IncidentPresentationReference> Selected { get; set; }
    [Parameter] public EventCallback Closed { get; set; }

    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Draft> _undo = [], _redo = [];
    private sealed record Draft(string Name, IncidentReportDefinition Definition);
    private (int Tenant, string Source, Guid? Id)? _scope;
    private IncidentReportSummary? _summary;
    private Draft _draft = default!;
    private Draft? _saved;
    private IncidentReportRendering? _preview;
    private IReadOnlyList<IncidentReportField> _fields = [];
    private string? _validation, _error, _status;
    private string _sample = "", _search = "";
    private string[]? _dependencies;
    private int _inspect;
    private (bool Code, bool Staff)? _bound;
    private bool _staff, _code, _dark, _plain, _busy, _failedLoad, _discard, _disposed;
    private ElementReference _dialog;
    private IJSObjectReference? _module;
    private DotNetObjectReference<IncidentReportDesigner>? _reference;

    private string Path => $"api/v2/tenants/{TenantId}/incident-reports";
    private IncidentReportDefinition Definition => _draft.Definition;
    private bool ReadOnly => _busy || _inspect > 0 || _summary?.Retired == true;
    private bool Dirty => _inspect == 0 && _draft != _saved;
    private bool CanWrite => !ReadOnly && _preview is not null && !string.IsNullOrWhiteSpace(_draft.Name);
    private string SourceLabel => SourceKind == "sensor" ? "Synthetic sensor" : "Infrastructure monitoring";

    protected override async Task OnParametersSetAsync()
    {
        var scope = (TenantId, SourceKind, ReportId);
        if (_scope == scope) return;
        if (_scope.HasValue)
        {
            await _lifetime.CancelAsync();
            if (!_disposed) await Closed.InvokeAsync();
            return;
        }
        _scope = scope;
        _sample = Samples(SourceKind)[0];
        _draft = new(SourceLabel + " report", Starter(SourceKind));
        Refresh();
        if (ReportId is not null) await LoadAsync(0);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/flows-editor.js");
            if (_disposed || _module is null) return;
            _reference = DotNetObjectReference.Create(this);
            await _module.InvokeVoidAsync("openConfigurationDialog", _dialog, _reference);
        }
        if (_module is not null && !_disposed && _bound != (_code, _staff))
        {
            _bound = (_code, _staff);
            await _module.InvokeVoidAsync("bindReportFields", _dialog, _code
                ? _fields.Where(f => !f.StaffOnly || _staff).Select(f => f.Path).ToArray() : null);
        }
    }

    private void Refresh()
    {
        _fields = Fields(SourceKind, _sample);
        _error = _validation = _status = null;
        _dependencies = null;
        _discard = false;
        try
        {
            _preview = Preview(Definition, _sample);
        }
        catch (ArgumentException error)
        {
            _preview = null;
            _validation = error.Message;
        }
        RefreshCanvas();
    }

    private void Edit(Draft next)
    {
        if (ReadOnly || next == _draft) return;
        if (_undo.Count >= 40) _undo.RemoveAt(0);
        _undo.Add(_draft);
        _redo.Clear();
        _draft = next;
        Refresh();
    }

    private void Travel(List<Draft> from, List<Draft> to)
    {
        if (ReadOnly || from.Count == 0) return;
        to.Add(_draft);
        _draft = from[^1];
        from.RemoveAt(from.Count - 1);
        Refresh();
    }

    private void Duplicate()
    {
        var name = _draft.Name;
        _draft = _draft with { Name = name[..Math.Min(name.Length, 113)] + " (copy)" };
        _saved = null;
        _inspect = 0;
        _summary = null;
        _undo.Clear();
        _redo.Clear();
        Refresh();
        _status = "The copy is local until you save it.";
    }

    private Task LoadAsync(int revision) => RunAsync(async (client, ct) =>
    {
        var id = _summary?.Id ?? ReportId;
        if (id is null || (_summary is not null && Dirty)) return;
        _failedLoad = _summary is null;
        var path = $"{Path}/{id:D}" + (revision == 0 ? "" : $"/revisions/{revision}");
        var document = await client.GetFromJsonAsync<IncidentReportDocument>(path, ct);
        if (document?.Summary.Id != id) throw new JsonException();
        Accept(document, revision);
        _failedLoad = false;
    });

    private void Accept(IncidentReportDocument document, int revision = 0)
    {
        if (document.Definition.SourceKind != SourceKind || document.Summary.SourceKind != SourceKind)
            throw new JsonException();
        if (revision == 0) _summary = document.Summary;
        _inspect = revision;
        _draft = new(document.Summary.Name, document.Definition);
        if (revision == 0) _saved = _draft;
        _undo.Clear();
        _redo.Clear();
        _index = 0;
        Refresh();
    }

    private async Task<T> PostAsync<T, TBody>(HttpClient client, string path, TBody body, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(Path + path, body, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new JsonException();
    }

    private async Task ValidateAsync(HttpClient client, CancellationToken ct)
    {
        var request = new IncidentReportPreview(Definition, _sample);
        var errors = await PostAsync<string[], IncidentReportPreview>(client, "/validate", request, ct);
        if (errors.Length > 0)
        {
            _validation = string.Join(" ", errors);
            _preview = null;
            return;
        }
        _preview = await PostAsync<IncidentReportRendering, IncidentReportPreview>(client, "/preview", request, ct);
        _validation = null;
        _status = "Server validation passed. This preview does not send an incident.";
    }

    private Task SaveAsync(bool publish) => RunAsync(async (client, ct) =>
    {
        if (_inspect != 0 || _summary?.Retired == true || string.IsNullOrWhiteSpace(_draft.Name)) return;
        await ValidateAsync(client, ct);
        if (_validation is not null) return;
        if (Dirty)
        {
            var request = new SaveIncidentReport(_summary?.Id, _draft.Name.Trim(), _summary?.Version ?? 0, Definition);
            Accept(await PostAsync<IncidentReportDocument, SaveIncidentReport>(client, "", request, ct));
            _status = "Draft saved.";
        }
        if (!publish || _summary is null) return;
        Accept(await PostAsync<IncidentReportDocument, IncidentReportChange>(client, $"/{_summary.Id:D}/publish",
            new(_summary.Version), ct));
        _status = $"Revision {_summary?.PublishedRevision} published. Select it to stage this version for the action.";
    });

    private Task ReviewRetirementAsync() => RunAsync(async (client, ct) =>
    {
        if (_summary is null || Dirty) return;
        _dependencies = await client.GetFromJsonAsync<string[]>($"{Path}/{_summary.Id:D}/dependencies", ct) ?? throw new JsonException();
    });

    private Task RetireAsync() => RunAsync(async (client, ct) =>
    {
        if (_summary is null || Dirty || _dependencies is null) return;
        Accept(await PostAsync<IncidentReportDocument, IncidentReportChange>(client,
            $"/{_summary.Id:D}/retire", new(_summary.Version), ct));
        _status = "Retired. Published Flows keep their original revisions.";
    });

    private async Task RunAsync(Func<HttpClient, CancellationToken, Task> action)
    {
        if (_busy || _disposed || _lifetime.IsCancellationRequested) return;
        _busy = true;
        _error = _status = null;
        try
        {
            using var client = ClientFactory.CreateClient("FlowsApi");
            await action(client, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
        {
            _error = (error as HttpRequestException)?.StatusCode switch
            {
                HttpStatusCode.Conflict => "A newer draft exists. Duplicate your edits or reopen the report before saving.",
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "This action requires report access in the selected tenant.",
                HttpStatusCode.NotFound => "This report or revision is no longer available.",
                _ => "The report operation did not finish. Reopen the library to check the current revision before retrying."
            };
        }
        finally { _busy = false; }
    }

    private async Task SelectAsync()
    {
        if (_summary is not { Published: { } pin, Retired: false } || Dirty || _inspect > 0 || _busy) return;
        if (!await CloseNativeAsync()) return;
        await Selected.InvokeAsync(pin);
        if (!_disposed) await Closed.InvokeAsync();
    }

    private Task RequestCloseAsync()
    {
        if (_busy) return Task.CompletedTask;
        if (!Dirty) return CloseAsync();
        _discard = true;
        return Task.CompletedTask;
    }

    private async Task CloseAsync()
    {
        if (await CloseNativeAsync()) await Closed.InvokeAsync();
    }

    private async Task<bool> CloseNativeAsync()
    {
        if (!_disposed && _module is not null) await _module.InvokeVoidAsync("closeConfigurationDialog", _dialog);
        // Native close restores focus immediately. A source change can dispose the old picker
        // while its browser acknowledgment is still in flight.
        return !_disposed;
    }

    [JSInvokable]
    public Task ConfigurationDialogDismissed() => _disposed ? Task.CompletedTask : InvokeAsync(() => Closed.InvokeAsync());

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _lifetime.CancelAsync();
        _lifetime.Dispose();
        _reference?.Dispose();
        if (_module is null) return;
        try { await _module.DisposeAsync(); }
        catch (JSDisconnectedException error) { Logger.LogDebug(error, "Disconnected report editor disposed."); }
    }
}
