using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace NetRatel.Client.Service.Updates;

public sealed partial class AkkaClientAutoUpdateCoordinator
{
    private Guid _completedCacheCleanup;
    private bool _cacheCleanupActive;

    private void ReconcileAcceptedExtractionCache(CancellationToken ct)
    {
        if (!IsEnabled || !NativeServiceRecoveryPolicy.IsOwnedService) return;
        lock (_offerGate)
        {
            if (_disposed || _handoverStarted || _attemptCancellation is not null) return;
            _cacheCleanupActive = true;
        }

        try { ReconcileAcceptedExtractionCacheCore(ct); }
        finally
        {
            lock (_offerGate)
            {
                _cacheCleanupActive = false;
                if (_selectedAttempt is { Queued: true }) _offers.Writer.TryWrite(true);
            }
        }
    }

    private void ReconcileAcceptedExtractionCacheCore(CancellationToken ct)
    {
        var markerPath = Path.Combine(_stateDirectory, "extraction-cleanup.json");
        var statePath = Path.Combine(_stateDirectory, "state.json");
        try
        {
            if (!CanReadCacheEvidence(statePath)) return;
            var state = ReadJson(statePath, CoordinatorStateJsonContext.Default.PendingState);
            if (state is not { State: "accepted", AttemptId: { } attempt } || attempt == Guid.Empty ||
                attempt == _completedCacheCleanup || state.Version != _currentVersion) return;

            var result = ReadCacheCleanupReceipt(attempt, markerPath);
            if (result is null) return;

            // FileShare.None uses the same exclusive flock as the native Linux
            // updater and the same exclusive handle as the Windows updater.
            var lockPath = Path.Combine(_stateDirectory, "update.lock");
            if (!ProtectedUpdateState.IsProtectedFile(lockPath, protectContainingDirectory: true)) return;
            using var updateLock = TryOpenCacheUpdateLock(lockPath);
            if (updateLock is null || !CanReadCacheEvidence(statePath) ||
                ReadJson(statePath, CoordinatorStateJsonContext.Default.PendingState) != state)
                return;

            var running = Environment.ProcessPath;
            var activeImage = ResultImage(result.ActiveTarget);
            if (running is null || activeImage is null || !BundleExtractionCache.PathsEqual(running, activeImage) ||
                !ProtectedUpdateState.IsProtectedFile(activeImage))
                throw new IOException("The accepted image does not match the running Client executable.");
            var active = BundleExtractionCache.ReadBundleId(activeImage)
                ?? throw new IOException("The active apphost bundle ID is unavailable.");
            string? fallback = null;
            if (result.PreviousTarget is { Length: > 0 } previous)
            {
                var previousImage = ResultImage(previous);
                if (previousImage is null || !ProtectedUpdateState.IsProtectedFile(previousImage))
                    throw new IOException("The previous known-good Client executable is unavailable.");
                fallback = BundleExtractionCache.ReadBundleId(previousImage)
                    ?? throw new IOException("The previous apphost bundle ID is unavailable.");
            }

            if (BundleExtractionCache.Reconcile(AppContext.BaseDirectory, active, fallback, _writeLog, ct))
            {
                _completedCacheCleanup = attempt;
                File.Delete(markerPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or EntryPointNotFoundException or NotSupportedException)
        {
            _writeLog($"[UpdateManagement] Extraction cache cleanup deferred ({error.GetType().Name}).");
        }
    }

    private UpdateResult? ReadCacheCleanupReceipt(Guid attempt, string markerPath)
    {
        if (CanReadCacheEvidence(markerPath) &&
            ReadJson(markerPath, CoordinatorStateJsonContext.Default.UpdateResult) is { } marker && Matches(marker))
            return marker;

        if (!CanReadCacheEvidence(_resultPath) || !CanReadCacheEvidence(_readyPath)) return null;
        var result = ReadJson(_resultPath, CoordinatorStateJsonContext.Default.UpdateResult);
        var ready = ReadJson(_readyPath, CoordinatorStateJsonContext.Default.PendingReady);
        if (result is null || !Matches(result) || ready is not { Schema: "netratel.update.ready.v2" } ||
            ready.AttemptId != result.AttemptId || ready.ReleaseId != result.ReleaseId ||
            ready.Version != _currentVersion || ready.ConfirmationId == Guid.Empty)
            return null;

        // Native result delivery may archive the original receipt while an open
        // file or process still owns a cache. Keep the validated input for retry.
        ProtectedUpdateState.AtomicWriteJson(markerPath, result, CoordinatorStateJsonContext.Default.UpdateResult);
        return result;

        bool Matches(UpdateResult evidence) => evidence.AttemptId == attempt && evidence.ReleaseId != Guid.Empty &&
            evidence is { Schema: "netratel.update.result.v2", State: "Accepted" } &&
            evidence.Version == _currentVersion && evidence.RuntimeId == _runtimeId;
    }

    private static bool CanReadCacheEvidence(string path) => File.Exists(path) &&
        new FileInfo(path).Length <= 64 * 1024 && ProtectedUpdateState.IsProtectedFile(path, protectContainingDirectory: true);

    private static FileStream? TryOpenCacheUpdateLock(string path)
    {
        try { return File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; } // A native updater can still be finishing its accepted handover.
    }

    private static string? ResultImage(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        if (OperatingSystem.IsLinux())
            return Path.IsPathFullyQualified(target) ? Path.Combine(target, "NetRatel.Client") : null;

        var match = WindowsCacheServiceImage().Match(target);
        return match.Success ? match.Groups["path"].Value : null;
    }

    [GeneratedRegex("""^\s*(?:"(?<path>[^"]+\.exe)"|(?<path>\S+\.exe))(?:\s+--service)?\s*$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsCacheServiceImage();
}
