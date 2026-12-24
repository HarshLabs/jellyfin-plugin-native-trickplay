using System.Text;
using Jellyfin.Plugin.NativeTrickplay.Api;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using Jellyfin.Plugin.NativeTrickplay.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.NativeTrickplay.Tests;

/// <summary>
/// One test per defect, written against the API 1.1.55.0 already had, so the
/// same file can be compiled against that release (-p:Baseline=true), where
/// each of these fails.
/// </summary>
[Collection("plugin")]
public sealed class ReleasedApiTests : IDisposable
{
    private TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private Task Prune() =>
        new PruneTrickplayCacheTask(_env.Cache, _env.Library, NullLogger<PruneTrickplayCacheTask>.Instance)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

    private static void SetTimes(string path, DateTime? modified, DateTime accessed)
    {
        if (modified is DateTime m) File.SetLastWriteTimeUtc(path, m);
        File.SetLastAccessTimeUtc(path, accessed);
    }

    // B1
    [Fact]
    public async Task Prune_keeps_an_entry_whose_source_file_is_unreachable()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        Assert.True(_env.Cache.IsCached(movie.Id));

        var mtime = File.GetLastWriteTimeUtc(movie.Path);
        File.Delete(movie.Path); // the mount went away

        Assert.True(_env.Cache.IsCached(movie.Id));
        await Prune();
        Assert.True(Directory.Exists(dir), "the entry was evicted while its source was only unreachable");

