using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>
/// Buffers HLS playlist responses for /Videos/{id}/master.m3u8 and
/// /Videos/{id}/main.m3u8 and injects an I-frame trickplay variant
/// based on which path the client took.
///
/// Two distinct client flows both need to work:
///
/// 1. <b>Standard transcode flow</b> (e.g. Apple TV via JellyseerTV when
///    the file requires full transcoding): client uses Jellyfin's
///    `TranscodingUrl` = master.m3u8. We append #EXT-X-I-FRAME-STREAM-INF
///    and AVPlayer follows the standard master → primary variant chain.
///    The main.m3u8 fetch that follows must <b>pass through unchanged</b>
///    — wrapping it as a synthetic master here causes AVPlayer to chase
///    a layered master/master/media chain and stalls primary playback on
///    slow transcodes (observed end-to-end: 0.0s buffered forever for
///    HEVC 10-bit hev1 forced transcodes).
///
/// 2. <b>Direct-stream / client-built URL flow</b> (e.g. JellyseerTV's
///    "manually constructed HLS URL" for mkv direct-stream): client
///    bypasses master.m3u8 entirely and points AVPlayer at /main.m3u8
///    directly. We never get a chance to add the I-frame variant via
///    master injection. To deliver trickplay here we must <b>wrap the
///    main.m3u8 response as a synthetic master</b> that lists the
///    original media playlist as primary plus our I-frame variant.
///
/// Telling the two apart: track PlaySessionIds that fetched master.m3u8.
/// On a later main.m3u8 fetch with the same session, the client already
/// saw our injection in the master — pass through. Without a prior
/// master fetch, the client built its own URL — wrap.
/// </summary>
public sealed class MasterPlaylistInjector : IAsyncResultFilter, IAsyncActionFilter
{
    private const string SkipMarker = "skipIframeInjection";
    private const string IframeMarker = "#EXT-X-I-FRAME-STREAM-INF";
    // Marks the in-process request this filter makes to Jellyfin's own
    // master.m3u8 action (see AskJellyfinAsync) so the filter lets it through.
    private static readonly object SubRequestKey = new();
    // Where the action filter leaves the pending answer for the result filter.
    private static readonly object DeclarationKey = new();
    // Conservative declared peak. Apple's spec table (§6.7) puts a 1080p H.264
    // 1fps I-frame variant around 580 kbps; 480p / 720p land much lower.
    // Declaring 1 Mbps comfortably covers any segment peak our encoder produces
    // at typical IframeWidth (320–720) without violating the "measured peak <
    // 110% of BANDWIDTH" tolerance from the spec.
    private const long IframeBandwidth = 1_000_000;
    // HEVC level (×30, so 150 = 5.0) above which Apple TV rejects a declared
    // CODECS entry outright. Same threshold Jellyfin uses in DynamicHlsHelper.
    private const int HevcLevelFallback = 150;

    // Track PlaySessionIds whose master.m3u8 we've already augmented with
    // the I-frame variant. If a later main.m3u8 fetch comes in for the
    // same session, AVPlayer already knows about trickplay — don't wrap
    // (wrapping a media playlist as a synthetic master breaks primary
    // playback on slow transcodes). Sessions absent from this set came
    // from clients that built their own URL pointing directly at main.m3u8;
    // for those we must wrap so trickplay is discoverable.
    private static readonly ConcurrentDictionary<string, DateTime> MasterSeenSessions = new();
    private static readonly TimeSpan MasterSeenTtl = TimeSpan.FromMinutes(30);
    // Lazy cleanup interval — prune stale entries at most once per minute
    // when an injector call comes in. Keeps the dict bounded without a
    // dedicated background timer.
    private static DateTime _lastSweepUtc = DateTime.MinValue;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _libraryManager;
    private readonly IframeAssetCache _cache;
    private readonly ILogger<MasterPlaylistInjector> _logger;

