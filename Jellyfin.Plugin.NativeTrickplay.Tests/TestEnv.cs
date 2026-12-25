using System.Collections;
using System.Reflection;
using Jellyfin.Plugin.NativeTrickplay.Hls;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.NativeTrickplay.Tests;

/// <summary>An interface stand-in: named handlers, sensible defaults for everything else.</summary>
public class Fake<T> : DispatchProxy where T : class
{
    public Dictionary<string, Func<object?[], object?>> On { get; } = new();

    public static T Create(Action<Fake<T>>? setup = null)
    {
        var proxy = Create<T, Fake<T>>();
        setup?.Invoke((Fake<T>)(object)proxy);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (On.TryGetValue(method!.Name, out var handler)) return handler(args ?? []);
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) && type.GetGenericArguments().Length == 1)
        {
            var list = typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]);
            if (type.IsAssignableFrom(list)) return Activator.CreateInstance(list);
        }
        return null;
    }
}

/// <summary>A root folder with no libraries under it (the fake item query ignores the filter).</summary>
public sealed class EmptyRoot : Folder
{
    public override IEnumerable<BaseItem> Children => [];
}

public sealed class FakeLifetime : IHostApplicationLifetime
{
    public CancellationTokenSource Stopping { get; } = new();
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => Stopping.Token;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => Stopping.Cancel();
}

/// <summary>
/// A plugin instance, a library of fake movies and a cache directory in a
/// temp folder, with stand-in ffmpeg/ffprobe scripts. Tests in one collection
/// because <see cref="Plugin.Instance"/> and BaseItem's services are static.
/// </summary>
public sealed class TestEnv : IDisposable
{
    public string Root { get; }
    public string CacheDir { get; }
    public string MediaDir { get; }
    public string ToolDir { get; }
    public PluginConfiguration Config { get; } = new();
    public Plugin Plugin { get; }
    public Dictionary<Guid, BaseItem> Items { get; } = new();
    public Dictionary<Guid, List<MediaStream>> Streams { get; } = new();
    public ILibraryManager Library { get; }
    public FakeLifetime Lifetime { get; } = new();
    public IframeAssetCache Cache { get; }

    /// <summary>Makes every library lookup throw, as a locked database would.</summary>
    public bool LibraryFails { get; set; }