        File.WriteAllText(movie.Path, "source"); // the mount is back
        File.SetLastWriteTimeUtc(movie.Path, mtime);
        Assert.True(_env.Cache.IsCached(movie.Id));
    }

    // B2, noatime mounts: the access time never moves, whatever is served.
    [Fact]
    public async Task Prune_keeps_an_entry_served_yesterday_when_access_times_never_move()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var old = DateTime.UtcNow.AddDays(-100);
        var marker = Path.Combine(dir, ".last-served");
        File.WriteAllBytes(marker, []);
        foreach (var f in Directory.GetFiles(dir)) SetTimes(f, null, old);
        SetTimes(marker, DateTime.UtcNow.AddDays(-1), old);

        await Prune();

        Assert.True(Directory.Exists(dir), "an entry served yesterday was evicted as unused for 90 days");
    }

    // B2, relatime mounts: the plugin's own reads keep the access time fresh.
    [Fact]
    public async Task Prune_evicts_an_entry_unused_for_100_days_although_its_files_were_read_today()
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        var marker = Path.Combine(dir, ".last-served");
        File.WriteAllBytes(marker, []);
        SetTimes(marker, DateTime.UtcNow.AddDays(-100), DateTime.UtcNow);
        foreach (var f in Directory.GetFiles(dir)) File.SetLastAccessTimeUtc(f, DateTime.UtcNow);

        await Prune();

        Assert.False(Directory.Exists(dir), "an entry nobody was served for 100 days survived the 90-day rule");
    }

    // B5
    [Fact]
    public async Task A_failed_encode_is_not_retried_straight_away()
    {
        var movie = _env.AddMovie("fail.mkv");

        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id));
        await Assert.ThrowsAnyAsync<Exception>(() => _env.Cache.GetOrCreateAsync(movie.Id));

        Assert.Single(_env.FfmpegCalls());
    }

    // B9
    [Theory]
    [InlineData("iframe.m3u8", 0)]
    [InlineData("iframe.m3u8", 120)]
    [InlineData("iframe.m4s", 2000)]
    public void A_truncated_entry_is_not_served_as_ready(string file, int length)
    {
        var movie = _env.AddMovie();
        var dir = _env.AddReleasedEntry(movie);
        using (var fs = new FileStream(Path.Combine(dir, file), FileMode.Open)) fs.SetLength(length);

        Assert.False(_env.Cache.IsCached(movie.Id));
        Assert.Null(_env.Cache.TryGetCached(movie.Id));
    }

    // B11
    [Fact]
    public async Task An_HDR_source_is_tone_mapped_without_waiting_for_a_probe()
    {
        var movie = _env.AddMovie("hdr.mkv", colorTransfer: "smpte2084");

        await _env.Cache.GetOrCreateAsync(movie.Id);

        Assert.Contains("tonemap", Assert.Single(_env.FfmpegCalls()));
    }

    // B12
    [Fact]
    public async Task An_odd_thumbnail_height_does_not_fail_every_encode()
    {
        _env.Config.IframeWidth = 321;
        var movie = _env.AddMovie();

        await _env.Cache.GetOrCreateAsync(movie.Id);

        Assert.True(_env.Cache.IsCached(movie.Id));
    }

    // B20
    [Fact]
    public async Task A_server_stop_keeps_the_partial_encode_for_resume()
    {
        var movie = _env.AddMovie("hang.mkv");
        var tmp = Path.Combine(_env.EntryDir(movie.Id), "iframe.m4s.tmp");

        var encode = _env.Cache.GetOrCreateAsync(movie.Id);
        for (int i = 0; i < 200 && !File.Exists(tmp); i++) await Task.Delay(100);
        Assert.True(File.Exists(tmp), "the encode never started");

        _env.Lifetime.StopApplication();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encode);

        Assert.True(File.Exists(tmp), "the partial file was deleted, so nothing is resumed after the restart");
    }

    // B7
    [Fact]
    public async Task Lowering_concurrent_encodes_takes_effect_while_a_queue_exists()
    {
        _env.Dispose();
        _env = new TestEnv(c => c.MaxConcurrentGenerations = 3);
        var encodes = Enumerable.Range(0, 9).Select(_ => _env.Cache.GetOrCreateAsync(_env.AddMovie("slow.mkv").Id)).ToArray();
        for (int i = 0; i < 200 && _env.FfmpegCalls().Length < 3; i++) await Task.Delay(50);

        _env.Config.MaxConcurrentGenerations = 1;
        _env.Plugin.UpdateConfiguration(_env.Config);
        await Task.WhenAll(encodes);

        var concurrencyAfterShrink = _env.FfmpegCalls().Skip(3)
            .Select(l => int.Parse(l[(l.LastIndexOf('=') + 1)..])).Max();
        Assert.Equal(1, concurrencyAfterShrink);
    }

    // B4
    [Fact]
    public void An_alternate_version_is_served_its_own_thumbnails()
    {
        var primary = _env.AddMovie("primary.mkv");
        var version = _env.AddMovie("version.mkv");
        primary.LinkedAlternateVersions = [new MediaBrowser.Controller.Entities.LinkedChild { ItemId = version.Id }];
        _env.AddReleasedEntry(primary);
        var versionDir = _env.AddReleasedEntry(version);
        File.AppendAllText(Path.Combine(versionDir, "iframe.m3u8"), "#THIS-IS-THE-VERSION\n#EXT-X-ENDLIST\n");

        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString($"?MediaSourceId={version.Id:N}&ApiKey=k");
        var controller = new IframeHlsController(
            _env.Cache, _env.Library, Fake<IUserManager>.Create(), NullLogger<IframeHlsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var playlist = Assert.IsType<ContentResult>(controller.GetPlaylist(primary.Id)).Content;

        Assert.Contains("#THIS-IS-THE-VERSION", playlist);
    }

    // B3
    [Fact]
    public async Task The_iframe_uri_includes_the_servers_base_url()
    {
        var movie = _env.AddMovie();
        _env.AddReleasedEntry(movie);
        var http = new DefaultHttpContext();
        http.Request.PathBase = "/jf";
        http.Request.Path = $"/Videos/{movie.Id:N}/master.m3u8";
        http.Request.QueryString = new QueryString($"?MediaSourceId={movie.Id:N}&PlaySessionId=s1");
        var output = new MemoryStream();
        http.Response.Body = output;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ResultExecutingContext(action, [], new EmptyResult(), new object());
        var injector = new MasterPlaylistInjector(_env.Library, _env.Cache, NullLogger<MasterPlaylistInjector>.Instance);

        await injector.OnResultExecutionAsync(executing, async () =>
        {
            await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(
                "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,CODECS=\"avc1.640028,mp4a.40.2\"\nmain.m3u8?x=1\n"));
            return new ResultExecutedContext(action, [], new EmptyResult(), new object());
        });

        var master = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains($"URI=\"/jf/Videos/{movie.Id:N}/iframe.m3u8?", master);
    }
}
