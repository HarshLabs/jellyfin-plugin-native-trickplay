using System;
using System.Globalization;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>What a multivariant playlist's variant declares about its stream.</summary>
internal sealed record StreamDeclaration(string Codecs, string? Resolution, string? FrameRate, string? VideoRange);

/// <summary>Small text helpers for reading Jellyfin's multivariant playlist.</summary>
internal static class PlaylistText
{
    private const string StreamInf = "#EXT-X-STREAM-INF:";

    /// <summary>
    /// The first <c>#EXT-X-STREAM-INF</c> of a multivariant playlist, or null
    /// when there is none or it declares no CODECS.
    /// </summary>
    public static StreamDeclaration? FirstStreamDeclaration(string playlist)
    {
        foreach (var raw in playlist.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (!line.StartsWith(StreamInf, StringComparison.Ordinal)) continue;
            var attributes = line[StreamInf.Length..];
            var codecs = Attribute(attributes, "CODECS");
            // No CODECS, or one that names no video codec (Jellyfin could not
            // build the video string): nothing to declare a video variant with.
            if (string.IsNullOrEmpty(codecs) || !NamesVideo(codecs)) return null;
            return new StreamDeclaration(
                codecs,
                Attribute(attributes, "RESOLUTION"),
                Attribute(attributes, "FRAME-RATE"),
                Attribute(attributes, "VIDEO-RANGE"));
        }
        return null;
    }

    private static bool NamesVideo(string codecs)
    {
        foreach (var part in codecs.Split(','))
        {
            var codec = part.Trim();
            if (codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("hvc", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("hev", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("dvh", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Value of one attribute in an attribute list, unquoted; null when absent.</summary>
    public static string? Attribute(ReadOnlySpan<char> attributes, string name)
    {
        int pos = 0;
        while (pos < attributes.Length)
        {
            var eq = attributes[pos..].IndexOf('=');
            if (eq < 0) return null;
            var key = attributes.Slice(pos, eq).Trim();
            int valueStart = pos + eq + 1;
            int valueEnd;
            bool quoted = valueStart < attributes.Length && attributes[valueStart] == '"';
            if (quoted)
            {
                var close = attributes[(valueStart + 1)..].IndexOf('"');
                if (close < 0) return null;
                valueEnd = valueStart + 1 + close + 1;
            }
            else
            {
                var comma = attributes[valueStart..].IndexOf(',');
                valueEnd = comma < 0 ? attributes.Length : valueStart + comma;
            }
            if (key.Equals(name, StringComparison.Ordinal))
            {
                var value = attributes[valueStart..valueEnd];
                return (quoted ? value[1..^1] : value).ToString();
            }
            pos = valueEnd + 1; // skip the comma
        }
        return null;
    }

    /// <summary>
    /// If the CODECS list's HEVC entry declares a level above
    /// <paramref name="maxLevel"/>, returns the same list with that level
    /// lowered to it (hvc1.2.4.L186.B0 → hvc1.2.4.L150.B0).
    /// </summary>
    public static bool TryLowerHevcLevel(string codecs, int maxLevel, out string lowered, out int level)
    {
        lowered = codecs;
        level = 0;
        var parts = codecs.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            var fields = parts[i].Trim().Split('.');
            if (fields.Length < 4 || (fields[0] != "hvc1" && fields[0] != "hev1")) continue;
            if (fields[3].Length < 2 || fields[3][0] != 'L'
                || !int.TryParse(fields[3].AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out level)
                || level <= maxLevel)
            {
                return false;
            }
            fields[3] = "L" + maxLevel.ToString(CultureInfo.InvariantCulture);
            parts[i] = string.Join('.', fields);
            lowered = string.Join(',', parts);
            return true;
        }
        return false;
    }
}
