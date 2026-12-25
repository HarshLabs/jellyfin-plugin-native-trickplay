using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>
/// Auto-resume service: at plugin startup, scans the cache root for items
/// whose previous encode was interrupted (Jellyfin crash, plugin upgrade,
/// power failure, manual kill, etc.) and re-queues them via the existing
/// warmup machinery so they finish in the background without the user
/// having to play the item or wait for the daily pre-gen task.
///
/// Detection is structural: a cache directory containing
/// <c>iframe.m4s.tmp</c> with no successfully-written
/// <c>.source-mtime</c> stamp means a previous <c>GenerateAsync</c> was
/// running but never reached its final move/stamp step. Empty dirs and
/// dirs with valid finished caches are left alone.
///
/// Runs once, 30 seconds after the plugin loads, so it doesn't compete
/// with Jellyfin's own boot work or with active playback that's spinning
/// up its segment ffmpeg.
/// </summary>
public sealed class StartupResumeService : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    private readonly IframeAssetCache _cache;
    private readonly IApplicationPaths _paths;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<StartupResumeService> _logger;
    private readonly CancellationTokenSource _shutdownCts = new();

    public StartupResumeService(
        IframeAssetCache cache,
        IApplicationPaths paths,
        ILibraryManager libraryManager,
        ILogger<StartupResumeService> logger)
    {
        _cache = cache;
        _paths = paths;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartupDelay, _shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            // Reclaim runs first: after a server reinstall / DB rebuild the
            // cache dirs reference the OLD install's item ids, so the resume
            // scan below would classify every one of them as an orphan.
            // Relinking them here means a user who reinstalls, points the
            // cache path back at the old location, and restarts gets their
            // full cache back without touching the dashboard.
            try
            {
                if (Plugin.Instance?.Configuration is { Enabled: true })
                {
                    _cache.ReclaimOrphans();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[NativeTrickplay] startup reclaim scan failed");
            }
            try
            {
                // Before anything else can age: see the method's comment.
                _cache.KeepOutOfJellyfinCacheCleanup();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[NativeTrickplay] could not refresh cache file times");
            }
            try
            {
                ResumeInterruptedEncodes();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[NativeTrickplay] startup resume scan failed");
            }
        }, _shutdownCts.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdownCts.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose() => _shutdownCts.Dispose();

    private void ResumeInterruptedEncodes()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null || !cfg.Enabled || !cfg.ResumeInterruptedEncodesOnStartup) return;

        var root = _cache.GetCacheRoot();
        if (!Directory.Exists(root))
        {
            _logger.LogDebug("[NativeTrickplay] resume scan: cache root does not exist, nothing to resume");
            return;
        }

        int scanned = 0, resumed = 0, skipped = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            scanned++;
            var name = Path.GetFileName(dir);
            if (!Guid.TryParseExact(name, "N", out var itemId)) continue;

            // "An encode was owed when the server went down": the partial
            // output of the encode that was running, or the marker of one
            // that was still waiting for a slot.
            var interrupted = File.Exists(Path.Combine(dir, "iframe.m4s.tmp"))
                || File.Exists(Path.Combine(dir, IframeAssetCache.QueuedFile));
            if (!interrupted) { skipped++; continue; }
            if (_cache.IsCached(itemId))
            {
                // A regenerate was interrupted: the previous entry is intact
                // and keeps serving. Clear the leftovers, don't re-encode.
                try
                {
                    File.Delete(Path.Combine(dir, "iframe.m4s.tmp"));
                    File.Delete(Path.Combine(dir, "iframe.m3u8.tmp"));
                    File.Delete(Path.Combine(dir, IframeAssetCache.QueuedFile));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                skipped++;
                continue;
            }

            // Item must still exist in the library — otherwise the
            // orphan dir is dead and should be cleaned by the pruner,
            // not regenerated.
            if (_libraryManager.GetItemById(itemId) is not BaseItem)
            {
                _logger.LogDebug("[NativeTrickplay] resume scan: skipping orphan dir for missing item {ItemId}", itemId);
                skipped++;
                continue;
            }

            _cache.Warmup(itemId);
            resumed++;
            _logger.LogInformation("[NativeTrickplay] resume scan: re-queued interrupted encode for {ItemId}", itemId);
        }

        if (resumed > 0)
        {
            _logger.LogInformation(
                "[NativeTrickplay] resume scan complete: {Scanned} dirs checked, {Resumed} re-queued, {Skipped} skipped",
                scanned, resumed, skipped);
        }
        else
        {
            _logger.LogDebug(
                "[NativeTrickplay] resume scan complete: {Scanned} dirs checked, nothing to resume",
                scanned);
        }
    }
}
