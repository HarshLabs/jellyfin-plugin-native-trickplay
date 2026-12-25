using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeTrickplay.Tasks;

/// <summary>
/// Three-phase cache pruner. Runs daily by default; configurable + manually runnable
/// from the dashboard. Each phase is gated by config so the user can disable any of
/// them independently. Phases run in cost order: orphan removal is free, age-based
/// is cheap, size cap is the most aggressive.
/// </summary>
public sealed class PruneTrickplayCacheTask : IScheduledTask
{
    private readonly IframeAssetCache _cache;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PruneTrickplayCacheTask> _logger;

    public PruneTrickplayCacheTask(
        IframeAssetCache cache,
        ILibraryManager libraryManager,
        ILogger<PruneTrickplayCacheTask> logger)
    {
        _cache = cache;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>Days an entry must have been without a library item before it is deleted.</summary>
    internal const int OrphanGraceDays = 7;

    /// <summary>Up to this many replaced or damaged entries are always handled, whatever their share.</summary>
    internal const int MassChangeFloor = 10;

    /// <summary>
    /// True when so many entries look replaced or damaged in one run (more
    /// than a quarter of the cache, and more than <see cref="MassChangeFloor"/>)
    /// that the cause is more likely the storage than the films.
    /// </summary>
    internal static bool ExceedsMassChangeLimit(int suspect, int total) => suspect > Math.Max(MassChangeFloor, total / 4);

    public string Name => "Prune Native Trickplay Cache";
    public string Key => "PruneNativeTrickplayCache";
    public string Description =>
        "Removes I-frame cache entries for items that left the library a week or more ago, items not "
        + "scrubbed in a configurable number of days, and (optionally) the least-recently-"
        + "used entries when total cache size exceeds a configured cap.";
    public string Category => "Native Trickplay";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        }
    ];

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Snapshot config once per run — admin edits during a run shouldn't change behavior mid-flight.
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // Phase R (reclaim) — BEFORE the snapshot and before any deletion.
        // After a server reinstall / DB rebuild every cache entry looks like
        // an "orphan" (the directory GUIDs reference the old install's item
        // ids) even though the media files and their finished trickplay
        // assets are perfectly valid. Relink what we can first; only entries
        // that genuinely match nothing are then eligible for phase 1
        // deletion. Without this ordering, the first scheduled run after a
        // reinstall would silently delete the user's entire cache.
        _cache.KeepOutOfJellyfinCacheCleanup();
        // A previous entry that a failed regenerate could not put back is put
        // back before anything is matched, judged or measured. One that still
        // cannot be put back is judged like any other entry below, but phase 0
        // never deletes its folder (TryEvictStale); it stays an ordinary
        // entry for the age and size phases.
        var stuckSetAside = _cache.RestoreAllSetAside();
        if (stuckSetAside.Count > 0)
        {
            _logger.LogWarning(
                "[NativeTrickplay] set-aside thumbnails of {Count} item(s) still cannot be put back or cleared; kept for the next run",
                stuckSetAside.Count);
        }
        var reclaimed = _cache.ReclaimOrphans();
        if (reclaimed.Orphans > 0)
        {
            _logger.LogInformation(
                "[NativeTrickplay] phase R (reclaim): relinked {Relinked} of {Orphans} orphaned entries",
                reclaimed.Relinked, reclaimed.Orphans);
        }

        // Materialize the snapshot up front. Iteration is cheap (file metadata only),
        // and we want a stable view for the size-cap phase that may need to evict by LRU order.
        var snapshot = _cache.EnumerateCache().ToList();
        if (snapshot.Count == 0)
        {
            _logger.LogInformation("[NativeTrickplay] prune: cache is empty, nothing to do");
            progress.Report(100);
            return Task.CompletedTask;
        }

        long totalBytes = snapshot.Sum(e => e.SizeBytes);
        _logger.LogInformation(
            "[NativeTrickplay] prune start: {Count} entries, {SizeMb} MB total",
            snapshot.Count, totalBytes / (1024 * 1024));

        var evicted = new HashSet<Guid>();
        int stale = 0, orphans = 0, aged = 0, capped = 0;
        long staleBytes = 0, orphanBytes = 0, agedBytes = 0, cappedBytes = 0;

        // Phase 0: entries that can no longer be served — produced by an
        // older encoder pipeline, damaged, left half-written, or made from a
        // source file that has since been replaced. Playback would re-encode
        // them anyway; evicting frees the space now.
        //
        // An entry whose source file cannot be reached is NOT in this set
        // (GetCacheState keeps it valid): an offline mount must never empty
        // the cache.
        //
        // TryEvict is in-flight-aware (it skips items currently being
        // encoded), so concurrent regeneration is safe.
        var suspect = new List<CacheEntry>();
        // Entries a safeguard has decided to keep in this run: unreadable
        // ones, a mass change, orphans inside their grace period. The age and
        // size phases below must not delete them either — otherwise the
        // safeguard only chooses which phase does the deleting. The one
        // exception: orphans in grace count toward the size cap and go first.
        var protectedIds = new HashSet<Guid>();
        var graceOrphans = new List<(CacheEntry Entry, DateTime Since)>();
        for (int i = 0; i < snapshot.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = snapshot[i];
            // Item gone: Phase 1 handles it.
            if (_libraryManager.GetItemById(entry.ItemId) is null) continue;
            _cache.ClearOrphaned(entry);

            var state = _cache.GetCacheState(entry.ItemId);
            if (state == CacheState.Valid) continue;
            if (state == CacheState.Unknown)
            {
                // Could not be read (permissions, I/O error). Nothing is
                // known about it; it is never deleted on that basis.
                protectedIds.Add(entry.ItemId);
                continue;
            }
            // Replaced-looking, damaged, or an entry with some of its files
            // gone (a half-restored cache): judged together, below.
            if (state is CacheState.SourceChanged or CacheState.Corrupt
                || (state == CacheState.Missing && _cache.HasAssetFiles(entry)))
            {
                suspect.Add(entry);
                continue;
            }

            if (_cache.TryEvictStale(entry.ItemId))
            {
                evicted.Add(entry.ItemId);
                stale++;
                staleBytes += entry.SizeBytes;
            }
        }

        // Safety stop. A handful of replaced files or damaged entries per
        // night is normal. A large share of the cache turning up "replaced"
        // or "damaged" at once is far more likely a mount that now shows
        // different timestamps or sizes (restored backup, moved storage, a
        // share mounted with other options) than real change — and deleting
        // on that signal would cost days of re-encoding. Leave them: they are
        // not served, each is overwritten in place when its item is next
        // played or an admin generates it, and they are valid again by
        // themselves if the mount goes back to normal. The pre-generate task
        // applies the same rule. (An encoder change is handled above and is
        // not limited: there every entry really is obsolete.)
        if (ExceedsMassChangeLimit(suspect.Count, snapshot.Count))
        {
            _logger.LogWarning(
                "[NativeTrickplay] phase 0: {Count} of {Total} entries look replaced or damaged at once — keeping them, because that pattern "
                + "usually means the storage changed, not the films. They are rebuilt as their items are played; "
                + "to rebuild them all now, use Generate on the plugin page.",
                suspect.Count, snapshot.Count);
            foreach (var entry in suspect) protectedIds.Add(entry.ItemId);
        }
        else
        {
            foreach (var entry in suspect)
            {
                if (_cache.TryEvictStale(entry.ItemId))
                {
                    evicted.Add(entry.ItemId);
                    stale++;
                    staleBytes += entry.SizeBytes;
                }
            }
        }
        _logger.LogInformation(
            "[NativeTrickplay] phase 0 (stale encoder / corrupt / replaced source): evicted {Count} ({SizeMb} MB)",
            stale, staleBytes / (1024 * 1024));

        // Phase 1: orphan removal, after a grace period. Jellyfin removes the
        // items of files that disappear from a library folder that is still
        // partly reachable (one disk of a pool unmounted), and brings them
        // back under the same ids when the files return; their entries are
        // valid again at that moment. So an entry must have been an orphan
        // for OrphanGraceDays before it is deleted.
        if (cfg.PruneOrphans)
        {
            var graceCutoff = DateTime.UtcNow - TimeSpan.FromDays(OrphanGraceDays);
            int waiting = 0;
            graceOrphans.Clear();
            for (int i = 0; i < snapshot.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry = snapshot[i];
                if (_libraryManager.GetItemById(entry.ItemId) is null)
                {
                    if (_cache.OrphanedSince(entry) > graceCutoff)
                    {
                        waiting++;
                        protectedIds.Add(entry.ItemId);
                        graceOrphans.Add((entry, _cache.OrphanedSince(entry)));
                    }
                    else if (_cache.TryEvict(entry.ItemId))
                    {
                        evicted.Add(entry.ItemId);
                        orphans++;
                        orphanBytes += entry.SizeBytes;
                    }
                }
                progress.Report(33.0 * (i + 1) / snapshot.Count);
            }
            _logger.LogInformation(
                "[NativeTrickplay] phase 1 (orphans): evicted {Count} ({SizeMb} MB); {Waiting} more are kept until they have been orphaned for {Days} days, unless the size cap needs the room",
                orphans, orphanBytes / (1024 * 1024), waiting, OrphanGraceDays);
            _cache.ForgetFailuresOfRemovedItems();
        }
        else
        {
            progress.Report(33);
        }

        // Phase 2: age-based eviction.
        if (cfg.MaxAgeDays > 0)
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(cfg.MaxAgeDays);
            int processed = 0;
            foreach (var entry in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;
                progress.Report(33 + 33.0 * processed / snapshot.Count);

                if (evicted.Contains(entry.ItemId) || protectedIds.Contains(entry.ItemId)) continue;
                if (entry.LastAccessUtc >= cutoff) continue;
                if (_cache.TryEvict(entry.ItemId))
                {
                    evicted.Add(entry.ItemId);
                    aged++;
                    agedBytes += entry.SizeBytes;
                }
            }
            _logger.LogInformation(
                "[NativeTrickplay] phase 2 (age > {Days}d): evicted {Count} ({SizeMb} MB)",
                cfg.MaxAgeDays, aged, agedBytes / (1024 * 1024));
        }
        else
        {
            progress.Report(66);
        }

        // Phase 3: size cap (LRU). Only acts on entries that survived phases 1 and 2.
        if (cfg.MaxCacheGigabytes > 0)
        {
            long capBytes = (long)cfg.MaxCacheGigabytes * 1024L * 1024L * 1024L;
            // What counts toward the cap: healthy entries and orphans, grace
            // or not — the 7 days protect an orphan only while there is room.
            // Entries held by the mass-change stop and unreadable entries are
            // not counted and never deleted here: they are temporary, and
            // counting them would evict healthy entries in their place.
            var orphanSince = graceOrphans.ToDictionary(o => o.Entry.ItemId, o => o.Since);
            var counted = snapshot
                .Where(e => !evicted.Contains(e.ItemId) && (!protectedIds.Contains(e.ItemId) || orphanSince.ContainsKey(e.ItemId)))
                .ToList();
            long remainingBytes = counted.Sum(e => e.SizeBytes);

            if (remainingBytes > capBytes)
            {
                // Orphans go first, longest-orphaned first; then healthy
                // entries, least recently served first.
                var order = counted
                    .OrderBy(e => orphanSince.ContainsKey(e.ItemId) ? 0 : 1)
                    .ThenBy(e => orphanSince.TryGetValue(e.ItemId, out var since) ? since : e.LastAccessUtc)
                    .ToList();
                int processed = 0;
                foreach (var entry in order)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    processed++;
                    progress.Report(66 + 33.0 * processed / Math.Max(1, order.Count));

                    if (remainingBytes <= capBytes) break;
                    if (_cache.TryEvict(entry.ItemId))
                    {
                        evicted.Add(entry.ItemId);
                        capped++;
                        cappedBytes += entry.SizeBytes;
                        remainingBytes -= entry.SizeBytes;
                    }
                }
            }
            _logger.LogInformation(
                "[NativeTrickplay] phase 3 (cap {Cap} GB): evicted {Count} ({SizeMb} MB)",
                cfg.MaxCacheGigabytes, capped, cappedBytes / (1024 * 1024));
        }

        progress.Report(100);
        long evictedBytes = staleBytes + orphanBytes + agedBytes + cappedBytes;
        long postBytes = totalBytes - evictedBytes;
        int postCount = snapshot.Count - evicted.Count;
        _logger.LogInformation(
            "[NativeTrickplay] prune done: evicted {EvictCount} ({EvictMb} MB); kept {KeepCount} ({KeepMb} MB)",
            evicted.Count, evictedBytes / (1024 * 1024),
            postCount, postBytes / (1024 * 1024));

        return Task.CompletedTask;
    }
}