    public TestEnv(Action<PluginConfiguration>? configure = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "nt-tests-" + Guid.NewGuid().ToString("N"));
        CacheDir = Path.Combine(Root, "cache");
        MediaDir = Path.Combine(Root, "media");
        ToolDir = Path.Combine(Root, "tools");
        foreach (var d in new[] { CacheDir, MediaDir, ToolDir, Path.Combine(Root, "plugins"), Path.Combine(Root, "config") })
        {
            Directory.CreateDirectory(d);
        }
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        foreach (var f in new[] { "ffmpeg", "ffprobe", "iframe.m4s" })
        {
            var to = Path.Combine(ToolDir, f);
            File.Copy(Path.Combine(fixtures, f), to);
            if (!OperatingSystem.IsWindows() && f != "iframe.m4s")
            {
                File.SetUnixFileMode(to, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Config.CacheDirectory = CacheDir;
        configure?.Invoke(Config);
        var paths = Fake<IApplicationPaths>.Create(f =>
        {
            f.On["get_PluginsPath"] = _ => Path.Combine(Root, "plugins");
            f.On["get_PluginConfigurationsPath"] = _ => Path.Combine(Root, "config");
            f.On["get_CachePath"] = _ => Path.Combine(Root, "jf-cache");
        });
        var xml = Fake<IXmlSerializer>.Create(f => f.On["DeserializeFromFile"] = _ => Config);
        Plugin = new Plugin(paths, xml);

        Library = Fake<ILibraryManager>.Create(f =>
        {
            f.On["GetItemById"] = a => LibraryFails ? throw new InvalidOperationException("database is locked") : Items.GetValueOrDefault((Guid)a[0]!);
            f.On["GetItemList"] = _ => Items.Values.ToList();
            f.On["GetUserRootFolder"] = _ => new EmptyRoot();
        });
        var mediaSources = Fake<IMediaSourceManager>.Create(f =>
        {
            f.On["GetMediaStreams"] = a => Streams.GetValueOrDefault(a[0] is Guid g ? g : ((MediaStreamQuery)a[0]!).ItemId) ?? new List<MediaStream>();
        });
        var serverConfig = Fake<IServerConfigurationManager>.Create(f =>
        {
            f.On["GetConfiguration"] = a => (string)a[0]! == "encoding" ? new EncodingOptions { TranscodingTempPath = Path.Combine(Root, "transcodes") } : null;
            f.On["get_CommonApplicationPaths"] = _ => paths;
        });
        BaseItem.LibraryManager = Library;
        BaseItem.MediaSourceManager = mediaSources;
        BaseItem.ConfigurationManager = serverConfig;
        BaseItem.FileSystem = Fake<IFileSystem>.Create();
        BaseItem.Logger = NullLogger<BaseItem>.Instance;
        Video.RecordingsManager = Fake<MediaBrowser.Controller.LiveTv.IRecordingsManager>.Create();
        BaseItem.MediaSegmentManager = Fake<MediaBrowser.Controller.MediaSegments.IMediaSegmentManager>.Create();

        var encoder = Fake<IMediaEncoder>.Create(f =>
        {
            f.On["get_EncoderPath"] = _ => Path.Combine(ToolDir, "ffmpeg");
            f.On["get_ProbePath"] = _ => Path.Combine(ToolDir, "ffprobe");
        });
        Cache = new IframeAssetCache(NullLogger<IframeAssetCache>.Instance, paths, Library, encoder, serverConfig, Lifetime);
    }

    /// <summary>Adds a movie whose source file exists. The file name selects the fake ffmpeg's behaviour.</summary>
    public Movie AddMovie(string fileName = "film.mkv", string? colorTransfer = null)
    {
        var path = Path.Combine(MediaDir, Guid.NewGuid().ToString("N") + "-" + fileName);
        File.WriteAllText(path, "source");
        var movie = new Movie { Id = Guid.NewGuid(), Path = path, Name = fileName, ForcedSortName = fileName, RunTimeTicks = TimeSpan.FromSeconds(6).Ticks };
        Items[movie.Id] = movie;
        Streams[movie.Id] =
        [
            new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1280, Height = 720, BitDepth = 8, ColorTransfer = colorTransfer },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" },
        ];
        return movie;
    }

    public string EntryDir(Guid itemId) => Path.Combine(
        string.IsNullOrEmpty(Config.CacheDirectory) ? Path.Combine(Root, "jf-cache", "native-trickplay") : CacheDir,
        itemId.ToString("N"));

    /// <summary>
    /// Writes a finished cache entry exactly as 1.1.55.0 leaves it on disk:
    /// segment, playlist, ".source-path" and the "ticks:h264-v6" stamp.
    /// </summary>
    public string AddReleasedEntry(BaseItem item)
    {
        var dir = EntryDir(item.Id);
        Directory.CreateDirectory(dir);
        var segment = Path.Combine(dir, "iframe.m4s");
        File.Copy(Path.Combine(ToolDir, "iframe.m4s"), segment);
        var (init, fragments) = Mp4BoxScanner.Scan(segment);
        var sb = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-I-FRAMES-ONLY\n");
        sb.Append($"#EXT-X-MAP:URI=\"iframe.m4s{{AUTH}}\",BYTERANGE=\"{init}@0\"\n");
        foreach (var f in fragments) sb.Append($"#EXTINF:2.000,\n#EXT-X-BYTERANGE:{f.Size}@{f.Offset}\niframe.m4s{{AUTH}}\n");
        sb.Append("#EXT-X-ENDLIST\n");
        File.WriteAllText(Path.Combine(dir, "iframe.m3u8"), sb.ToString());
        File.WriteAllText(Path.Combine(dir, ".source-path"), item.Path);
        File.WriteAllText(Path.Combine(dir, ".source-mtime"), $"{File.GetLastWriteTimeUtc(item.Path).Ticks}:h264-v6");
        return dir;
    }

    public string[] FfmpegCalls()
    {
        var log = Path.Combine(ToolDir, "calls.log");
        return File.Exists(log) ? File.ReadAllLines(log).Where(l => l.StartsWith("start ", StringComparison.Ordinal)).ToArray() : [];
    }

    public void Dispose()
    {
        Lifetime.Stopping.Cancel();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

[CollectionDefinition("plugin", DisableParallelization = true)]
public sealed class PluginCollection
{
}
