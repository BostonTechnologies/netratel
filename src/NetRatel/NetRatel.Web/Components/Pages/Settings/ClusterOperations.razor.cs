using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using NetRatel.Shared.Contracts;
using NetRatel.Web.Services.Access;

namespace NetRatel.Web.Components.Pages.Settings;

public partial class ClusterOperations : IAsyncDisposable
{
    [CascadingParameter] public EffectiveAccessSummaryDto? Access { get; set; }
    [Inject] private IHttpClientFactory Clients { get; set; } = null!;
    [Inject] private IConfiguration Configuration { get; set; } = null!;
    private CancellationTokenSource? _stop;
    private Task? _reader;
    private ClusterSnapshot? _view;
    private readonly List<ReplicaPoint> _points = [];
    private string? _selected;
    private int _range = 15;
    private bool _denied, _paused, _connected, _started;
    private string _link = "Connecting";
    private static readonly int[] Ranges = [15, 60, 1440];
    private DateTimeOffset Now => DateTimeOffset.UtcNow;
    private bool Live => _connected && _view != null && (Now - _view.At).TotalSeconds <= 30;
    private string Link => _paused ? "Paused" : _connected && !Live ? "Stale" : _link;
    private bool Allowed => Access?.IsInstanceAdministrator == true && !_denied;

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (Allowed && !_started)
        {
            _started = true;
            Restart();
        }
        else if (!Allowed && _started)
        {
            _started = false;
            _stop?.Cancel();
            _view = null;
            _points.Clear();
        }
        return Task.CompletedTask;
    }

    private void Restart()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = new();
        _connected = false;
        _link = "Connecting";
        _reader = ReadAsync(_stop.Token);
    }

    private void Range(int minutes)
    {
        _range = minutes;
        Restart();
    }

    private void Pause()
    {
        _paused = !_paused;
        if (!_paused) Restart();
        else _stop?.Cancel();
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        var retry = 1;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var client = Clients.CreateClient("OrchestratorApi");
                    var route = _paused ? "snapshot" : "stream";
                    using var response = await client.GetAsync($"/api/v1/cluster/{route}?minutes={_range}", HttpCompletionOption.ResponseHeadersRead, ct);
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        ct.ThrowIfCancellationRequested();
                        _denied = true;
                        _view = null;
                        _points.Clear();
                        StateHasChanged();
                        return;
                    }
                    response.EnsureSuccessStatusCode();
                    if (_paused)
                    {
                        var snapshot = await response.Content.ReadFromJsonAsync<ClusterSnapshot>(ct);
                        ct.ThrowIfCancellationRequested();
                        if (snapshot != null) Apply(snapshot);
                        return;
                    }
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
                    while (!ct.IsCancellationRequested)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(22));
                        var line = await reader.ReadLineAsync(deadline.Token);
                        ct.ThrowIfCancellationRequested();
                        if (line == null) break;
                        if (line.StartsWith(": waiting", StringComparison.Ordinal)) { StateHasChanged(); continue; }
                        if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                        var frame = JsonSerializer.Deserialize<ClusterSnapshot>(line.AsSpan(6), JsonSerializerOptions.Web);
                        if (frame == null) break;
                        Apply(frame);
                        retry = 1;
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                }
                _connected = false;
                _link = "Disconnected · retrying";
                StateHasChanged();
                await Task.Delay(TimeSpan.FromSeconds(retry + Random.Shared.NextDouble()), ct);
                retry = Math.Min(30, retry * 2);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
    }

    private void Apply(ClusterSnapshot frame)
    {
        if (frame.History != null)
        {
            _points.Clear();
            _points.AddRange(frame.History);
        }
        else
        {
            foreach (var r in frame.Replicas.Where(r => r.Fresh(frame.At)))
            {
                if (_points.LastOrDefault(p => p.Id == r.Id)?.At >= r.At) continue;
                _points.Add(new(r.Id, r.At, r.Cpu, r.WorkingSet, r.ApiP95, r.DbMs, r.Agents, frame.Database?.SizeBytes, r.NetworkRx));
            }
            _points.RemoveAll(p => p.At < frame.At.AddMinutes(-_range));
            if (_points.Count > 24000) _points.RemoveRange(0, _points.Count - 24000);
        }
        _connected = true;
        _link = "Live";
        _view = frame;
        _selected ??= frame.Observer;
        StateHasChanged();
    }

    private static string Bytes(long? value) => value switch
    {
        null => "Unavailable",
        >= 1073741824 => $"{value / 1073741824d:0.##} GiB",
        >= 1048576 => $"{value / 1048576d:0.#} MiB",
        _ => $"{value / 1024d:0.#} KiB"
    };
    private static string Metric(double? value, string unit = "") => value.HasValue ? $"{value:0.##}{unit}" : "Unavailable";
    private static string Percent(double? value) => FormattableString.Invariant($"{Math.Clamp(value ?? 0, 0, 100):0.##}%");
    private static string Age(double seconds) => seconds < 60 ? $"{Math.Max(seconds, 0):0}s" :
        seconds < 3600 ? $"{seconds / 60:0}m" : $"{(int)(seconds / 86400)}d {(int)(seconds / 3600 % 24)}h";
    private string Status(ReplicaSample r)
    {
        var member = _view?.Members.FirstOrDefault(m => m.Id == r.Id);
        if (member?.Unreachable == true) return "Unreachable";
        if (!r.Fresh(Now)) return "Stale";
        if (_view?.Clustered == true && member?.Status != "Up") return member?.Status ?? "Membership unknown";
        if (!r.DatabaseConnected || r.Ready == false) return "Degraded";
        return r.Ready == true ? "Ready" : "Readiness unknown";
    }

    public async ValueTask DisposeAsync()
    {
        _stop?.Cancel();
        if (_reader != null) await _reader;
        _stop?.Dispose();
    }
}
