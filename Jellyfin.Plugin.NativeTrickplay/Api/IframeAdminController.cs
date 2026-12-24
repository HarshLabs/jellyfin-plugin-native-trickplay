using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeTrickplay.Api;

/// <summary>
/// Admin-only endpoints powering the cache management section of the
/// dashboard config page. Lets administrators inspect cache state,
/// trigger generation for selected items, and evict cached entries
/// without going through the playback flow.
///
/// All endpoints require elevation (admin user) since they can drive
/// substantial CPU/disk use.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("Plugins/NativeTrickplay")]
public sealed class IframeAdminController : ControllerBase
{
    private readonly IframeAssetCache _cache;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<IframeAdminController> _logger;

    public IframeAdminController(
        IframeAssetCache cache,
        ILibraryManager libraryManager,
        ILogger<IframeAdminController> logger)
    {
        _cache = cache;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Cache overview: total cached items + bytes, plus a per-library
    /// breakdown of cached vs uncached counts.
    /// </summary>
    /// <summary>
    /// Live in-flight generations. Polled by the dashboard every couple of
    /// seconds while encoding is happening so the admin sees progress
    /// without re-clicking "Refresh status".
    /// </summary>
    [HttpGet("Progress")]
    public ActionResult<ProgressResponse> GetProgress()
    {
        var inflight = _cache.EnumerateInFlight().ToList();
        return new ProgressResponse(inflight.Count, DateTime.UtcNow, inflight);
    }

    [HttpGet("Status")]
    public ActionResult<StatusResponse> GetStatus()
    {
        // Only count COMPLETE entries (those with a `.source-mtime` stamp).
        // Without this filter, the dashboard would show every queued / in-
        // flight / interrupted encode as "cached" because EnumerateCache
        // walks all directories under the cache root regardless of status.
        // After a server restart with thousands of items mid-encode,
        // StartupResumeService re-creates those directories with no stamp;
        // counting them would inflate the "cached items" KPI to ~100% when
        // most of those rows are still queuing up to be re-encoded.
        // Split complete entries into ones whose GUID still resolves to a
        // library item vs orphans (typically the aftermath of a server
        // reinstall / DB rebuild, where every item got a new id but the old
        // cache directory names keep the old ones). Orphans must NOT count
        // toward the "cached items" KPI — before this split, a reinstalled
        // server pointing at its old cache showed "4016 of 3999 · 100%"
        // while every per-library row and every playback lookup missed.
        var completeEntries = _cache.EnumerateCache().Where(e => e.IsComplete).ToList();
        var cachedEntries = new List<CacheEntry>();
        int orphanedItems = 0;
        long orphanedBytes = 0;
        foreach (var entry in completeEntries)
        {
            if (_libraryManager.GetItemById(entry.ItemId) is null)
            {
                orphanedItems++;
                orphanedBytes += entry.SizeBytes;
            }
            else
            {
                cachedEntries.Add(entry);
            }
        }

        long cachedBytes = cachedEntries.Sum(e => e.SizeBytes);
        var cachedIds = new HashSet<Guid>(cachedEntries.Select(e => e.ItemId));

        // Library breakdown — count of playable video items per top-level
        // library and how many are cached.
        var libraries = new List<LibraryStatus>();
        var views = _libraryManager.GetUserRootFolder().Children?.OfType<Folder>().ToList() ?? new List<Folder>();
        foreach (var lib in views)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = PlayableVideoKinds,
                Recursive = true,
                IsVirtualItem = false,
                ParentId = lib.Id,
            };
            var items = _libraryManager.GetItemList(query);
            int cached = items.Count(i => cachedIds.Contains(i.Id));
            libraries.Add(new LibraryStatus(lib.Id, lib.Name ?? "(unnamed)", items.Count, cached));
        }

