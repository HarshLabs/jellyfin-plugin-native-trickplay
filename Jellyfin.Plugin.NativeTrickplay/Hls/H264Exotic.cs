using System;
using System.Globalization;
using System.Linq;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>
/// The one case where Jellyfin's own playlist is less exact than what this
/// plugin declared before: H.264 in a profile Jellyfin's codec-string helper
/// has no name for (High 10, High 4:2:2, High 4:4:4). It prints those as
/// Constrained Baseline, <c>avc1.4240LL</c> — the same string it prints for a
/// conversion to H.264 when the client asked for no particular profile.
/// 1.1.55 declared a copied High 10 stream as <c>avc1.6E…</c>, which is what
/// made such files start promptly on the Apple TV, so that is kept — but only
/// when the stream really is the copied source.
/// </summary>
internal static class H264Exotic
{
    /// <summary>
    /// The CODECS list to declare: Jellyfin's, or with the exact profile put
    /// in when the source is copied. Null when it cannot be told whether the
    /// stream is the copied source or a conversion (the caller passes the
    /// playlist through unchanged).
    /// </summary>
    public static string? Refine(string jellyfinCodecs, MediaStream? source, IQueryCollection query)
    {
        if (source is null || !IsUnnameable(source)) return jellyfinCodecs;

        var parts = jellyfinCodecs.Split(',');
        var at = Array.FindIndex(parts, p => p.TrimStart().StartsWith("avc1.4240", StringComparison.OrdinalIgnoreCase));
        // Another codec, or a profile Jellyfin did name: a conversion, and
        // Jellyfin's string describes it.
        if (at < 0) return jellyfinCodecs;

        // The request itself rules a copy out: a conversion with no profile asked for.
        if (RequestRulesOutCopy(query, source)) return jellyfinCodecs;

        // A copy keeps the source's level. Anything else is not understood.
        var declared = parts[at].Trim();
        if (declared.Length != "avc1.4240LL".Length
            || !int.TryParse(declared.AsSpan(9), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var level)
            || source.Level is not double sourceLevel
            || level != (int)Math.Round(sourceLevel))
        {
            return null;
        }

        parts[at] = string.Create(CultureInfo.InvariantCulture, $"avc1.{ProfileIdc(source):X2}00{level:X2}");
        return string.Join(',', parts);
    }

    private static string Normalized(MediaStream v) =>
        (v.Profile ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>H.264 whose profile Jellyfin prints as its Constrained Baseline default although it is not.</summary>
    private static bool IsUnnameable(MediaStream v)
    {
        if (!string.Equals(v.Codec, "h264", StringComparison.OrdinalIgnoreCase)) return false;
        var profile = Normalized(v);
        if (profile is "high" or "main" or "baseline" or "constrainedbaseline" or "") return v.BitDepth >= 10;
        return true;
    }

    private static int ProfileIdc(MediaStream v) => Normalized(v) switch
    {
        "high10" or "high10intra" => 0x6E,
        "high422" or "high4:2:2" or "high4:2:2intra" => 0x7A,
        "high444" or "high4:4:4" or "high4:4:4predictive" or "high4:4:4intra" => 0xF4,
        "extended" => 0x58,
        _ => v.BitDepth >= 10 ? 0x6E : 0x64,
    };

    /// <summary>
    /// The refusals in Jellyfin's EncodingHelper.CanStreamCopyVideo that can
    /// be read off the request and the stored stream. True means Jellyfin
    /// will not copy this stream for this request.
    /// </summary>
    internal static bool RequestRulesOutCopy(IQueryCollection q, MediaStream v)
    {
        string? P(string name) => q[name].FirstOrDefault();
        bool Is(string name, string value) => string.Equals(P(name), value, StringComparison.OrdinalIgnoreCase);
        bool Limit(string name, out double max) =>
            double.TryParse(P(name), NumberStyles.Float, CultureInfo.InvariantCulture, out max);

        if (Is("AllowVideoStreamCopy", "false")) return true;
        if (Is("SubtitleMethod", "Encode")) return true;

        var codecs = (P("VideoCodec") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (codecs.Length != 0 && !codecs.Contains("h264", StringComparer.OrdinalIgnoreCase)) return true;

        if (Limit("VideoBitRate", out var maxBitrate) && (v.BitRate is not int bitrate || bitrate > maxBitrate)) return true;
        if (Limit("MaxWidth", out var maxWidth) && (v.Width is not int width || width > maxWidth)) return true;
        if (Limit("MaxHeight", out var maxHeight) && (v.Height is not int height || height > maxHeight)) return true;
        if (Limit("MaxFramerate", out var maxFps) || Limit("Framerate", out maxFps))
        {
            var fps = v.RealFrameRate ?? v.AverageFrameRate;
            if (fps is not float f || f > maxFps + 0.05) return true;
        }
        if ((Limit("h264-videobitdepth", out var maxDepth) || Limit("MaxVideoBitDepth", out maxDepth)) && v.BitDepth > maxDepth) return true;
        if ((Limit("h264-level", out var maxLevel) || Limit("Level", out maxLevel)) && v.Level > maxLevel) return true;
        if ((Limit("h264-maxrefframes", out var maxRefs) || Limit("MaxRefFrames", out maxRefs)) && v.RefFrames > maxRefs) return true;

        var profiles = (P("h264-profile") ?? P("Profile") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (profiles.Length != 0 && !profiles.Contains(Normalized(v), StringComparer.OrdinalIgnoreCase)) return true;

        var ranges = (P("h264-rangetype") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ranges.Length != 0 && !ranges.Contains(v.VideoRangeType.ToString(), StringComparer.OrdinalIgnoreCase)) return true;

        if (Is("RequireAvc", "true") && v.IsAVC == false) return true;
        if (v.IsInterlaced && (Is("h264-deinterlace", "true") || Is("DeInterlace", "true"))) return true;
        if (v.IsAnamorphic == true && Is("RequireNonAnamorphic", "true")) return true;
        return false;
    }
}
