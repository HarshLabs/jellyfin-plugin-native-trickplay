using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.NativeTrickplay.Hls;

/// <summary>
/// Remembers which items failed to encode, so a file ffmpeg cannot read is
/// not retried on every nightly run and every playback. One small JSON file
/// at the cache root.
///
/// An item is skipped until its back-off expires (1, 3, 7, then 30 days by
/// failure count). The record is dropped, and the item retried at once, when
/// the source file changes, when the plugin version changes (a new build may
/// handle it), when an encode succeeds, or when an admin asks for the item
/// explicitly.
/// </summary>
internal sealed class FailureStore
{
    internal sealed record Entry(int Count, DateTime LastUtc, long SourceTicks, string Version, string Error);

    private static readonly int[] BackoffDays = [1, 3, 7, 30];
    private static readonly string CurrentVersion =
        typeof(FailureStore).Assembly.GetName().Version?.ToString() ?? "0";

    private readonly object _lock = new();
    private string? _path;
    private Dictionary<Guid, Entry> _entries = new();

    /// <summary>Whether a failure is on record for this item.</summary>
    public bool Has(string cacheRoot, Guid itemId)
    {
        lock (_lock)
        {
            Load(cacheRoot);
            return _entries.ContainsKey(itemId);
        }
    }

    /// <summary>When this item may be tried again, or null if it may be tried now.</summary>
    public DateTime? RetryAfter(string cacheRoot, Guid itemId, long sourceTicks, DateTime nowUtc)
    {
        lock (_lock)
        {
            Load(cacheRoot);
            if (!_entries.TryGetValue(itemId, out var e)) return null;
            if (e.SourceTicks != sourceTicks || !string.Equals(e.Version, CurrentVersion, StringComparison.Ordinal))
            {
                _entries.Remove(itemId);
                Save();
                return null;
            }
            var until = e.LastUtc.AddDays(BackoffDays[Math.Min(e.Count, BackoffDays.Length) - 1]);
            return until > nowUtc ? until : null;
        }
    }

    public void RecordFailure(string cacheRoot, Guid itemId, long sourceTicks, string error, DateTime nowUtc)
    {
        lock (_lock)
        {
            Load(cacheRoot);
            var count = _entries.TryGetValue(itemId, out var e)
                && e.SourceTicks == sourceTicks && string.Equals(e.Version, CurrentVersion, StringComparison.Ordinal)
                ? e.Count + 1
                : 1;
            if (error.Length > 400) error = error[^400..];
            _entries[itemId] = new Entry(count, nowUtc, sourceTicks, CurrentVersion, error);
            Save();
        }
    }

    public void Clear(string cacheRoot, Guid itemId)
    {
        lock (_lock)
        {
            Load(cacheRoot);
            if (_entries.Remove(itemId)) Save();
        }
    }

    /// <summary>Drop records for items that no longer exist.</summary>
    public void RemoveWhere(string cacheRoot, Func<Guid, bool> gone)
    {
        lock (_lock)
        {
            Load(cacheRoot);
            var remove = new List<Guid>();
            foreach (var id in _entries.Keys)
            {
                if (gone(id)) remove.Add(id);
            }
            if (remove.Count == 0) return;
            foreach (var id in remove) _entries.Remove(id);
            Save();
        }
    }

    private void Load(string cacheRoot)
    {
        var path = Path.Combine(cacheRoot, "failures.json");
        if (string.Equals(path, _path, StringComparison.Ordinal)) return;
        _path = path;
        _entries = new();
        try
        {
            if (File.Exists(path))
            {
                _entries = JsonSerializer.Deserialize<Dictionary<Guid, Entry>>(File.ReadAllText(path)) ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file only costs the memory of past failures.
            _entries = new();
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the in-memory copy still applies until restart.
        }
    }
}
