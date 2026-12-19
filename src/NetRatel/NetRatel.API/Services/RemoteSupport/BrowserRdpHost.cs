using NetRatel.Shared.Contracts.RemoteSupport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services.RemoteSupport;

// Each API replica owns its own private Guacamole daemon. No published port or shared session pool.
internal sealed class BrowserRdpHost(IConfiguration config, IServiceScopeFactory scopes,
    TimeProvider clock, ILogger<BrowserRdpHost> log) : BackgroundService
{
    internal const int Port = 4822;
    private volatile bool _ready;
    private volatile bool _audioInput;
    private volatile bool _clipboardInput;
    internal bool PasteReady => _ready && _clipboardInput;
    internal bool MicrophoneReady => _ready && _audioInput;
    internal bool Ready => _ready;
    internal bool Enabled { get; } = config.GetValue<bool>("RemoteSupport:ManagedWindowsSignIn:BrowserEnabled");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Browser RDP gateway unavailable ({FailureType}).", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var options = new ProcessStartInfo("/usr/sbin/guacd", $"-f -b 127.0.0.1 -l {Port} -L error")
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = "/tmp"
        };
        options.Environment.Clear();
        options.Environment["HOME"] = "/tmp";
        options.Environment["WLOG_LEVEL"] = "OFF";
        using var process = Process.Start(options) ?? throw new IOException("Cannot start RDP provider.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await Task.Delay(500, ct);
            using var probe = new TcpClient(AddressFamily.InterNetwork);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                await probe.ConnectAsync(IPAddress.Loopback, Port, deadline.Token);
                var (_, args) = await GuacamoleSession.SelectAsync(probe.GetStream(), deadline.Token);
                var inputBuild = File.Exists("/usr/lib/netratel-rdp-input-v1");
                _clipboardInput = inputBuild && args.Contains("disable-copy") && args.Contains("disable-paste");
                _audioInput = inputBuild && args.Contains("enable-audio-input") && args.Contains("disable-audio") &&
                    (File.Exists("/usr/lib/x86_64-linux-gnu/freerdp3/libguacai-client.so") ||
                     File.Exists("/usr/lib/aarch64-linux-gnu/freerdp3/libguacai-client.so"));
                if (!_audioInput) log.LogWarning("Windows microphone unavailable. Check the RDP input plugin and provider build.");
            }
            probe.Close();
            if (process.HasExited) return;
            _ready = true;
            process.Exited += (_, _) => _ready = false;
            process.EnableRaisingEvents = true;
            while (!process.HasExited)
            {
                await TryReapAsync(ReapAsync, log, ct);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
        finally
        {
            _ready = false;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    // Reaping is housekeeping. A database outage must not kill guacd and
    // every unrelated desktop. Each active connection still enforces its lease.
    internal static async Task TryReapAsync(Func<CancellationToken, Task> reap, ILogger log, CancellationToken ct)
    {
        try { await reap(ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            log.LogWarning("Windows reservation cleanup deferred ({FailureType}).", error.GetType().Name);
        }
    }

    private async Task ReapAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var now = clock.GetUtcNow();
        var expired = await RemoteSupportLifecycleStore.WindowsRows(db).AsNoTracking()
            .Where(r => r.TerminalAtUtc == null && (r.V3RouteExpiresAtUtc <= now || r.ExpiresAtUtc <= now))
            .OrderBy(r => r.CreatedAtUtc).Take(128)
            .Select(r => new RemoteSupportSessionKey(r.TenantId, r.AgentId, r.Id)).ToArrayAsync(ct);
        foreach (var key in expired)
            await RemoteSupportLifecycleStore.ChangeWindowsAsync(db, key, null, null, "expired", ct);
    }
}
