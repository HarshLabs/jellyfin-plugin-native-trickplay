#if !BASELINE
using Jellyfin.Plugin.NativeTrickplay.Hls;
using Jellyfin.Plugin.NativeTrickplay.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.NativeTrickplay.Tests;

/// <summary>Behaviour that only exists since 1.1.56.0.</summary>
[Collection("plugin")]
public sealed class NewBehaviourTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private Task Prune() =>
        new PruneTrickplayCacheTask(_env.Cache, _env.Library, NullLogger<PruneTrickplayCacheTask>.Instance)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

    private Task PreGenerate() =>
        new PreGenerateIframeAssetsTask(_env.Library, _env.Cache, NullLogger<PreGenerateIframeAssetsTask>.Instance)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

    // ---- upgrade from 1.1.55.0 ----

    [Fact]
    public async Task An_entry_made_by_the_previous_release_stays_valid_and_is_not_pruned()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var old = DateTime.UtcNow.AddDays(-400);
        foreach (var f in Directory.GetFiles(dir))
        {
            File.SetLastWriteTimeUtc(f, old);
            File.SetLastAccessTimeUtc(f, old);
        }

        Assert.Equal(CacheState.Valid, _env.Cache.GetCacheState(movie.Id));
        await Prune();

        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.True(File.Exists(Path.Combine(dir, ".last-served")), "the entry should now carry its own last-served time");
        Assert.Empty(_env.FfmpegCalls());
    }

    // ---- B1 ----

    [Fact]
    public async Task An_unreachable_source_is_neither_encoded_nor_remembered_as_a_failure()
    {
        var movie = _env.AddMovie();
        File.Delete(movie.Path);

        await Assert.ThrowsAsync<SourceUnreachableException>(() => _env.Cache.GetOrCreateAsync(movie.Id));

        Assert.Empty(_env.FfmpegCalls());
        Assert.Null(_env.Cache.RetryAfter(movie.Id));
    }

    [Fact]
    public async Task A_replaced_source_file_is_reported_and_evicted()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        File.SetLastWriteTimeUtc(movie.Path, DateTime.UtcNow.AddHours(1));

        Assert.Equal(CacheState.SourceChanged, _env.Cache.GetCacheState(movie.Id));
        await Prune();

        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Many_sources_changing_at_once_are_kept_but_an_encoder_change_still_clears_everything()
    {
        var changed = Enumerable.Range(0, PruneTrickplayCacheTask.MassChangeFloor + 5).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in changed)
        {
            _env.AddReleasedEntry(m);
            File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow.AddHours(1));
        }

        await Prune();
        Assert.All(changed, m => Assert.True(Directory.Exists(_env.EntryDir(m.Id))));

        foreach (var m in changed)
        {
            File.WriteAllText(Path.Combine(_env.EntryDir(m.Id), ".source-mtime"), $"{File.GetLastWriteTimeUtc(m.Path).Ticks}:h264-v5");
        }
        Assert.Equal(CacheState.EncoderChanged, _env.Cache.GetCacheState(changed[0].Id));
        await Prune();
        Assert.All(changed, m => Assert.False(Directory.Exists(_env.EntryDir(m.Id))));
    }

    [Fact]
    public async Task A_mass_change_is_neither_deleted_nor_re_encoded_by_the_nightly_tasks()
    {
        var changed = Enumerable.Range(0, PruneTrickplayCacheTask.MassChangeFloor + 5).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in changed)
        {
            _env.AddReleasedEntry(m);
            File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow.AddHours(1));
        }

        await Prune();
        await PreGenerate();

        Assert.All(changed, m => Assert.True(Directory.Exists(_env.EntryDir(m.Id))));
        Assert.Empty(_env.FfmpegCalls());

        // The storage goes back to normal: everything is valid again, untouched.
        foreach (var m in changed) File.SetLastWriteTimeUtc(m.Path, new DateTime(long.Parse(File.ReadAllText(Path.Combine(_env.EntryDir(m.Id), ".source-mtime")).Split(':')[0]), DateTimeKind.Utc));
        Assert.All(changed, m => Assert.True(_env.Cache.IsCached(m.Id)));
    }

    [Fact]
    public async Task A_few_replaced_or_damaged_entries_are_rebuilt_by_pre_generate()
    {
        var healthy = Enumerable.Range(0, 6).Select(_ => _env.AddMovie()).ToList();
        foreach (var m in healthy) _env.AddReleasedEntry(m);
        var replaced = _env.AddMovie();
        _env.AddReleasedEntry(replaced);
        File.SetLastWriteTimeUtc(replaced.Path, DateTime.UtcNow.AddHours(1));
        var damaged = _env.AddMovie();
        File.WriteAllText(Path.Combine(_env.AddReleasedEntry(damaged), "iframe.m3u8"), "#EXTM3U\n");

        await PreGenerate();

        Assert.Equal(2, _env.FfmpegCalls().Length);
        Assert.True(_env.Cache.IsCached(replaced.Id));
        Assert.True(_env.Cache.IsCached(damaged.Id));
    }

    [Fact]
    public void A_media_source_id_of_another_item_is_not_accepted_as_a_version()
    {
        var movie = _env.AddMovie();
        var other = _env.AddMovie("other.mkv");

        Assert.Equal(movie.Id, _env.Cache.ResolvePlayedItem(movie.Id, other.Id.ToString("N"))!.Id);
        Assert.Equal(movie.Id, _env.Cache.ResolvePlayedItem(movie.Id, "not-a-guid")!.Id);
        Assert.Equal(movie.Id, _env.Cache.ResolvePlayedItem(movie.Id, null)!.Id);
    }

    [Fact]
    public async Task An_orphaned_entry_is_kept_for_the_grace_period_then_removed()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        _env.Items.Remove(movie.Id); // Jellyfin dropped the item

        await Prune();
        Assert.True(Directory.Exists(dir), "an orphan must not be deleted the first night");

        _env.Items[movie.Id] = movie; // the item came back with the same id
        await Prune();
        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.False(File.Exists(Path.Combine(dir, ".orphan-since")));

        _env.Items.Remove(movie.Id);
        await Prune();
        File.WriteAllText(Path.Combine(dir, ".orphan-since"), DateTime.UtcNow.AddDays(-PruneTrickplayCacheTask.OrphanGraceDays - 1).Ticks.ToString());
        await Prune();
        Assert.False(Directory.Exists(dir));
    }

    // ---- B2 ----

    [Fact]
    public void Serving_an_entry_records_it_as_used()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var marker = Path.Combine(dir, ".last-served");
        File.WriteAllBytes(marker, []);
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-50));

        _env.Cache.MarkServed(movie.Id);

        Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromMinutes(1));
    }

    // ---- B5 ----

    [Fact]
    public async Task A_failure_is_forgotten_when_the_source_changes_or_an_admin_asks()
    {
        var movie = _env.AddMovie("fail.mkv");
        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id));
        await Assert.ThrowsAsync<EncodeBackoffException>(() => _env.Cache.GetOrCreateAsync(movie.Id));
        Assert.NotNull(_env.Cache.RetryAfter(movie.Id));

        // An explicit dashboard request ignores the back-off.
        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: false));
        Assert.Equal(2, _env.FfmpegCalls().Length);

        // A new file gets a fresh attempt.
        File.SetLastWriteTimeUtc(movie.Path, DateTime.UtcNow.AddHours(1));
        Assert.Null(_env.Cache.RetryAfter(movie.Id));
    }

    [Fact]
    public void Back_off_grows_with_repeated_failures_and_survives_a_restart()
    {
        var id = Guid.NewGuid();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new FailureStore();
        store.RecordFailure(_env.CacheDir, id, 7, "boom", now);
        Assert.Equal(now.AddDays(1), store.RetryAfter(_env.CacheDir, id, 7, now));
        store.RecordFailure(_env.CacheDir, id, 7, "boom", now);
        Assert.Equal(now.AddDays(3), store.RetryAfter(_env.CacheDir, id, 7, now));
        store.RecordFailure(_env.CacheDir, id, 7, "boom", now);
        store.RecordFailure(_env.CacheDir, id, 7, "boom", now);
        store.RecordFailure(_env.CacheDir, id, 7, "boom", now);

        var reloaded = new FailureStore();
        Assert.Equal(now.AddDays(30), reloaded.RetryAfter(_env.CacheDir, id, 7, now));
        Assert.Null(reloaded.RetryAfter(_env.CacheDir, id, 7, now.AddDays(31)));
        Assert.Null(reloaded.RetryAfter(_env.CacheDir, id, 8, now));
    }

    // ---- B6 ----

    [Fact]
    public async Task Regenerate_encodes_again_and_keeps_the_entry_valid()
    {
        var movie = _env.AddMovie();
        await _env.Cache.GetOrCreateAsync(movie.Id);
        await _env.Cache.GetOrCreateAsync(movie.Id); // already cached: no second encode
        Assert.Single(_env.FfmpegCalls());

        await _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true);

        Assert.Equal(2, _env.FfmpegCalls().Length);
        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.DoesNotContain(Directory.GetFiles(_env.EntryDir(movie.Id)), f => f.EndsWith(".tmp", StringComparison.Ordinal) || f.EndsWith(".queued", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_regenerate_leaves_the_previous_entry_serving()
    {
        var movie = _env.AddMovie("film-then-fail.mkv");
        _env.AddReleasedEntry(movie); // "fail" in the name makes the stand-in ffmpeg fail

        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id, isPriority: false, byAdmin: true, regenerate: true));

        Assert.True(_env.Cache.IsCached(movie.Id));
        Assert.NotNull(_env.Cache.TryGetCached(movie.Id));
    }

    // ---- B10 ----

    [Fact]
    public async Task An_encode_that_stops_advancing_is_stopped_and_frees_its_slot()
    {
        var previous = IframeAssetCache.StallTimeout;
        IframeAssetCache.StallTimeout = TimeSpan.FromMilliseconds(400);
        try
        {
            var stuck = _env.AddMovie("hang.mkv");
            var next = _env.AddMovie();

            var error = await Assert.ThrowsAsync<TimeoutException>(() => _env.Cache.GetOrCreateAsync(stuck.Id)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains("no progress", error.Message);

            await _env.Cache.GetOrCreateAsync(next.Id).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(_env.Cache.IsCached(next.Id));
        }
        finally
        {
            IframeAssetCache.StallTimeout = previous;
        }
    }

    // ---- B13 ----

    [Fact]
    public async Task Queued_work_runs_in_submission_order_and_playback_jumps_the_queue()
    {
        var first = _env.AddMovie("slow-first.mkv");
        var background = Enumerable.Range(0, 4).Select(i => _env.AddMovie($"bg{i}.mkv")).ToList();
        var playback = _env.AddMovie("playback.mkv");

        var tasks = new List<Task> { _env.Cache.GetOrCreateAsync(first.Id) };
        tasks.AddRange(background.Select(m => (Task)_env.Cache.GetOrCreateAsync(m.Id)));
        tasks.Add(_env.Cache.GetOrCreateAsync(playback.Id, isPriority: true));
        await Task.WhenAll(tasks);

        var order = _env.FfmpegCalls().Select(l => l.Split(' ')[1]).ToList();
        string Tag(MediaBrowser.Controller.Entities.BaseItem m) => "in=" + m.Path;
        Assert.Equal(Tag(first), order[0]);
        Assert.Equal(Tag(playback), order[1]);
        Assert.Equal(background.Select(Tag), order.Skip(2));
    }

    // ---- B14 / B9 ----

    [Fact]
    public void The_asset_is_measured_from_its_own_files()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);

        var info = _env.Cache.GetAssetInfo(movie.Id);

        Assert.NotNull(info);
        Assert.Equal((128, 72, 3), (info.Width, info.Height, info.Fragments));
        var largest = Mp4BoxScanner.Scan(Path.Combine(dir, "iframe.m4s")).Fragments.Max(f => f.Size);
        Assert.Equal(largest * 8 / 2, info.PeakBitsPerSecond);
    }

    [Theory]
    [InlineData("#EXT-X-BYTERANGE:100@900\niframe.m4s\n#EXT-X-ENDLIST\n", 1000, true)]
    [InlineData("#EXT-X-BYTERANGE:100@901\niframe.m4s\n#EXT-X-ENDLIST\n", 1000, false)]
    [InlineData("#EXT-X-BYTERANGE:100@900\niframe.m4s\n", 1000, false)]
    [InlineData("", 1000, false)]
    // Playlists written on a Windows server end their lines with CR LF.
    [InlineData("#EXT-X-BYTERANGE:100@900\r\niframe.m4s\r\n#EXT-X-ENDLIST\r\n", 1000, true)]
    [InlineData("#EXT-X-BYTERANGE:100@901\r\niframe.m4s\r\n#EXT-X-ENDLIST\r\n", 1000, false)]
    public void Playlist_tail_check(string tail, long segmentLength, bool expected) =>
        Assert.Equal(expected, AssetInspector.TailIsConsistent(tail, segmentLength));

    // ---- B18 / B19: reading Jellyfin's declaration ----

    [Fact]
    public void Jellyfins_first_variant_is_read_verbatim()
    {
        var master = "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",URI=\"x\"\n"
            + "#EXT-X-STREAM-INF:BANDWIDTH=4000000,AVERAGE-BANDWIDTH=3000000,VIDEO-RANGE=SDR,CODECS=\"hvc1.1.4.L120.B0,ac-3\",RESOLUTION=640x360,FRAME-RATE=23.976,SUBTITLES=\"subs\"\n"
            + "main.m3u8?a=1\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"avc1.640028,mp4a.40.2\"\nmain.m3u8?a=2\n";

        var d = PlaylistText.FirstStreamDeclaration(master);

        Assert.Equal(new StreamDeclaration("hvc1.1.4.L120.B0,ac-3", "640x360", "23.976", "SDR"), d);
        Assert.Null(PlaylistText.FirstStreamDeclaration("#EXTM3U\n#EXTINF:6,\nseg.mp4\n"));
        Assert.Null(PlaylistText.FirstStreamDeclaration("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nmain.m3u8\n"));
    }

    [Theory]
    [InlineData("hvc1.1.4.L186.B0,ec-3", true, "hvc1.1.4.L150.B0,ec-3")]
    [InlineData("hvc1.2.4.L153.B0,mp4a.40.2", true, "hvc1.2.4.L150.B0,mp4a.40.2")]
    [InlineData("hvc1.1.4.L150.B0,ec-3", false, "hvc1.1.4.L150.B0,ec-3")]
    [InlineData("avc1.640033,mp4a.40.2", false, "avc1.640033,mp4a.40.2")]
    public void Hevc_levels_above_5_0_get_a_5_0_twin(string codecs, bool expected, string lowered)
    {
        Assert.Equal(expected, PlaylistText.TryLowerHevcLevel(codecs, 150, out var result, out _));
        Assert.Equal(lowered, result);
    }

    // ---- H.264 High 10: the profile Jellyfin's playlist cannot name ----

    private static MediaBrowser.Model.Entities.MediaStream Stream(string profile, int depth, double level = 40, int? bitrate = 5_000_000) =>
        new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Codec = "h264", Profile = profile, BitDepth = depth, Level = level, BitRate = bitrate, Width = 1920, Height = 1080 };

    private static Microsoft.AspNetCore.Http.IQueryCollection Query(string query) =>
        new Microsoft.AspNetCore.Http.QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query));

    [Theory]
    // A copied High 10 stream keeps the exact declaration 1.1.55 introduced.
    [InlineData("High 10", 10, "avc1.424028,ec-3", "videoCodec=hevc,h264&videoBitRate=250000000&allowVideoStreamCopy=true", "avc1.6E0028,ec-3")]
    [InlineData("High 4:2:2", 10, "avc1.424028,ec-3", "videoCodec=h264", "avc1.7A0028,ec-3")]
    // Jellyfin converts it (another codec, a named profile, or the request rules a copy out): Jellyfin's string stands.
    [InlineData("High 10", 10, "hvc1.1.4.L120.B0,ec-3", "videoCodec=hevc,h264", "hvc1.1.4.L120.B0,ec-3")]
    [InlineData("High 10", 10, "avc1.640029,ec-3", "videoCodec=h264&h264-profile=high", "avc1.640029,ec-3")]
    [InlineData("High 10", 10, "avc1.424028,ec-3", "videoCodec=h264&allowVideoStreamCopy=false", "avc1.424028,ec-3")]
    [InlineData("High 10", 10, "avc1.424028,ec-3", "videoCodec=h264&videoBitRate=4000000", "avc1.424028,ec-3")]
    [InlineData("High 10", 10, "avc1.424028,ec-3", "videoCodec=h264&MaxWidth=1280", "avc1.424028,ec-3")]
    [InlineData("High 10", 10, "avc1.424028,ec-3", "videoCodec=h264&h264-videobitdepth=8", "avc1.424028,ec-3")]
    // Not understood (the level is not the source's): no declaration at all.
    [InlineData("High 10", 10, "avc1.424029,ec-3", "videoCodec=h264", null)]
    // Profiles Jellyfin names are never touched.
    [InlineData("High", 8, "avc1.640028,ec-3", "videoCodec=h264", "avc1.640028,ec-3")]
    [InlineData("Constrained Baseline", 8, "avc1.424028,mp4a.40.2", "videoCodec=h264", "avc1.424028,mp4a.40.2")]
    public void High_10_is_declared_exactly_only_when_it_is_the_copied_source(string profile, int depth, string jellyfin, string query, string? expected) =>
        Assert.Equal(expected, H264Exotic.Refine(jellyfin, Stream(profile, depth), Query(query)));

    [Fact]
    public void An_unknown_source_bit_rate_with_a_bit_rate_limit_is_a_conversion() =>
        Assert.Equal("avc1.424028,fLaC", H264Exotic.Refine("avc1.424028,fLaC", Stream("High 10", 10, bitrate: null), Query("videoCodec=h264&videoBitRate=250000000")));

    // ---- B12 ----

    [Theory]
    [InlineData(321, 320)]
    [InlineData(0, 320)]
    [InlineData(5000, 2160)]
    [InlineData(480, 480)]
    public void Thumbnail_height_is_always_usable(int configured, int used) =>
        Assert.Equal(used, EncodeSettings.Height(new PluginConfiguration { IframeWidth = configured }));

    [Fact]
    public void Other_settings_fall_back_to_usable_values()
    {
        var cfg = new PluginConfiguration { IframeCrf = 99, IframeIntervalSeconds = double.NaN, IframePreset = "; rm -rf" };
        Assert.Equal((51, 1.0, "ultrafast"), (EncodeSettings.Crf(cfg), EncodeSettings.Interval(cfg), EncodeSettings.Preset(cfg)));
    }
}
#endif