        return new StatusResponse(
            cachedEntries.Count,
            cachedBytes,
            orphanedItems,
            orphanedBytes,
            libraries.OrderBy(l => l.Name).ToList(),
            // Logical core count of the box Jellyfin is running on. The
            // dashboard uses this to render a recommended "Concurrent
            // encodes" value alongside the input — the admin browser may
            // be on a different machine, so navigator.hardwareConcurrency
            // would be wrong here. Includes hyperthreads on x86 / SMT on
            // ARM; that's the right denominator for ffmpeg's -threads.
            Environment.ProcessorCount);
    }

    /// <summary>
    /// Paginated, filterable item listing with per-item cache status.
    /// Default page size 100; the dashboard UI uses search to narrow down.
    /// </summary>
    [HttpGet("Items")]
    public ActionResult<ItemsResponse> ListItems(
        [FromQuery] string? search,
        [FromQuery] Guid? libraryId,
        [FromQuery] string cached = "all",
        [FromQuery] string sort = "recent",
        [FromQuery] int offset = 0,
        [FromQuery] int limit = 100)
    {
        offset = Math.Max(0, offset);
        // Cap the per-request limit at 1000. The dashboard's "Load all" path
        // can paginate beyond this in chunks; clients that want everything
        // in one shot can request up to 1000 rows directly. Going higher
        // than 1000 in a single request risks slow rendering on the client
        // when entire libraries with thousands of episodes are returned.
        limit = Math.Clamp(limit, 1, 1000);

        var items = ResolveFilteredItems(search, libraryId, cached);

        // Pre-compute the cache size map once — EnumerateCache walks the
        // filesystem; calling it per-item is O(N²). Only include COMPLETE
        // entries (with `.source-mtime` stamp) so an item that's mid-encode
        // doesn't display a misleading partial size in its row alongside an
        // (incorrect) "cached" indicator. Cached-flag itself uses
        // TryGetCached which already validates completeness — this aligns
        // the displayed size with that flag.
        var sizeByItem = _cache.EnumerateCache()
            .Where(e => e.IsComplete)
            .ToDictionary(e => e.ItemId, e => e.SizeBytes);

        IEnumerable<ItemRow> rowSource = items.Select(i => MakeRow(i, sizeByItem));
        var rows = ApplySort(rowSource, sort).ToList();
        var page = rows.Skip(offset).Take(limit).ToList();
        return new ItemsResponse(rows.Count, offset, limit, page);
    }

    /// <summary>
    /// Apply the same search + library + cached filters as <see cref="ListItems"/>
    /// and return matching items (no sort, no pagination, no row enrichment).
    /// Used by the bulk Generate/Evict-by-filter endpoints so the dashboard's
    /// "Select all N matching" action can act on items the client never paged
    /// in. Search semantics, path-must-be-set check, and cached-true/false
    /// gating mirror ListItems exactly so the UI's selection count matches
    /// what the bulk action processes.
    /// </summary>
    private List<BaseItem> ResolveFilteredItems(string? search, Guid? libraryId, string? cached)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = PlayableVideoKinds,
            Recursive = true,
            IsVirtualItem = false,
        };
        if (libraryId.HasValue && libraryId.Value != Guid.Empty)
        {
            query.ParentId = libraryId.Value;
        }
        else
        {
            // Restrict to items whose ancestor chain includes one of the
            // *current* top-level libraries. Without this, GetItemList returns
            // every video row in Jellyfin's DB — including orphans whose
            // parent library was just removed from the dashboard but whose
            // BaseItem rows haven't been pruned yet (Jellyfin only deletes
            // them on the next library scan via ValidateTopLibraryFolders).
            // Mirroring /Status's enumeration keeps the dashboard's "Find &
            // select" total in sync with the Cache Status widget.
            //
            // AncestorIds (not TopParentIds) is the right primitive: it joins
            // through the AncestorIds table, so it accepts the same library
            // IDs /Status uses with ParentId. TopParentIds compares against a
            // denormalized TopParentId column whose value is the persisted
            // CollectionFolder row's GUID — not necessarily what
            // GetUserRootFolder().Children yields here.
            query.AncestorIds = _libraryManager.GetUserRootFolder().Children?
                .OfType<Folder>().Select(f => f.Id).ToArray() ?? Array.Empty<Guid>();
        }

        IEnumerable<BaseItem> items = _libraryManager.GetItemList(query);

        // Search filter — see ParseSearchQuery for what it recognizes. The
        // raw query is parsed into (tokens, season?, episode?) and we apply
        // each piece independently:
        //   * every text token must appear (case + accent insensitive) in
        //     the item Name OR (for episodes) the SeriesName — AND-logic so
        //     "the walking dead" requires all three words to match
        //   * a season token restricts to episodes whose ParentIndexNumber
        //     matches; non-episodes are dropped if S/E was specified
        //   * an episode token restricts likewise to IndexNumber
        // We don't rely on InternalItemsQuery.SearchTerm because Jellyfin's
        // built-in only matches item.Name, missing episodes whose user-
        // visible identity comes from the parent series ("Episode 18" alone
        // tells the user nothing).
        if (!string.IsNullOrWhiteSpace(search))
        {
            var (tokens, season, episode) = ParseSearchQuery(search);
            items = items.Where(i =>
            {
                foreach (var token in tokens)
                {
                    bool match = ContainsCiAccentless(i.Name, token);
                    if (!match && i is Episode tep) match = ContainsCiAccentless(tep.SeriesName, token);
                    if (!match) return false;
                }

                if (season.HasValue || episode.HasValue)
                {
                    if (i is not Episode ep) return false;
                    if (season.HasValue && ep.ParentIndexNumber != season.Value) return false;
                    if (episode.HasValue && ep.IndexNumber != episode.Value) return false;
                }
                return true;
            });
        }

        items = items.Where(i => !string.IsNullOrEmpty(i.Path));

        // Cached filter: compare against the cache state once.
        if (!string.IsNullOrEmpty(cached) && !cached.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            bool wantCached = cached.Equals("true", StringComparison.OrdinalIgnoreCase);
            var cachedSet = new HashSet<Guid>(_cache.EnumerateCache().Where(e => e.IsComplete).Select(e => e.ItemId));
            items = items.Where(i => cachedSet.Contains(i.Id) == wantCached);
        }

        return items.ToList();
    }

    private static IEnumerable<ItemRow> ApplySort(IEnumerable<ItemRow> rows, string sort)
    {
        // Tie-breakers always end with title so identical sort keys produce
        // a stable, alphabetic order.
        var ci = StringComparer.OrdinalIgnoreCase;
        return sort.ToLowerInvariant() switch
        {
            "name" => rows.OrderBy(r => r.Name, ci),
            "name_desc" => rows.OrderByDescending(r => r.Name, ci),
            "series" => rows
                .OrderBy(r => r.SeriesName ?? r.Name, ci)
                .ThenBy(r => r.SeasonNumber ?? int.MaxValue)
                .ThenBy(r => r.EpisodeNumber ?? int.MaxValue)
                .ThenBy(r => r.Name, ci),
            "size" => rows.OrderByDescending(r => r.CacheSizeBytes ?? 0).ThenBy(r => r.Name, ci),
            "size_asc" => rows.OrderBy(r => r.CacheSizeBytes ?? long.MaxValue).ThenBy(r => r.Name, ci),
            "cached" => rows.OrderByDescending(r => r.Cached).ThenBy(r => r.Name, ci),
            "uncached" => rows.OrderBy(r => r.Cached).ThenBy(r => r.Name, ci),
            "runtime" => rows.OrderByDescending(r => r.RunTimeTicks ?? 0).ThenBy(r => r.Name, ci),
            // "recent" (default) — fall back to anything that walks well in
            // the absence of a DateCreated field on the row. We added a
            // hidden surrogate via the Items query order before this point;
            // here we just keep the iteration order, then alpha tie-break.
            _ => rows,
        };
    }

    /// <summary>
    /// Contains-check that's both case-insensitive AND accent-insensitive,
    /// so "pokemon" matches "Pokémon" and "cafe" matches "café". Uses the
    /// invariant culture's CompareInfo with IgnoreNonSpace which strips
    /// combining marks during comparison.
    /// </summary>
    private static bool ContainsCiAccentless(string? haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return false;
        return CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            haystack, needle,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;
    }

    /// <summary>
    /// Queue generation for one or more items. Idempotent: items already
    /// cached or in flight return immediately. Non-existent items are skipped.
    /// </summary>
    [HttpPost("Generate")]
    public ActionResult<MutationResponse> Generate([FromBody] ItemIdsRequest req)
    {
        if (req?.ItemIds is null || req.ItemIds.Count == 0)
            return new MutationResponse(0, 0);

        int queued = 0, skipped = 0;
        foreach (var id in req.ItemIds)
        {
            if (id == Guid.Empty || _libraryManager.GetItemById(id) is not BaseItem item || item.IsFolder)
            {
                skipped++;
                continue;
            }
            // An explicit request: ignore the failure back-off. Force is the
            // dashboard's "Regenerate": encode again although a valid entry
            // exists (it keeps serving until the new one replaces it).
            _cache.Warmup(id, isPriority: false, byAdmin: true, regenerate: req.Force);
            queued++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin Generate: {Queued} queued, {Skipped} skipped",
            queued, skipped);
        return new MutationResponse(queued, skipped);
    }

    /// <summary>
    /// Cancel one or more in-flight encodes (queued or running). Idempotent:
    /// items not currently in flight are silently skipped. Cancellation
    /// kills any running ffmpeg, releases the encoder slot, and deletes
    /// the partial .tmp output. Any previously-completed cache for the same
    /// item remains intact and continues serving.
    /// </summary>
    [HttpPost("Cancel")]
    public ActionResult<CancelResponse> Cancel([FromBody] ItemIdsRequest req)
    {
        if (req?.ItemIds is null || req.ItemIds.Count == 0)
            return new CancelResponse(0, 0);

        int canceled = 0, skipped = 0;
        foreach (var id in req.ItemIds)
        {
            if (id == Guid.Empty) { skipped++; continue; }
            if (_cache.TryCancel(id)) canceled++;
            else skipped++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin Cancel: {Canceled} canceled, {Skipped} skipped",
            canceled, skipped);
        return new CancelResponse(canceled, skipped);
    }

    /// <summary>
    /// Cancel every in-flight encode (queued + running). Convenience for
    /// the dashboard's "Cancel all" action — saves the client from
    /// enumerating the inflight list and posting N item IDs back.
    /// </summary>
    [HttpPost("CancelAll")]
    public ActionResult<CancelResponse> CancelAll()
    {
        int canceled = 0;
        // Snapshot the inflight list first — TryCancel mutates _inflightProgress
        // via the encode worker's finally block, which would invalidate an
        // in-flight enumeration.
        var ids = _cache.EnumerateInFlight().Select(p => p.ItemId).ToList();
        foreach (var id in ids)
        {
            if (_cache.TryCancel(id)) canceled++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin CancelAll: {Canceled} of {Total} canceled",
            canceled, ids.Count);
        return new CancelResponse(canceled, ids.Count - canceled);
    }

    /// <summary>
    /// Evict cache entries for one or more items. In-flight encodes are
    /// skipped (the cache returns false from TryEvict in that case).
    /// </summary>
    [HttpPost("Evict")]
    public ActionResult<MutationResponse> Evict([FromBody] ItemIdsRequest req)
    {
        if (req?.ItemIds is null || req.ItemIds.Count == 0)
            return new MutationResponse(0, 0);

        int evicted = 0, skipped = 0;
        foreach (var id in req.ItemIds)
        {
            if (id == Guid.Empty || !_cache.TryEvict(id)) skipped++;
            else evicted++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin Evict: {Evicted} evicted, {Skipped} skipped",
            evicted, skipped);
        return new MutationResponse(evicted, skipped);
    }

    /// <summary>
    /// Bulk generate every item matching a filter — the same filter the
    /// dashboard's /Items search uses. Backs the dashboard's "Select all
    /// N matching" action: the client paginates results in chunks, but
    /// for bulk generate-by-filter the server iterates the entire match
    /// set so the user doesn't have to load every page first.
    /// </summary>
    [HttpPost("GenerateMatching")]
    public ActionResult<MutationResponse> GenerateMatching([FromBody] FilterRequest req)
    {
        var items = ResolveFilteredItems(req?.Search, req?.LibraryId, req?.Cached);
        int queued = 0, skipped = 0;
        foreach (var item in items)
        {
            if (item.IsFolder) { skipped++; continue; }
            _cache.Warmup(item.Id, isPriority: false, byAdmin: true, regenerate: false);
            queued++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin GenerateMatching: queued {Queued} (filter: search='{Search}' library='{Library}' cached='{Cached}')",
            queued, req?.Search ?? "", req?.LibraryId, req?.Cached ?? "all");
        return new MutationResponse(queued, skipped);
    }

    /// <summary>
    /// Bulk evict every cached entry matching a filter. Same filter shape
    /// as <see cref="GenerateMatching"/>. Items currently mid-encode are
    /// silently skipped by TryEvict and counted in Skipped.
    /// </summary>
    [HttpPost("EvictMatching")]
    public ActionResult<MutationResponse> EvictMatching([FromBody] FilterRequest req)
    {
        var items = ResolveFilteredItems(req?.Search, req?.LibraryId, req?.Cached);
        int evicted = 0, skipped = 0;
        foreach (var item in items)
        {
            if (_cache.TryEvict(item.Id)) evicted++;
            else skipped++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin EvictMatching: evicted {Evicted}, skipped {Skipped} (filter: search='{Search}' library='{Library}' cached='{Cached}')",
            evicted, skipped, req?.Search ?? "", req?.LibraryId, req?.Cached ?? "all");
        return new MutationResponse(evicted, skipped);
    }

    /// <summary>
    /// Bulk generate every item in a specific library. The dashboard
    /// uses this for the "Generate all in [Library]" button — saves the
    /// client from having to enumerate + post N item IDs over HTTP.
    /// </summary>
    [HttpPost("GenerateLibrary")]
    public ActionResult<MutationResponse> GenerateLibrary([FromBody] LibraryRequest req)
    {
        if (req is null || req.LibraryId == Guid.Empty) return new MutationResponse(0, 0);

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = PlayableVideoKinds,
            Recursive = true,
            IsVirtualItem = false,
            ParentId = req.LibraryId,
        };
        var items = _libraryManager.GetItemList(query);
        int queued = 0;
        foreach (var item in items)
        {
            if (item.IsFolder || string.IsNullOrEmpty(item.Path)) continue;
            _cache.Warmup(item.Id, isPriority: false, byAdmin: true, regenerate: false);
            queued++;
        }
        _logger.LogInformation(
            "[NativeTrickplay] admin GenerateLibrary: queued {Count} items from library {Library}",
            queued, req.LibraryId);
        return new MutationResponse(queued, items.Count - queued);
    }

    /// <summary>
    /// Relink orphaned cache entries to their current library items — the
    /// recovery path after a server reinstall / DB rebuild where item GUIDs
    /// changed but the media files and their finished trickplay assets did
    /// not. Backs the dashboard's "Relink orphaned entries" banner button;
    /// matching rules live in <see cref="IframeAssetCache.ReclaimOrphans"/>.
    /// Synchronous: a few thousand entries stat one file each, so worst case
    /// is a handful of seconds on spinning disks — acceptable for an
    /// explicit admin action, and returning the counts inline lets the UI
    /// report "relinked N of M" without polling.
    /// </summary>
    [HttpPost("Reclaim")]
    public ActionResult<ReclaimResult> Reclaim()
    {
        var result = _cache.ReclaimOrphans();
        _logger.LogInformation(
            "[NativeTrickplay] admin Reclaim: relinked {Relinked} of {Orphans} orphaned entries",
            result.Relinked, result.Orphans);
        return result;
    }

    /// <summary>
    /// Parse a free-form search string into (text tokens, season?, episode?).
    /// All non-S/E whitespace-separated words become tokens that must ALL
    /// match (AND-logic) somewhere in the candidate's Name or SeriesName.
    /// Matching is case + accent insensitive (see ContainsCiAccentless).
    ///
    /// Recognized season/episode forms (case-insensitive, word-boundary aware
    /// so we don't accidentally consume "S1" inside a word like "S1mple"):
    ///   S6E18 / s6e18 / S06E18  → season=6, episode=18
    ///   1x05                     → season=1, episode=5  (alt notation)
    ///   Season 6 / season6       → season=6
    ///   Episode 18 / episode18   → episode=18
    ///   S7  / s7                 → season=7  (only if no combined match)
    ///   E18 / e18                → episode=18
    ///
    /// Multiple S/E forms in the same query are honored most-specific-first;
    /// once season/episode is set, later patterns can't overwrite. Stripping
    /// is done in-place on the working string so leftover words (the actual
    /// title text) are returned cleanly with collapsed whitespace.
    /// </summary>
    internal static (List<string> Tokens, int? Season, int? Episode) ParseSearchQuery(string raw)
    {
        const RegexOptions opts = RegexOptions.IgnoreCase;
        var s = raw.Trim();
        int? season = null, episode = null;

        // Pattern table — first match wins for season/episode each, and the
        // matched span is removed from the working string so it doesn't
        // leak into the text tokens.
        // TryParse, not Parse: `\d+` is unbounded, so a query like
        // "S99999999999999999999" would make int.Parse throw
        // OverflowException and 500 the whole request. Unparseable
        // numbers just don't set season/episode (the matched text still
        // gets stripped, same as any recognized-but-useless token).
        static int? ParseCapture(Match m, int group) =>
            int.TryParse(m.Groups[group].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? n
                : null;

        var patterns = new (string Pattern, Action<Match> Apply)[]
        {
            // SxxEyy: assign both
            (@"\bS(\d+)E(\d+)\b", m =>
            {
                season ??= ParseCapture(m, 1);
                episode ??= ParseCapture(m, 2);
            }),
            // 1x05: alt season×episode
            (@"\b(\d+)x(\d+)\b", m =>
            {
                season ??= ParseCapture(m, 1);
                episode ??= ParseCapture(m, 2);
            }),
            // Season N (with or without space)
            (@"\bSeason\s*(\d+)\b", m =>
            {
                season ??= ParseCapture(m, 1);
            }),
            // Episode N
            (@"\bEpisode\s*(\d+)\b", m =>
            {
                episode ??= ParseCapture(m, 1);
            }),
            // Bare S<n>
            (@"\bS(\d+)\b", m =>
            {
                season ??= ParseCapture(m, 1);
            }),
            // Bare E<n>
            (@"\bE(\d+)\b", m =>
            {
                episode ??= ParseCapture(m, 1);
            }),
        };

        foreach (var (pattern, apply) in patterns)
        {
            var m = Regex.Match(s, pattern, opts);
            if (!m.Success) continue;
            apply(m);
            s = s.Remove(m.Index, m.Length);
        }

        // Collapse whitespace runs left behind by token removal.
        s = Regex.Replace(s, @"\s+", " ").Trim();
        var tokens = string.IsNullOrEmpty(s)
            ? new List<string>()
            : s.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        return (tokens, season, episode);
    }

    private static readonly BaseItemKind[] PlayableVideoKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Episode,
        BaseItemKind.MusicVideo,
        BaseItemKind.Video,
    ];

    private ItemRow MakeRow(BaseItem item, IReadOnlyDictionary<Guid, long> sizeByItem)
    {
        var cached = _cache.IsCached(item.Id);
        string? series = null;
        int? season = null, ep = null;
        if (item is Episode episode)
        {
            series = episode.SeriesName;
            season = episode.ParentIndexNumber;
            ep = episode.IndexNumber;
        }
        long? size = sizeByItem.TryGetValue(item.Id, out var s) ? s : null;
        return new ItemRow(
            item.Id,
            item.Name ?? "(untitled)",
            item.GetType().Name,
            series,
            season,
            ep,
            item.RunTimeTicks,
            cached,
            size);
    }

    public sealed record ProgressResponse(int InflightCount, DateTime ServerUtc, IReadOnlyList<InflightState> Inflight);
    public sealed record StatusResponse(
        int CachedItems, long CachedBytes,
        int OrphanedItems, long OrphanedBytes,
        IReadOnlyList<LibraryStatus> Libraries, int CpuCores);
    public sealed record LibraryStatus(Guid Id, string Name, int TotalItems, int CachedItems);
    public sealed record ItemsResponse(int Total, int Offset, int Limit, IReadOnlyList<ItemRow> Items);
    public sealed record ItemRow(
        Guid Id, string Name, string Type, string? SeriesName,
        int? SeasonNumber, int? EpisodeNumber, long? RunTimeTicks,
        bool Cached, long? CacheSizeBytes);
    public sealed record ItemIdsRequest(List<Guid> ItemIds, bool Force = false);
    public sealed record LibraryRequest(Guid LibraryId);
    // Mirror of the /Items query params — used by GenerateMatching / EvictMatching
    // so the dashboard can act on every item matching a search/filter without
    // having to load every page client-side first.
    public sealed record FilterRequest(string? Search, Guid? LibraryId, string? Cached);
    public sealed record MutationResponse(int Queued, int Skipped);
    // Cancel uses a dedicated response so the field name reflects the
    // semantic action (Canceled, not Queued). UI reads resp.Canceled.
    public sealed record CancelResponse(int Canceled, int Skipped);
}
