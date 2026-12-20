using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;

public sealed record LyricLine(double TimeSeconds, string Text);

public sealed record LyricWindow(string Previous, string Current, string Next);

public sealed class LyricsEngine : IDisposable
{
    private readonly HttpClient _http = new();
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception, string>? _logWarn;
    private List<LyricLine> _lines = [];
    private string _currentTrackKey = string.Empty;
    private long _retryAfterTick;

    public LyricsEngine(
        string? userAgent = null,
        Action<string>? logInfo = null,
        Action<Exception, string>? logWarn = null)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;

        if (string.IsNullOrWhiteSpace(userAgent) ||
            !_http.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd("YtmSyncedLyrics/1.0");
        }
    }

    public async Task LoadTrackAsync(string rawTitle, string rawArtist)
    {
        string title = rawTitle.Trim();
        string artist = rawArtist.Trim();
        string trackKey = $"{artist}|{title}";

        if (trackKey == _currentTrackKey && Environment.TickCount64 >= _retryAfterTick)
            return;

        if (trackKey == _currentTrackKey && _lines.Count > 0)
            return;

        _currentTrackKey = trackKey;
        _retryAfterTick = long.MaxValue;
        _lines = [];

        string cleanTitle = CleanYouTubeTitle(title);
        string cleanArtist = artist.Replace(" - Topic", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        string[] queries = !cleanTitle.Contains('-') && !string.IsNullOrWhiteSpace(cleanArtist)
            ? [$"{cleanArtist} {cleanTitle}", cleanTitle]
            : [cleanTitle, $"{cleanArtist} {cleanTitle}".Trim()];

        try
        {
            foreach (var query in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var found = await QueryLrclibAsync(query);
                if (found.Count > 0)
                {
                    _lines = found;
                    _logInfo?.Invoke($"Loaded {found.Count} synced lyric line(s) for '{title}' (query: '{query}').");
                    return;
                }
            }

            _logInfo?.Invoke($"No synced lyrics found on LRCLIB for '{title}' by '{artist}'.");
        }
        catch (Exception ex)
        {
            _retryAfterTick = Environment.TickCount64 + 15000;
            _logWarn?.Invoke(ex, $"LRCLIB lookup failed for '{title}'.");
        }
    }

    private async Task<List<LyricLine>> QueryLrclibAsync(string query)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
        string json = await _http.GetStringAsync(url);
        using var doc = JsonDocument.Parse(json);

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("syncedLyrics", out var syncedProp) &&
                syncedProp.ValueKind == JsonValueKind.String)
            {
                string lrc = syncedProp.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(lrc))
                {
                    var parsed = ParseLrc(lrc);
                    if (parsed.Count > 0)
                        return parsed;
                }
            }
        }

        return [];
    }

    public LyricWindow GetWindowAt(double currentTimeSeconds)
    {
        var lines = _lines;
        if (lines.Count == 0)
            return new LyricWindow(string.Empty, "No synced lyrics found", string.Empty);

        int activeIndex = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].TimeSeconds <= currentTimeSeconds)
                activeIndex = i;
            else
                break;
        }

        if (activeIndex == -1)
            return new LyricWindow(string.Empty, "♪ ...", lines[0].Text);

        string prev = activeIndex > 0 ? lines[activeIndex - 1].Text : string.Empty;
        string curr = lines[activeIndex].Text;
        string next = activeIndex + 1 < lines.Count ? lines[activeIndex + 1].Text : string.Empty;

        return new LyricWindow(prev, curr, next);
    }

    private static string CleanYouTubeTitle(string title)
    {
        string clean = Regex.Replace(
            title,
            @"[\(\[].*?(official|video|audio|lyrics|hd|4k|mv|remastered|visualizer).*?[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase);
        return Regex.Replace(clean, @"\s+", " ").Trim();
    }

    private static List<LyricLine> ParseLrc(string lrcContent)
    {
        var result = new List<LyricLine>();
        var regex = new Regex(@"\[(\d+):(\d+(?:\.\d+)?)\](.*)");

        foreach (var rawLine in lrcContent.Split('\n'))
        {
            var match = regex.Match(rawLine.Trim());
            if (!match.Success) continue;

            double minutes = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            double seconds = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            string text = match.Groups[3].Value.Trim();

            if (!string.IsNullOrEmpty(text))
                result.Add(new LyricLine((minutes * 60) + seconds, text));
        }

        return result.OrderBy(l => l.TimeSeconds).ToList();
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}