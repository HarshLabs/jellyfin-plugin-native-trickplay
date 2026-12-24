using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>Measured properties of an encoded I-frame asset.</summary>
internal sealed record AssetInfo(int Width, int Height, long PeakBitsPerSecond, int Fragments);

/// <summary>
/// Reads facts back out of a finished asset (playlist text + fMP4 file), so
/// nothing about it has to be remembered in a sidecar or re-derived from the
/// current settings.
/// </summary>
internal static class AssetInspector
{
    /// <summary>
    /// True when the playlist tail is complete and its last byte range ends
    /// inside a segment file of <paramref name="segmentLength"/> bytes.
    /// </summary>
    public static bool TailIsConsistent(string playlistTail, long segmentLength)
    {
        if (!playlistTail.TrimEnd().EndsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)) return false;
        const string Tag = "#EXT-X-BYTERANGE:";
        var at = playlistTail.LastIndexOf(Tag, StringComparison.Ordinal);
        if (at < 0) return false;
        var lineEnd = playlistTail.IndexOf('\n', at);
        if (lineEnd < 0) return false;
        return TryParseRange(playlistTail.AsSpan(at + Tag.Length, lineEnd - at - Tag.Length), out var size, out var offset)
            && size > 0 && offset > 0 && offset + size <= segmentLength;
    }

    /// <summary>Frame size, fragment count and peak bit rate of an asset.</summary>
    public static AssetInfo Inspect(string playlist, string segmentPath)
    {
        double duration = 0;
        long peak = 0;
        int fragments = 0;
        long initSize = 0;
        foreach (var raw in playlist.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line["#EXTINF:".Length..];
                var comma = value.IndexOf(',');
                if (comma >= 0) value = value[..comma];
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                if (TryParseRange(line["#EXT-X-BYTERANGE:".Length..], out var size, out _))
                {
                    fragments++;
                    if (duration > 0)
                    {
                        var bps = (long)Math.Ceiling(size * 8 / duration);
                        if (bps > peak) peak = bps;
                    }
                }
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                const string Key = "BYTERANGE=\"";
                var at = line.IndexOf(Key, StringComparison.Ordinal);
                if (at >= 0)
                {
                    var rest = line[(at + Key.Length)..];
                    var quote = rest.IndexOf('"');
                    if (quote > 0) TryParseRange(rest[..quote], out initSize, out _);
                }
            }
        }

        var (width, height) = ReadTrackSize(segmentPath, initSize);
        return new AssetInfo(width, height, peak, fragments);
    }

    private static bool TryParseRange(ReadOnlySpan<char> text, out long size, out long offset)
    {
        size = 0;
        offset = 0;
        text = text.Trim();
        var at = text.IndexOf('@');
        if (at <= 0) return false;
        return long.TryParse(text[..at], NumberStyles.Integer, CultureInfo.InvariantCulture, out size)
            && long.TryParse(text[(at + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset);
    }

    /// <summary>
    /// Width and height from the video track header (moov/trak/tkhd) of the
    /// init segment. Returns (0, 0) when the boxes are not where expected.
    /// </summary>
    private static (int Width, int Height) ReadTrackSize(string segmentPath, long initSize)
    {
        if (initSize <= 0 || initSize > 1024 * 1024) return (0, 0);
        var init = new byte[initSize];
        using (var fs = new FileStream(segmentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int read = 0;
            while (read < init.Length)
            {
                int n = fs.Read(init, read, init.Length - read);
                if (n <= 0) return (0, 0);
                read += n;
            }
        }

        var moov = FindBox(init, "moov");
        if (moov.IsEmpty) return (0, 0);
        var trak = FindBox(moov, "trak");
        if (trak.IsEmpty) return (0, 0);
        var tkhd = FindBox(trak, "tkhd");
        if (tkhd.Length < 8) return (0, 0);
        // Width and height are the last two fields, 16.16 fixed point.
        int width = (int)(BinaryPrimitives.ReadUInt32BigEndian(tkhd[^8..^4]) >> 16);
        int height = (int)(BinaryPrimitives.ReadUInt32BigEndian(tkhd[^4..]) >> 16);
        return (width, height);
    }

    /// <summary>Payload of the first child box of the given type, or empty.</summary>
    private static ReadOnlySpan<byte> FindBox(ReadOnlySpan<byte> data, string type)
    {
        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            int header = 8;
            if (size == 1)
            {
                if (pos + 16 > data.Length) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - pos;
            }
            if (size < header || pos + size > data.Length) break;
            if (data[pos + 4] == type[0] && data[pos + 5] == type[1] && data[pos + 6] == type[2] && data[pos + 7] == type[3])
            {
                return data.Slice(pos + header, (int)size - header);
            }
            pos += (int)size;
        }
        return default;
    }
}