    public MasterPlaylistInjector(ILibraryManager libraryManager, IframeAssetCache cache, ILogger<MasterPlaylistInjector> logger)
    {
        _libraryManager = libraryManager;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Before Jellyfin's main.m3u8 action runs: if its playlist is going to be
    /// wrapped, start asking Jellyfin what the stream will be (see
    /// <see cref="StartAskingJellyfin"/>) so that the answer is worked out
    /// while the action itself runs, not after it. The result filter below
    /// picks the pending answer up.
    /// </summary>
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        try
        {
            var path = http.Request.Path.Value;
            if (Plugin.Instance is not null
                && Plugin.Instance.Configuration.Enabled
                && !http.Items.ContainsKey(SubRequestKey)
                && path is not null
                && path.EndsWith("/main.m3u8", StringComparison.OrdinalIgnoreCase)
                && path.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase)
                && HttpMethods.IsGet(http.Request.Method)
                && !http.Request.Query.ContainsKey(SkipMarker)
                && TryExtractItemId(path, out var itemId))
            {
                var session = http.Request.Query["PlaySessionId"].FirstOrDefault();
                if (string.IsNullOrEmpty(session) || !MasterSeenSessions.ContainsKey(session))
                {
                    var played = _cache.ResolvePlayedItem(itemId, http.Request.Query["MediaSourceId"].ToString());
                    // PrepareTranscodeFolder: see its comment — without it the
                    // two computations can collide on Jellyfin's marker file
                    // right after a server start, failing the real request.
                    http.Items[DeclarationKey] = CanWrap(itemId, played) && _cache.PrepareTranscodeFolder()
                        ? StartAskingJellyfin(http, itemId)
                        : Task.FromResult<StreamDeclaration?>(null);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NativeTrickplay] injector: could not prepare the wrap, main.m3u8 will pass through");
            http.Items[DeclarationKey] = Task.FromResult<StreamDeclaration?>(null);
        }
        return next();
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var http = context.HttpContext;
        var path = http.Request.Path.Value;

        bool isMaster = path is not null && path.EndsWith("/master.m3u8", StringComparison.OrdinalIgnoreCase);
        bool isMain = path is not null && path.EndsWith("/main.m3u8", StringComparison.OrdinalIgnoreCase);

        if (Plugin.Instance is null
            || !Plugin.Instance.Configuration.Enabled
            || http.Items.ContainsKey(SubRequestKey)
            || (!isMaster && !isMain)
            || !path!.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase)
            || http.Request.Query.ContainsKey(SkipMarker))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (!TryExtractItemId(path, out var itemId))
        {
            _logger.LogDebug("[NativeTrickplay] injector: could not parse itemId from {Path}", path);
            await next().ConfigureAwait(false);
            return;
        }

        // PlaySessionId distinguishes which client-side session this fetch
        // belongs to. Used to remember whether master.m3u8 was already
        // fetched for this session so we know whether main.m3u8 needs to
        // be wrapped. Both PlaySessionId (Jellyfin server URL) and
        // playSessionId (some clients construct their own URLs) are
        // accepted — Jellyfin itself parses case-insensitively.
        var playSessionId = http.Request.Query["PlaySessionId"].FirstOrDefault()
            ?? http.Request.Query["playSessionId"].FirstOrDefault();
        SweepStaleSessionsIfDue();

        // The version being played owns the trickplay asset; the route id
        // stays in every URL we emit so nothing changes for the client.
        var played = _cache.ResolvePlayedItem(itemId, http.Request.Query["MediaSourceId"].ToString());

        // For main.m3u8: decide passthrough vs wrap based on whether the
        // master path was already taken. If we don't have a session id,
        // err on the side of the wrap (matches pre-1.1.43 behavior for
        // unknown clients).
        bool wrapMain = false;
        if (isMain)
        {
            if (!string.IsNullOrEmpty(playSessionId)
                && MasterSeenSessions.ContainsKey(playSessionId))
            {
                _logger.LogDebug(
                    "[NativeTrickplay] injector: main.m3u8 for {ItemId} session={Session} — master already injected, passing through",
                    itemId, playSessionId);
                await next().ConfigureAwait(false);
                return;
            }
            wrapMain = true;
        }

