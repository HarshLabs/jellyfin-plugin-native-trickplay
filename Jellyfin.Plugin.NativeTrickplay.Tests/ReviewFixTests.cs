#if !BASELINE
using System.Text;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using Jellyfin.Plugin.NativeTrickplay.Tasks;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.NativeTrickplay.Tests;

/// <summary>
/// Defects found by the independent review of a023141. Written against that
/// commit's API, so each can be run there (where it fails) and here.
/// </summary>
[Collection("plugin")]
public sealed class ReviewFixTests : IDisposable
{
    private TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private Task Prune() =>
        new PruneTrickplayCacheTask(_env.Cache, _env.Library, NullLogger<PruneTrickplayCacheTask>.Instance)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

    // ---- a stand-in for Jellyfin's master.m3u8 action ----

    private sealed class FakeMaster : IActionInvokerFactory, IActionDescriptorCollectionProvider, IActionInvoker
    {
        public List<string> Calls { get; } = [];
        private ActionContext? _context;
        public ActionDescriptorCollection ActionDescriptors { get; } = new(
            [new ControllerActionDescriptor { ControllerName = "DynamicHls", ActionName = "GetMasterHlsVideoPlaylist" }], 1);
        public IActionInvoker CreateInvoker(ActionContext actionContext) { _context = actionContext; return this; }
        public async Task InvokeAsync()
        {
            Calls.Add("master");
            // Like Jellyfin's action, which requires this parameter.
            if (!_context!.HttpContext.Request.Query.ContainsKey("MediaSourceId"))
            {
                _context.HttpContext.Response.StatusCode = 400;
                return;
            }
            await _context!.HttpContext.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(
                "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=5000000,VIDEO-RANGE=SDR,CODECS=\"avc1.640028,ac-3\",RESOLUTION=1920x1080,FRAME-RATE=24\nmain.m3u8?x=1\n"));
        }
    }

    /// <summary>Sends a main.m3u8 request for the item through the filter and returns the body the client gets.</summary>
    private async Task<(string Body, FakeMaster Jellyfin)> MainPlaylist(BaseItem item, string query)
    {
        var jellyfin = new FakeMaster();
        var services = new ServiceCollection()
            .AddSingleton<IActionInvokerFactory>(jellyfin)
            .AddSingleton<IActionDescriptorCollectionProvider>(jellyfin)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = "GET";
        http.Request.Path = $"/Videos/{item.Id:N}/main.m3u8";
        http.Request.QueryString = new QueryString(query);
        var output = new MemoryStream();
        http.Response.Body = output;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var injector = new MasterPlaylistInjector(_env.Library, _env.Cache, NullLogger<MasterPlaylistInjector>.Instance);

        await injector.OnResultExecutionAsync(new ResultExecutingContext(action, [], new EmptyResult(), new object()), async () =>
        {
            jellyfin.Calls.Add("main");
            await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:6.0,\nhls1/main/0.mp4\n#EXT-X-ENDLIST\n"));
            return new ResultExecutedContext(action, [], new EmptyResult(), new object());
        });
        return (Encoding.UTF8.GetString(output.ToArray()), jellyfin);
    }

    // ---- 1: the plugin's own lookups fail open ----

    [Fact]
    public async Task A_library_failure_leaves_jellyfins_playlist_untouched()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);
        _env.LibraryFails = true;

        var (body, _) = await MainPlaylist(movie, $"?MediaSourceId={movie.Id:N}&PlaySessionId=s1");

        Assert.Contains("hls1/main/0.mp4", body);
    }

    // ---- 2: several versions and no MediaSourceId ----

    [Fact]
    public async Task A_cached_single_version_film_is_wrapped_with_jellyfins_declaration()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);

        var (body, _) = await MainPlaylist(movie, $"?MediaSourceId={movie.Id:N}&PlaySessionId=s1");

        Assert.Contains("CODECS=\"avc1.640028,ac-3\"", body);
        Assert.Contains("#EXT-X-I-FRAME-STREAM-INF", body);
    }

    [Fact]
    public async Task A_film_with_several_versions_is_not_wrapped_when_the_request_names_none()
    {
        var primary = _env.AddMovie("primary.mkv");
        var version = _env.AddMovie("version.mkv");
        primary.LinkedAlternateVersions = [new LinkedChild { ItemId = version.Id }];
        _env.AddReleasedEntry(primary);

        var (body, _) = await MainPlaylist(primary, "?PlaySessionId=s1");

        Assert.DoesNotContain("#EXT-X-STREAM-INF", body);
        Assert.Contains("hls1/main/0.mp4", body);
    }

    [Fact]
    public async Task A_single_version_film_is_wrapped_even_when_the_request_names_no_source()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);

        var (body, _) = await MainPlaylist(movie, "?PlaySessionId=s1");

        Assert.Contains("#EXT-X-I-FRAME-STREAM-INF", body);
    }

    // ---- size cap and protected entries ----

    private string AddEntryOfSize(BaseItem item, long megabytes)
    {
        var dir = _env.AddReleasedEntry(item);
        using var pad = new FileStream(Path.Combine(dir, "pad.bin"), FileMode.Create);
        pad.SetLength(megabytes * 1024 * 1024); // sparse: counts as size, uses no disk
        return dir;
    }

    private Task PreGenerate() =>
        new PreGenerateIframeAssetsTask(_env.Library, _env.Cache, NullLogger<PreGenerateIframeAssetsTask>.Instance)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

    [Fact]
    public async Task Over_the_cap_orphans_go_first_and_healthy_entries_stay()
    {
        // Cap 1 GB; orphans 950 MB (inside their 7 days), healthy 300 MB.
        _env.Config.MaxCacheGigabytes = 1;
        var healthy = _env.AddMovie();
        var healthyDir = AddEntryOfSize(healthy, 300);
        var older = _env.AddMovie();
        var olderDir = AddEntryOfSize(older, 500);
        var newer = _env.AddMovie();
        var newerDir = AddEntryOfSize(newer, 450);
        File.WriteAllText(Path.Combine(olderDir, ".orphan-since"), DateTime.UtcNow.AddDays(-3).Ticks.ToString());
        File.WriteAllText(Path.Combine(newerDir, ".orphan-since"), DateTime.UtcNow.AddDays(-1).Ticks.ToString());
        _env.Items.Remove(older.Id);
        _env.Items.Remove(newer.Id);

        await Prune();

        Assert.True(Directory.Exists(healthyDir), "a healthy entry was evicted while orphans were still there");
        Assert.False(Directory.Exists(olderDir), "the longest-orphaned entry should have made the room");
        Assert.True(Directory.Exists(newerDir));
        Assert.True(_env.Cache.EnumerateCache().Sum(e => e.SizeBytes) <= 1024L * 1024 * 1024, "the cache is still over its cap");

        // Stable: a second night evicts nothing and pre-generate has nothing to rebuild.
        await Prune();
        await PreGenerate();
        Assert.True(Directory.Exists(healthyDir));
        Assert.True(Directory.Exists(newerDir));
        Assert.Empty(_env.FfmpegCalls());
    }

    [Fact]
    public async Task A_mass_change_with_a_full_cap_deletes_nothing()
    {
        _env.Config.MaxCacheGigabytes = 1;
        var changed = Enumerable.Range(0, 15).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in changed)
        {
            AddEntryOfSize(m, 100); // 1.5 GB in all
            File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow.AddHours(1));
        }
        var healthy = _env.AddMovie();
        var healthyDir = AddEntryOfSize(healthy, 300);

        await Prune();

        Assert.All(changed, m => Assert.True(Directory.Exists(_env.EntryDir(m.Id))));
        Assert.True(Directory.Exists(healthyDir));
    }

    [Fact]
    public async Task Orphans_lose_their_grace_longest_orphaned_first_when_they_alone_exceed_the_cap()
    {
        _env.Config.MaxCacheGigabytes = 1;
        var older = _env.AddMovie();
        var olderDir = AddEntryOfSize(older, 600);
        var newer = _env.AddMovie();
        var newerDir = AddEntryOfSize(newer, 600);
        File.WriteAllText(Path.Combine(olderDir, ".orphan-since"), DateTime.UtcNow.AddDays(-3).Ticks.ToString());
        File.WriteAllText(Path.Combine(newerDir, ".orphan-since"), DateTime.UtcNow.AddDays(-1).Ticks.ToString());
        _env.Items.Remove(older.Id);
        _env.Items.Remove(newer.Id);

        await Prune();

        Assert.False(Directory.Exists(olderDir));
        Assert.True(Directory.Exists(newerDir));
    }

    [Fact]
    public void A_set_aside_file_that_cannot_be_put_back_is_kept()
    {
        var dir = Path.Combine(_env.Root, "restore");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".source-mtime.bak"), "previous stamp");
        var backup = Path.Combine(dir, "iframe.m4s.bak");
        File.WriteAllText(backup, "previous segment");
        File.WriteAllText(Path.Combine(dir, "iframe.m3u8"), "previous playlist, never set aside");
        var blocked = Path.Combine(dir, "iframe.m4s");
        Directory.CreateDirectory(blocked); // the original name cannot be written

        Assert.False(IframeAssetCache.RestoreSetAside(dir));
        Assert.Equal("previous segment", File.ReadAllText(backup));
        Assert.False(File.Exists(Path.Combine(dir, ".source-mtime")), "the stamp must come back last");

        Directory.Delete(blocked);
        Assert.True(IframeAssetCache.RestoreSetAside(dir));
        Assert.Equal("previous segment", File.ReadAllText(blocked));
        Assert.Equal("previous stamp", File.ReadAllText(Path.Combine(dir, ".source-mtime")));
        Assert.Equal("previous playlist, never set aside", File.ReadAllText(Path.Combine(dir, "iframe.m3u8")));
        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
    }

    [Fact]
    public void A_finished_publish_is_never_rolled_back_by_set_aside_files_it_could_not_delete()
    {
        // The new stamp is in place; the set-aside copies of the entry before it are still there.
        var dir = Path.Combine(_env.Root, "finished");
        Directory.CreateDirectory(dir);
        foreach (var name in new[] { ".source-mtime", "iframe.m4s", "iframe.m3u8" })
        {
            File.WriteAllText(Path.Combine(dir, name), "new " + name);
            File.WriteAllText(Path.Combine(dir, name + ".bak"), "previous " + name);
        }

        Assert.True(IframeAssetCache.RestoreSetAside(dir));

        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
        foreach (var name in new[] { ".source-mtime", "iframe.m4s", "iframe.m3u8" })
        {
            Assert.Equal("new " + name, File.ReadAllText(Path.Combine(dir, name)));
        }
    }

    // A regenerate whose publish fails AND whose put-back fails: the segment
    // cannot be moved back for as long as the returned action is not run.
    private async Task<(string Dir, byte[] Previous, Action DiskWorksAgain)> RegenerateThatCannotBePutBack(BaseItem movie)
    {
        var dir = _env.AddReleasedEntry(movie);
        // Extra bytes at the end keep the previous entry valid and make its
        // segment different from the one a new encode writes.
        File.AppendAllText(Path.Combine(dir, "iframe.m4s"), "previous generation");
        Assert.True(_env.Cache.IsCached(movie.Id));
        var playlist = Previous(dir);
        // The sidecar cannot be written: publishing fails after the new segment and playlist are in place.
        File.Delete(Path.Combine(dir, ".source-path"));
        Directory.CreateDirectory(Path.Combine(dir, ".source-path"));
        var normal = IframeAssetCache.MoveOver;
        var stuck = Path.Combine(dir, "iframe.m4s.bak");
        IframeAssetCache.MoveOver = (from, to) =>
        {
            if (from == stuck) throw new IOException("the file is in use");
            normal(from, to);
        };

        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true));

        Assert.True(File.Exists(stuck));
        Assert.False(_env.Cache.IsCached(movie.Id));
        // The put-back was tried: the playlist, which could be moved, is back; the new segment is still in place.
        Assert.False(File.Exists(Path.Combine(dir, "iframe.m3u8.bak")));
        Assert.EndsWith("previous generation", File.ReadAllText(stuck));
        Assert.False(File.ReadAllText(Path.Combine(dir, "iframe.m4s")).EndsWith("previous generation", StringComparison.Ordinal));
        return (dir, playlist, () => IframeAssetCache.MoveOver = normal);
    }

    private static byte[] Previous(string dir) =>
        [.. File.ReadAllBytes(Path.Combine(dir, "iframe.m3u8")), .. File.ReadAllBytes(Path.Combine(dir, "iframe.m4s")), .. File.ReadAllBytes(Path.Combine(dir, ".source-mtime"))];

    [Fact]
    public async Task Thumbnails_that_could_not_be_put_back_survive_the_nightly_cleanup_and_return_without_an_encode()
    {
        var movie = _env.AddMovie();
        var (dir, previous, diskWorksAgain) = await RegenerateThatCannotBePutBack(movie);
        try
        {
            await Prune();
            Assert.True(File.Exists(Path.Combine(dir, "iframe.m4s.bak")), "the nightly cleanup deleted the set-aside thumbnails");
            Assert.False(_env.Cache.TryEvictStale(movie.Id));

            // Nothing is encoded over them either, not even by Generate on the plugin page.
            await Assert.ThrowsAsync<IOException>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: false));
            Assert.Single(_env.FfmpegCalls());
            Assert.True(File.Exists(Path.Combine(dir, "iframe.m4s.bak")));
        }
        finally
        {
            diskWorksAgain();
        }

        await Prune();

        Assert.True(_env.Cache.IsCached(movie.Id), "the previous thumbnails did not come back");
        Assert.Equal(previous, Previous(dir));
        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
        Assert.Single(_env.FfmpegCalls()); // the failed regenerate; nothing since
    }

    [Fact]
    public async Task Thumbnails_that_could_not_be_put_back_return_when_an_admin_clicks_Generate()
    {
        var movie = _env.AddMovie();
        var (dir, previous, diskWorksAgain) = await RegenerateThatCannotBePutBack(movie);
        diskWorksAgain();

        await _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: false);

        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.Equal(previous, Previous(dir));
        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
        Assert.Single(_env.FfmpegCalls());
    }

    [Fact]
    public async Task A_folder_that_waits_to_be_put_back_counts_toward_the_mass_change_stop()
    {
        // Exactly as many sources look replaced as the stop still lets through...
        var changed = Enumerable.Range(0, PruneTrickplayCacheTask.MassChangeFloor).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in changed)
        {
            _env.AddReleasedEntry(m);
            File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow.AddHours(1));
        }
        // ...and one more entry is not usable either: all three of its files are set aside and cannot be put back.
        var waiting = _env.AddReleasedEntry(_env.AddMovie());
        foreach (var name in new[] { ".source-mtime", "iframe.m4s", "iframe.m3u8" })
        {
            File.Move(Path.Combine(waiting, name), Path.Combine(waiting, name + ".bak"));
        }
        var normal = IframeAssetCache.MoveOver;
        IframeAssetCache.MoveOver = (from, to) =>
        {
            if (from.StartsWith(waiting, StringComparison.Ordinal)) throw new IOException("the file is in use");
            normal(from, to);
        };
        try
        {
            await Prune();
        }
        finally
        {
            IframeAssetCache.MoveOver = normal;
        }

        Assert.All(changed, m => Assert.True(Directory.Exists(_env.EntryDir(m.Id)), "the stop did not count the waiting folder, and the others were deleted"));
        Assert.Equal(3, Directory.GetFiles(waiting, "*.bak").Length);
    }

    [Fact]
    public async Task A_leftover_of_a_finished_publish_is_never_taken_for_the_previous_entry()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var current = File.ReadAllBytes(Path.Combine(dir, "iframe.m3u8"));
        // A ".bak" an earlier, finished publish could not delete, and still cannot.
        var leftover = Path.Combine(dir, "iframe.m3u8.bak");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "x"), "an older playlist");

        // No new set-aside starts beside it, so the two can never be mixed up.
        await Assert.ThrowsAsync<IOException>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true));
        await Prune();

        Assert.Empty(_env.FfmpegCalls());
        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.Equal(current, File.ReadAllBytes(Path.Combine(dir, "iframe.m3u8")));
    }

    [Fact]
    public async Task Set_aside_thumbnails_of_a_film_that_left_the_library_are_removed_with_its_entry()
    {
        var movie = _env.AddMovie();
        var (dir, _, diskWorksAgain) = await RegenerateThatCannotBePutBack(movie);
        try
        {
            Assert.Contains(_env.Cache.EnumerateCache(), e => e.ItemId == movie.Id && e.SizeBytes >= new FileInfo(Path.Combine(dir, "iframe.m4s.bak")).Length);
            File.WriteAllText(Path.Combine(dir, ".orphan-since"), DateTime.UtcNow.AddDays(-8).Ticks.ToString());
            _env.Items.Remove(movie.Id);

            await Prune();

            Assert.False(Directory.Exists(dir), "set-aside files of a removed film were left behind");
        }
        finally
        {
            diskWorksAgain();
        }
    }

    [Fact]
    public async Task A_regenerate_that_succeeds_leaves_nothing_set_aside()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);

        await _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true);

        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
    }

    // ---- 3: never beside the real action; never for live streams ----

    [Fact]
    public async Task Jellyfins_master_action_runs_only_after_the_real_one_has_finished()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);

        var (_, jellyfin) = await MainPlaylist(movie, $"?MediaSourceId={movie.Id:N}&PlaySessionId=s1");

        Assert.Equal(["main", "master"], jellyfin.Calls);
        Assert.False(typeof(IAsyncActionFilter).IsAssignableFrom(typeof(MasterPlaylistInjector)),
            "an action filter would start work before Jellyfin's own action");
    }

    [Fact]
    public async Task A_live_stream_request_is_not_wrapped()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);

        var (body, jellyfin) = await MainPlaylist(movie, $"?MediaSourceId={movie.Id:N}&LiveStreamId=abc&PlaySessionId=s1");

        Assert.DoesNotContain("#EXT-X-STREAM-INF", body);
        Assert.DoesNotContain("master", jellyfin.Calls);
    }

    // ---- 4: prune ----

    [Fact]
    public async Task An_entry_that_cannot_be_read_is_never_deleted()
    {
        if (OperatingSystem.IsWindows()) return;
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var playlist = Path.Combine(dir, "iframe.m3u8");
        File.SetUnixFileMode(playlist, UnixFileMode.None);
        try
        {
            Assert.False(_env.Cache.IsCached(movie.Id));
            await Prune();
            Assert.True(Directory.Exists(dir), "an unreadable entry was deleted");
        }
        finally
        {
            File.SetUnixFileMode(playlist, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Assert.True(_env.Cache.IsCached(movie.Id));
    }

    [Fact]
    public async Task Entries_kept_by_the_mass_change_stop_survive_the_age_phase()
    {
        var changed = Enumerable.Range(0, 15).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in changed)
        {
            var dir = _env.AddReleasedEntry(m);
            File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow.AddHours(1));
            var marker = Path.Combine(dir, ".last-served");
            File.WriteAllBytes(marker, []);
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-200)); // long unused as well
        }

        await Prune();

        Assert.All(changed, m => Assert.True(Directory.Exists(_env.EntryDir(m.Id))));
    }

    [Fact]
    public async Task An_orphan_inside_its_grace_period_survives_the_age_phase()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var marker = Path.Combine(dir, ".last-served");
        File.WriteAllBytes(marker, []);
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-200));
        _env.Items.Remove(movie.Id);

        await Prune();

        Assert.True(Directory.Exists(dir), "an orphan was deleted on its first day");
    }

    // ---- 5: Jellyfin's own 30-day cache cleanup ----

    [Fact]
    public async Task Files_in_jellyfins_cache_folder_never_get_old_enough_for_its_cleanup()
    {
        _env.Dispose();
        _env = new TestEnv(c => c.CacheDirectory = string.Empty); // the default: inside Jellyfin's cache folder
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var old = DateTime.UtcNow.AddDays(-29);
        var marker = Path.Combine(dir, ".last-served");
        File.WriteAllBytes(marker, []);
        foreach (var f in Directory.GetFiles(dir)) File.SetLastWriteTimeUtc(f, old);

        await Prune();

        // What DeleteCacheFileTask looks at: nothing is near its 30-day limit ...
        Assert.All(Directory.GetFiles(dir), f => Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(f) < TimeSpan.FromDays(1), Path.GetFileName(f)));
        // ... the entry is still the same valid entry, and "last served 29 days ago" is still known.
        Assert.True(_env.Cache.IsCached(movie.Id));
        var lastServed = _env.Cache.EnumerateCache().Single().LastAccessUtc;
        Assert.InRange((DateTime.UtcNow - lastServed).TotalDays, 28.9, 29.1);
    }

    // ---- 6: a regenerate that fails while publishing ----

    [Fact]
    public async Task A_regenerate_that_fails_while_publishing_leaves_the_previous_entry_valid()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var before = File.ReadAllBytes(Path.Combine(dir, "iframe.m3u8"));
        // The sidecar cannot be written: publishing fails after the new segment and playlist are in place.
        File.Delete(Path.Combine(dir, ".source-path"));
        Directory.CreateDirectory(Path.Combine(dir, ".source-path"));

        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true));

        Assert.True(_env.Cache.IsCached(movie.Id), "the previous thumbnails were lost");
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir, "iframe.m3u8")));
    }

    // ---- 7: watchdog ----

    [Fact]
    public async Task An_encode_that_keeps_reporting_the_same_position_is_stopped()
    {
        var previous = IframeAssetCache.StallTimeout;
        IframeAssetCache.StallTimeout = TimeSpan.FromMilliseconds(500);
        try
        {
            var stuck = _env.AddMovie("stuck.mkv");
            var error = await Assert.ThrowsAsync<TimeoutException>(() => _env.Cache.GetOrCreateAsync(stuck.Id).WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains("no progress", error.Message); // the watchdog's verdict, not this test's own 15 s limit
        }
        finally
        {
            IframeAssetCache.StallTimeout = previous;
        }
    }
}
#endif
