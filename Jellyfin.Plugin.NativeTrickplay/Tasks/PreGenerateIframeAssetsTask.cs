using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeTrickplay.Tasks;

/// <summary>
/// Walks every video item in the library and pre-encodes its iframe asset
/// if not already cached. Mirrors Jellyfin's existing "Generate Trickplay
/// Images" task — runs daily by default, off-hours, so the user never
/// pays the 10–30s ffmpeg cost at scrub time. First run on a large library
/// can take hours; subsequent runs only catch up newly-added items.
/// </summary>
public sealed class PreGenerateIframeAssetsTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IframeAssetCache _cache;
    private readonly ILogger<PreGenerateIframeAssetsTask> _logger;

    public PreGenerateIframeAssetsTask(
        ILibraryManager libraryManager,
        IframeAssetCache cache,
        ILogger<PreGenerateIframeAssetsTask> logger)
    {
        _libraryManager = libraryManager;
        _cache = cache;
        _logger = logger;
    }

    public string Name => "Pre-generate Native Trickplay I-frames";
    public string Key => "PreGenerateNativeTrickplayIframes";
    public string Description =>
        "Encodes I-frame trickplay assets for every video item so the first scrub is instant. "
        + "Long-running on first execution, fast thereafter (skips already-cached items).";
    public string Category => "Native Trickplay";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks   // 4 AM, after Jellyfin's 3 AM trickplay images
        }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is null || !Plugin.Instance.Configuration.Enabled)
        {
            _logger.LogInformation("[NativeTrickplay] pre-gen: plugin disabled, skipping");
            return;
        }

        // Limit to actual playable video kinds. Skip virtual / placeholder items.
        // AncestorIds restricts the recursive walk to items rooted at the
        // *current* set of top-level libraries — without it, GetItemList
        // returns every video row in Jellyfin's DB, including orphans whose
        // parent library was removed from the dashboard but whose BaseItem
        // rows haven't been pruned yet (Jellyfin only deletes them on the
        // next ValidateTopLibraryFolders pass). Encoding those phantoms
        // wastes CPU and disk on items that will never be played back.
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[]
            {
                BaseItemKind.Movie,
                BaseItemKind.Episode,
                BaseItemKind.MusicVideo,
                BaseItemKind.Video,
            },
            Recursive = true,
            IsVirtualItem = false,
            AncestorIds = _libraryManager.GetUserRootFolder().Children?
                .OfType<Folder>().Select(f => f.Id).ToArray() ?? Array.Empty<Guid>(),
        };

        var items = _libraryManager.GetItemList(query);
        var total = items.Count;
        _logger.LogInformation("[NativeTrickplay] pre-gen start: {Total} candidate items", total);
        if (total == 0)
        {
            progress.Report(100);
            return;
        }

        int processed = 0, generated = 0, cached = 0, failed = 0, unreachable = 0, backedOff = 0;

        // Keep as many encodes in flight as "Concurrent encodes" allows. The
        // task used to await each item before asking for the next, so it ran
        // one encode at a time whatever the setting said.
        var running = new List<Task>();
        async Task Encode(BaseItem item)
        {
            try
            {
                // WaitAsync lets the user cancel the scheduled task without
                // killing the in-flight ffmpeg — ffmpeg uses
                // ApplicationStopping internally and will finish encoding
                // the current item to disk, where the next run picks up.
                await _cache.GetOrCreateAsync(item.Id).WaitAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref generated);
                _logger.LogDebug("[NativeTrickplay] pre-gen: encoded {Id} ({Name})", item.Id, item.Name);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (EncodeBackoffException)
            {
                Interlocked.Increment(ref backedOff);
            }
            catch (SourceUnreachableException)
            {
                Interlocked.Increment(ref unreachable);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                _logger.LogWarning("[NativeTrickplay] pre-gen: failed for {Id} ({Name}): {Error}", item.Id, item.Name, FirstLine(ex.Message));
            }
        }

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            progress.Report(100.0 * processed / total);

            if (string.IsNullOrEmpty(item.Path)) continue;

            if (_cache.IsCached(item.Id))
            {
                cached++;
                continue;
            }
            // Mount offline: nothing to encode from, and nothing wrong with
            // the item. Count it once here, not as thousands of failures.
            if (!System.IO.File.Exists(item.Path) && !System.IO.Directory.Exists(item.Path))
            {
                unreachable++;
                continue;
            }

            var limit = Math.Max(1, Plugin.Instance?.Configuration.MaxConcurrentGenerations ?? 1);
            while (running.Count >= limit)
            {
                var done = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(done);
                await done.ConfigureAwait(false); // surfaces cancellation
            }
            running.Add(Encode(item));
        }
        await Task.WhenAll(running).ConfigureAwait(false);

        _logger.LogInformation(
            "[NativeTrickplay] pre-gen done: {Processed}/{Total} processed, {Generated} encoded, {Cached} already-cached, {Failed} failed, "
            + "{BackedOff} waiting to be retried after an earlier failure, {Unreachable} with an unreachable source file",
            processed, total, generated, cached, failed, backedOff, unreachable);
    }

    private static string FirstLine(string s)
    {
        var idx = s.IndexOf('\n');
        return idx < 0 ? s : s[..idx];
    }
}