        // A wrap needs Jellyfin's own description of the stream. The action
        // filter above started asking for it before the action ran. Nothing
        // to wrap (HDR item, cold cache, or no answer coming): let the
        // response through without buffering it.
        Task<StreamDeclaration?>? declaredTask = null;
        if (wrapMain)
        {
            declaredTask = http.Items.TryGetValue(DeclarationKey, out var pending)
                ? pending as Task<StreamDeclaration?>
                : (CanWrap(itemId, played) && _cache.PrepareTranscodeFolder() ? StartAskingJellyfin(http, itemId) : null);
            if (declaredTask is null || (declaredTask.IsCompletedSuccessfully && declaredTask.Result is null))
            {
                await next().ConfigureAwait(false);
                return;
            }
        }

        _logger.LogDebug(
            "[NativeTrickplay] injector intercepting {Path} (item={ItemId}, mode={Mode})",
            path, itemId, isMaster ? "master-inject" : "main-wrap");

        var origBody = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);

            http.Response.Body = origBody;

            buffer.Position = 0;
            if (buffer.Length == 0
                || (http.Response.StatusCode != 200 && http.Response.StatusCode != 206))
            {
                _logger.LogDebug(
                    "[NativeTrickplay] injector: pass-through for {ItemId} (status={Status} bodyLen={Bytes})",
                    itemId, http.Response.StatusCode, buffer.Length);
                buffer.Position = 0;
                await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                return;
            }

            var bodyText = Encoding.UTF8.GetString(buffer.ToArray());
            if (!bodyText.StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                _logger.LogDebug(
                    "[NativeTrickplay] injector: pass-through for {ItemId} (body not an HLS playlist)",
                    itemId);
                buffer.Position = 0;
                await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                return;
            }

            string transformed;
            bool isMasterContent = bodyText.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);
            bool isMediaContent = bodyText.Contains("#EXTINF", StringComparison.Ordinal);

            if (isMaster && isMasterContent)
            {
                if (bodyText.Contains(IframeMarker, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "[NativeTrickplay] injector: master.m3u8 for {ItemId} already has I-FRAME-STREAM-INF — pass-through",
                        itemId);
                    buffer.Position = 0;
                    await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                    // Still record the session so a follow-up main.m3u8 fetch passes through.
                    if (!string.IsNullOrEmpty(playSessionId))
                        MasterSeenSessions[playSessionId] = DateTime.UtcNow;
                    return;
                }
                if (!TryAppendIframeVariant(bodyText, itemId, played, http.Request, out transformed))
                {
                    _logger.LogWarning(
                        "[NativeTrickplay] injector: cannot append I-FRAME variant for {ItemId} (item or media stream missing) — pass-through",
                        itemId);
                    buffer.Position = 0;
                    await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                    return;
                }
                if (!string.IsNullOrEmpty(playSessionId))
                    MasterSeenSessions[playSessionId] = DateTime.UtcNow;
                _logger.LogInformation(
                    "[NativeTrickplay] injector: appended I-FRAME variant to master.m3u8 for {ItemId} session={Session} ({Bytes}B → {NewBytes}B)",
                    itemId, playSessionId ?? "(none)", bodyText.Length, transformed.Length);
            }
            else if (declaredTask is not null && played is not null && isMediaContent)
            {
                var wrapped = await TryWrapAsMasterAsync(itemId, played, http.Request, declaredTask).ConfigureAwait(false);
                if (wrapped is null)
                {
                    _logger.LogDebug(
                        "[NativeTrickplay] injector: NOT wrapping main.m3u8 for {ItemId} — pass-through",
                        itemId);
                    buffer.Position = 0;
                    await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                    return;
                }
                transformed = wrapped;
                _logger.LogInformation(
                    "[NativeTrickplay] injector: wrapped main.m3u8 as synthetic master for {ItemId} session={Session} ({Bytes}B → {NewBytes}B)",
                    itemId, playSessionId ?? "(none)", bodyText.Length, transformed.Length);
            }
            else
            {
                _logger.LogDebug(
                    "[NativeTrickplay] injector: pass-through for {ItemId} (path={Path}, has-stream-inf={HasStreamInf}, has-extinf={HasExtinf})",
                    itemId, path, isMasterContent, isMediaContent);
                buffer.Position = 0;
                await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(transformed);
            http.Response.ContentLength = bytes.Length;
            http.Response.ContentType = "application/vnd.apple.mpegurl";
            await origBody.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[NativeTrickplay] injector failed for {Path}, passing through", path);
            try
            {
                http.Response.Body = origBody;
                buffer.Position = 0;
                await buffer.CopyToAsync(origBody, http.RequestAborted).ConfigureAwait(false);
            }
            catch { /* best effort */ }
        }
        finally
        {
            http.Response.Body = origBody;
        }
    }

    /// <summary>
    /// Drop session entries older than <see cref="MasterSeenTtl"/>. Called
    /// at most once per <see cref="SweepInterval"/> to keep the dict
    /// bounded without spawning a dedicated timer.
    /// </summary>
    private static void SweepStaleSessionsIfDue()
    {
        var now = DateTime.UtcNow;
        if (now - _lastSweepUtc < SweepInterval) return;
        _lastSweepUtc = now;
        var cutoff = now - MasterSeenTtl;
        foreach (var kv in MasterSeenSessions)
        {
            if (kv.Value < cutoff) MasterSeenSessions.TryRemove(kv.Key, out _);
        }
    }

    private static bool TryExtractItemId(string path, out Guid itemId)
    {
        var span = path.AsSpan("/Videos/".Length);
        var slash = span.IndexOf('/');
        if (slash <= 0) { itemId = default; return false; }
        return Guid.TryParse(span[..slash], out itemId);
    }

    private bool TryAppendIframeVariant(string master, Guid itemId, BaseItem? played, HttpRequest req, out string output)
    {
        output = string.Empty;
        if (played is null) return false;

        // Cache cold: do NOT advertise an iframe variant. The IframeHlsController
        // returns a valid-but-empty I-frames-only playlist on cache miss, which
        // confuses some AVPlayer paths. Same rationale as TryWrapAsMasterAsync's
        // cache-cold check — returning false makes the caller pass the master
        // through unchanged. Trickplay deferred to the next session after
        // PlaybackWarmupService finishes generating the cache.
        if (!_cache.IsCached(played.Id))
        {
            _logger.LogInformation(
                "[NativeTrickplay] TryAppendIframeVariant: iframe cache cold for {ItemId} — passing master.m3u8 through unchanged",
                played.Id);
            return false;
        }

        var iframeLine = BuildIframeStreamInfLine(itemId, played, req);

        var sb = new StringBuilder(master.Length + iframeLine.Length + 2);
        sb.Append(master);
        if (master.Length > 0 && master[^1] != '\n') sb.Append('\n');
        sb.AppendLine(iframeLine);
        output = sb.ToString();
        return true;
    }

    /// <summary>
    /// Frame size to declare when the asset itself cannot be read: the
    /// configured height and the source's aspect ratio.
    /// </summary>
    private static (int Width, int Height) EstimateIframeDimensions(BaseItem item)
    {
        var video = item.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var cfgHeight = EncodeSettings.Height(Plugin.Instance?.Configuration ?? new PluginConfiguration());
        if (video?.Width is not > 0 || video.Height is not > 0)
        {
            // Source dimensions unknown — emit a conservative 16:9 fallback.
            return (RoundEven((cfgHeight * 16) / 9), cfgHeight);
        }
        var aspect = (double)video.Width.Value / video.Height.Value;
        var outW = RoundEven((int)Math.Round(cfgHeight * aspect));
        return (outW, cfgHeight);
    }

    private static int RoundEven(int n) => (n / 2) * 2;

    private string BuildIframeStreamInfLine(Guid routeItemId, BaseItem played, HttpRequest req)
    {
        // Per Apple HLS Authoring Spec §6.16 the I-frame variant uses an SDR
        // H.264 codec string regardless of the primary's range. CodecString and
        // VideoRangeAttribute return the same values whether the source is SDR
        // or HDR (always avc1.4d0028 / SDR) — see IframeFormat.cs for why.
        var variant = _cache.IframeFormatFor(played);
        var codec = IframeFormat.CodecString(variant);
        var range = IframeFormat.VideoRangeAttribute(variant);

        // Declare what is on disk. RESOLUTION used to be recomputed from the
        // current height setting, so an asset encoded at 320 was announced as
        // 480 after the setting changed. BANDWIDTH keeps its 1 Mbit/s floor
        // (what every shipped version declared) and rises only for an asset
        // whose measured peak is higher — a large, low-CRF thumbnail size.
        var info = _cache.GetAssetInfo(played.Id);
        var (width, height) = info is { Width: > 0, Height: > 0 }
            ? (info.Width, info.Height)
            : EstimateIframeDimensions(played);
        var bandwidth = Math.Max(IframeBandwidth, info?.PeakBitsPerSecond ?? 0);

        // PathBase is Jellyfin's "Base URL" (empty for most servers, so the
        // URI is then exactly what earlier versions emitted). Without it the
        // absolute path skipped the base and landed on the web UI redirect.
        return string.Create(CultureInfo.InvariantCulture,
            $"#EXT-X-I-FRAME-STREAM-INF:BANDWIDTH={bandwidth},AVERAGE-BANDWIDTH={bandwidth},VIDEO-RANGE={range},CODECS=\"{codec}\",RESOLUTION={width}x{height},URI=\"{req.PathBase.Value}/Videos/{routeItemId:N}/iframe.m3u8{req.QueryString.Value}\"");
    }

    /// <summary>
    /// Whether a main.m3u8 for this item can be wrapped at all: SDR source and
    /// a ready trickplay asset. Checked before the action runs.
    /// </summary>
    private bool CanWrap(Guid itemId, BaseItem? played)
    {
        if (played is null)
        {
            _logger.LogDebug("[NativeTrickplay] CanWrap: item {ItemId} not in library", itemId);
            return false;
        }

        var video = played.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video is null)
        {
            _logger.LogDebug("[NativeTrickplay] CanWrap: no video stream for {ItemId}", itemId);
            return false;
        }

        // HDR/DV main.m3u8 fetches: pass through unchanged. HDR-aware clients
        // build their own client-side synthetic master; layering ours on top
        // of theirs causes AVPlayer to parse two synthetic masters and stall.
        if (video.VideoRangeType is not (VideoRangeType.SDR or VideoRangeType.Unknown))
        {
            _logger.LogDebug(
                "[NativeTrickplay] CanWrap: skipping HDR/DV item {ItemId} (range={Range}) — client is expected to wrap",
                itemId, video.VideoRangeType);
            return false;
        }

        // Cache cold: do NOT wrap or advertise an iframe variant. The
        // IframeHlsController returns a valid-but-empty I-frames-only
        // playlist on cache miss, which AVPlayer on tvOS 26 doesn't
        // gracefully fall back from in some seek-shifted ffmpeg scenarios.
        // Passing main.m3u8 through unchanged is safer — once
        // PlaybackWarmupService finishes generating the cache (T+30s,
        // background), the next playback session sees a hot cache and
        // gets the iframe variant for real trickplay.
        if (!_cache.IsCached(played.Id))
        {
            _logger.LogInformation(
                "[NativeTrickplay] iframe cache cold for {ItemId} — passing main.m3u8 through unchanged (trickplay deferred to next session after warmup completes)",
                played.Id);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Construct a synthetic multivariant playlist that wraps the original
    /// media playlist as the primary variant + appends our I-frame variant.
    /// Returns null whenever an accurate STREAM-INF cannot be had — the caller
    /// then passes main.m3u8 through unchanged. A wrong declaration breaks
    /// playback; a missing one only costs the thumbnails.
    /// </summary>
    private async Task<string?> TryWrapAsMasterAsync(
        Guid itemId, BaseItem played, HttpRequest req, Task<StreamDeclaration?> declaredTask)
    {
        // What will main.m3u8 deliver? Ask Jellyfin. Whether it copies or
        // transcodes, to which codec, profile, level and size, and which
        // audio track, depends on the request (bit-rate and size limits, the
        // selected audio stream), on the user (transcoding permission) and on
        // server settings (HEVC/AV1 encoding, audio seek strategy). Versions
        // up to 1.1.55 re-derived that from the URL and the first audio
        // stream, and declared H.264 for a stream Jellyfin was transcoding to
        // HEVC, or AAC for a copied AC-3 track. Jellyfin's own master
        // playlist for the same request is built from the real decision.
        StreamDeclaration? declared = null;
        try
        {
            declared = await declaredTask.WaitAsync(AskGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("[NativeTrickplay] Jellyfin's stream declaration for {ItemId} did not arrive in time", itemId);
        }
        if (declared is null)
        {
            _logger.LogInformation(
                "[NativeTrickplay] TryWrapAsMaster: could not get Jellyfin's stream declaration for {ItemId} — passing main.m3u8 through unchanged",
                itemId);
            return null;
        }
        if (!string.Equals(declared.VideoRange, "SDR", StringComparison.Ordinal) && declared.VideoRange is not null)
        {
            _logger.LogDebug(
                "[NativeTrickplay] TryWrapAsMaster: Jellyfin declares VIDEO-RANGE={Range} for {ItemId} — pass-through",
                declared.VideoRange, itemId);
            return null;
        }

        // One profile family Jellyfin's playlist cannot name: see H264Exotic.
        var sourceVideo = played.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var codecs = H264Exotic.Refine(declared.Codecs, sourceVideo, req.Query);
        if (codecs is null)
        {
            _logger.LogInformation(
                "[NativeTrickplay] TryWrapAsMaster: cannot tell whether {ItemId} ({Profile}) is copied or converted — passing main.m3u8 through unchanged",
                itemId, sourceVideo?.Profile);
            return null;
        }

        var origQs = req.QueryString.Value ?? string.Empty;
        var innerQs = AppendQueryParam(origQs, SkipMarker, "1");

        // RFC 8216 §4.6.2 + Apple HLS authoring spec: BANDWIDTH must be the PEAK
        // segment bit rate, not the average. This wrap path serves stream-copy
        // remuxes of VBR sources whose segment peaks routinely run 2-3× the
        // container average — declaring the average makes AVPlayer enforce it
        // per-segment (-12318 "Segment exceeds specified bandwidth for variant"),
        // stop fetching, and permanently stall the single-variant stream (or, on
        // a resume landing in a high-bitrate scene, never reach readyToPlay at
        // all; both observed on tvOS 26, 2026-06-03). Over-declaring has no ABR
        // cost on a single-variant master, so declare 3× the known average with
        // a 60 Mbps floor — the floor covers sources whose container/stream
        // metadata reports no bitrate at all (avg falls back to 8 Mbps, and
        // 3× that would still undersell a high-bitrate 4K remux's peaks).
        // AVERAGE-BANDWIDTH keeps the true average.
        // The item's bit rate as its media source reports it: the stored
        // total, else the sum of its streams.
        long streamSum = played.GetMediaStreams()?.Where(s => !s.IsExternal).Sum(s => (long)(s.BitRate ?? 0)) ?? 0;
        long avgBandwidth = played.TotalBitrate ?? (streamSum > 0 ? streamSum : 8_000_000);
        long bandwidth = Math.Max(avgBandwidth * 3, 60_000_000);

        // Match Jellyfin's own master.m3u8 format exactly: plain STREAM-INF with
        // audio codec listed in CODECS. Do NOT emit EXT-X-MEDIA:TYPE=AUDIO with
        // no URI + AUDIO="..." reference on the variant — AVPlayer treats this
        // as "audio rendition is missing", marks the variant unusable, and
        // falls back to the I-FRAME variant for primary playback (slideshow
        // effect) or crashes outright for HEVC content.
        var sb = new StringBuilder(640);
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:6");

        var mediaUri = "main.m3u8" + innerQs;
        AppendStreamInf(sb, bandwidth, avgBandwidth, declared, codecs, mediaUri);

        // Apple TV refuses a variant whose CODECS declares an HEVC level above 5.0
        // (e.g. hvc1.1.6.L186.B0 from a 1080p24 x265 encode stamped "level 6.2"),
        // even though the hardware decodes the stream fine. When that is the only
        // regular variant, AVPlayer silently plays our I-FRAME variant instead —
        // a thumbnail slideshow with no audio (device-confirmed 2026-09-16). Jellyfin's
        // own master.m3u8 has carried the same workaround since 2020
        // (DynamicHlsHelper: "Provide Level 5.0 entrance for backward compatibility"):
        // a second STREAM-INF, identical but declaring L150, pointing at the same
        // media playlist. Mirror it. Devices that accept the true level pick the
        // first line; devices that reject it fall through to the second instead of
        // to the I-frames.
        if (PlaylistText.TryLowerHevcLevel(codecs, HevcLevelFallback, out var fallbackCodecs, out var level))
        {
            AppendStreamInf(sb, bandwidth, avgBandwidth, declared, fallbackCodecs, mediaUri);
            _logger.LogInformation(
                "[NativeTrickplay] TryWrapAsMaster: HEVC level {Level} > {Max} for {ItemId} — added fallback variant ({Fallback})",
                level, HevcLevelFallback, itemId, fallbackCodecs);
        }

        var iframeLine = BuildIframeStreamInfLine(itemId, played, req);
        sb.AppendLine(iframeLine);

        _logger.LogDebug(
            "[NativeTrickplay] TryWrapAsMaster: built synthetic master for {ItemId} (primary CODECS=\"{Codecs}\")",
            itemId, codecs);
        return sb.ToString();
    }

    /// <summary>
    /// How long a wrap still waits for Jellyfin's declaration once the
    /// main.m3u8 action itself has finished. The two run side by side and
    /// take about as long as each other (seconds, right after a server
    /// start), so the wait is measured from the action's end, not its start.
    /// </summary>
    private static readonly TimeSpan AskGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Starts Jellyfin's own <c>GET /Videos/{id}/master.m3u8</c> action for the
    /// current request, in process, and yields what its first variant
    /// declares. No HTTP hop and no ffmpeg (the master action only computes
    /// the stream state). It runs beside the real main.m3u8 action (it is
    /// started from the action filter, before that action), on a stand-in
    /// HttpContext with its own service scope, so the two share nothing
    /// mutable and the real response is untouched. Any surprise —
    /// action not found, non-200, unparsable, too slow — yields null.
    /// </summary>
    private Task<StreamDeclaration?> StartAskingJellyfin(HttpContext http, Guid itemId)
    {
        try
        {
            var services = http.RequestServices;
            var action = services.GetService<IActionDescriptorCollectionProvider>()?.ActionDescriptors.Items
                .OfType<ControllerActionDescriptor>()
                .FirstOrDefault(d => d.ActionName == "GetMasterHlsVideoPlaylist" && d.ControllerName == "DynamicHls");
            var scopes = services.GetService<IServiceScopeFactory>();
            if (action is null || scopes is null) return Task.FromResult<StreamDeclaration?>(null);

            // Everything is copied from the real request here, on its own
            // thread, before the two actions run side by side.
            var sub = new DefaultHttpContext { User = http.User };
            sub.Items[SubRequestKey] = true;
            sub.Request.Method = HttpMethods.Get;
            sub.Request.Scheme = http.Request.Scheme;
            sub.Request.Host = http.Request.Host;
            sub.Request.PathBase = http.Request.PathBase;
            sub.Request.Path = $"/Videos/{itemId:N}/master.m3u8";
            // master.m3u8 requires MediaSourceId; main.m3u8 does not.
            sub.Request.QueryString = http.Request.Query.ContainsKey("MediaSourceId")
                ? http.Request.QueryString
                : http.Request.QueryString.Add("MediaSourceId", itemId.ToString("N"));
            foreach (var header in http.Request.Headers) sub.Request.Headers[header.Key] = header.Value;
            sub.Connection.RemoteIpAddress = http.Connection.RemoteIpAddress;

            var routeData = new RouteData();
            foreach (var kv in action.RouteValues) routeData.Values[kv.Key] = kv.Value;
            routeData.Values["itemId"] = itemId.ToString("N");

            // Jellyfin's helpers find "the current request" through
            // IHttpContextAccessor, an async-local. Starting the work with
            // the flow suppressed gives it an empty one to fill with the
            // stand-in, instead of sharing (and clearing) the real request's.
            Task<StreamDeclaration?> work;
            using (ExecutionContext.SuppressFlow())
            {
                work = Task.Run(() => AskJellyfinAsync(scopes, sub, routeData, action, itemId));
            }
            return work;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NativeTrickplay] asking Jellyfin for the stream declaration failed for {ItemId}", itemId);
            return Task.FromResult<StreamDeclaration?>(null);
        }
    }

    private async Task<StreamDeclaration?> AskJellyfinAsync(
        IServiceScopeFactory scopes, DefaultHttpContext sub, RouteData routeData, ControllerActionDescriptor action, Guid itemId)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            sub.RequestServices = scope.ServiceProvider;
            var accessor = scope.ServiceProvider.GetService<IHttpContextAccessor>();
            if (accessor is not null) accessor.HttpContext = sub;
            using var body = new MemoryStream();
            sub.Response.Body = body;

            var invoker = scope.ServiceProvider.GetRequiredService<IActionInvokerFactory>()
                .CreateInvoker(new ActionContext(sub, routeData, action));
            if (invoker is null) return null;
            await invoker.InvokeAsync().ConfigureAwait(false);

            if (sub.Response.StatusCode != StatusCodes.Status200OK) return null;
            return PlaylistText.FirstStreamDeclaration(Encoding.UTF8.GetString(body.ToArray()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NativeTrickplay] asking Jellyfin for the stream declaration failed for {ItemId}", itemId);
            return null;
        }
    }

    private static string AppendQueryParam(string queryString, string key, string value)
    {
        if (string.IsNullOrEmpty(queryString)) return "?" + key + "=" + Uri.EscapeDataString(value);
        var sep = queryString.EndsWith('&') || queryString == "?" ? string.Empty : "&";
        return queryString + sep + key + "=" + Uri.EscapeDataString(value);
    }

    /// <summary>
    /// Writes one <c>#EXT-X-STREAM-INF</c> line plus its media URI. Attribute set
    /// and order match Jellyfin's own master.m3u8.
    /// </summary>
    private static void AppendStreamInf(
        StringBuilder sb, long bandwidth, long avgBandwidth, StreamDeclaration declared, string codecs, string mediaUri)
    {
        var ci = CultureInfo.InvariantCulture;
        sb.Append("#EXT-X-STREAM-INF:");
        sb.Append(ci, $"BANDWIDTH={bandwidth}");
        sb.Append(ci, $",AVERAGE-BANDWIDTH={avgBandwidth}");
        if (!string.IsNullOrEmpty(declared.VideoRange))
        {
            sb.Append(ci, $",VIDEO-RANGE={declared.VideoRange}");
        }
        sb.Append(ci, $",CODECS=\"{codecs}\"");
        if (!string.IsNullOrEmpty(declared.Resolution))
        {
            sb.Append(ci, $",RESOLUTION={declared.Resolution}");
        }
        if (!string.IsNullOrEmpty(declared.FrameRate))
        {
            sb.Append(ci, $",FRAME-RATE={declared.FrameRate}");
        }
        sb.AppendLine();
        sb.AppendLine(mediaUri);
    }
}
