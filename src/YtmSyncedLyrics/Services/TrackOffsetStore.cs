using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace YtmSyncedLyrics.Services;

public sealed class TrackOffsetStore
{
    public const int MaxEntries = 500;
    private const int MaxFileBytes = 512 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly object _lock = new();
    private readonly string? _filePath;
    private readonly Action<Exception?, string>? _logWarn;
    private readonly Dictionary<string, SavedOffsetEntry> _entries = new(StringComparer.Ordinal);

    public TrackOffsetStore(string? dataDirectory = null, Action<Exception?, string>? logWarn = null)
    {
        _logWarn = logWarn;
        _filePath = ResolveStorePath(dataDirectory, logWarn);
        LoadFromDisk();
    }

    public static string BuildTrackKey(string? title, string? artist)
    {
        string normTitle = LyricMatcher.Normalize(title);
        if (normTitle.Length == 0)
            return string.Empty;

        string normArtist = LyricMatcher.Normalize(artist);
        return $"{normArtist}|{normTitle}";
    }

    public bool TryGetOffset(string? title, string? artist, out double offsetSeconds)
        => TryGetOffsetByKey(BuildTrackKey(title, artist), out offsetSeconds);

    public bool TryGetOffsetByKey(string trackKey, out double offsetSeconds)
    {
        offsetSeconds = 0.0;
        if (string.IsNullOrEmpty(trackKey))
            return false;

        lock (_lock)
        {
            if (!_entries.TryGetValue(trackKey, out var entry))
                return false;

            entry.LastUsedUtcTicks = DateTime.UtcNow.Ticks;
            offsetSeconds = PluginSettingsHelper.NormalizeOffsetSeconds(entry.OffsetSeconds);
            return true;
        }
    }

    public void SetOffset(string? title, string? artist, double offsetSeconds)
        => SetOffsetByKey(BuildTrackKey(title, artist), offsetSeconds);

    public void SetOffsetByKey(string trackKey, double offsetSeconds)
    {
        if (string.IsNullOrEmpty(trackKey))
            return;

        double normalized = PluginSettingsHelper.NormalizeOffsetSeconds(offsetSeconds);
        if (Math.Abs(normalized) < 0.005)
        {
            RemoveOffsetByKey(trackKey);
            return;
        }

        lock (_lock)
        {
            _entries[trackKey] = new SavedOffsetEntry
            {
                OffsetSeconds = Math.Round(normalized, 2, MidpointRounding.AwayFromZero),
                LastUsedUtcTicks = DateTime.UtcNow.Ticks
            };

            PruneLocked();
            SaveToDiskLocked();
        }
    }

    public void RemoveOffset(string? title, string? artist)
        => RemoveOffsetByKey(BuildTrackKey(title, artist));

    public void RemoveOffsetByKey(string trackKey)
    {
        if (string.IsNullOrEmpty(trackKey))
            return;

        lock (_lock)
        {
            if (_entries.Remove(trackKey))
                SaveToDiskLocked();
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    private void PruneLocked()
    {
        if (_entries.Count <= MaxEntries)
            return;

        int toRemove = _entries.Count - MaxEntries;
        var oldestKeys = _entries
            .OrderBy(static kvp => kvp.Value.LastUsedUtcTicks)
            .Take(toRemove)
            .Select(static kvp => kvp.Key)
            .ToList();

        foreach (string key in oldestKeys)
            _entries.Remove(key);
    }

    private void LoadFromDisk()
    {
        if (_filePath == null)
            return;

        lock (_lock)
        {
            try
            {
                if (!File.Exists(_filePath))
                    return;

                var info = new FileInfo(_filePath);
                if (info.Length > MaxFileBytes)
                {
                    _logWarn?.Invoke(null, "Saved track offsets file exceeded size limit and was ignored.");
                    return;
                }

                string json = File.ReadAllText(_filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, SavedOffsetEntry>>(json);
                if (loaded == null)
                    return;

                foreach (var kvp in loaded)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value == null)
                        continue;

                    double clamped = PluginSettingsHelper.NormalizeOffsetSeconds(kvp.Value.OffsetSeconds);
                    if (Math.Abs(clamped) < 0.005)
                        continue;

                    _entries[kvp.Key] = new SavedOffsetEntry
                    {
                        OffsetSeconds = Math.Round(clamped, 2, MidpointRounding.AwayFromZero),
                        LastUsedUtcTicks = kvp.Value.LastUsedUtcTicks
                    };
                }

                PruneLocked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logWarn?.Invoke(ex, "Failed to load saved per-track lyric offsets.");
            }
        }
    }

    private void SaveToDiskLocked()
    {
        if (_filePath == null)
            return;

        string? tempPath = null;
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(_entries, JsonOptions);
            tempPath = Path.Combine(dir ?? ".", $".track-offsets.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, _filePath, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logWarn?.Invoke(ex, "Failed to persist per-track lyric offsets.");
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }
        }
    }

    private static string? ResolveStorePath(string? dataDirectory, Action<Exception?, string>? logWarn)
    {
        string? root = PluginSettingsHelper.ResolvePluginDataDirectory(dataDirectory, logWarn);
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, "track-offsets.json");
    }

    private sealed class SavedOffsetEntry
    {
        public double OffsetSeconds { get; set; }
        public long LastUsedUtcTicks { get; set; }
    }
}
