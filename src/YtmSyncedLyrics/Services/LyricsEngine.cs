using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;

public sealed record LyricLine(double TimeSeconds, string Text);

public sealed record LyricWindow(string Previous, string Current, string Next);

public sealed class LyricsEngine : IDisposable
{
    private const int MaxCacheEntries = 50;
    private const long MissCacheTtlMs = 30 * 60 * 1000L; // Re-check missing tracks after 30 minutes
    private const double MaxLrcOffsetMs = 15_000.0;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex TitleNoiseRegex = new(
        @"(?:\([^)]*\b(?:official|video|audio|lyrics|lyric|hd|4k|mv|remastered|remaster|visualizer)\b[^)]*\)|\[[^\]]*\b(?:official|video|audio|lyrics|lyric|hd|4k|mv|remastered|remaster|visualizer)\b[^\]]*\])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TrailingNoiseRegex = new(
        @"\s*[\-|]\s*official\s+(?:music\s+)?(?:video|audio|lyric(?:s)?\s+video|visualizer)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FeaturingRegex = new(
        @"(?:\s*[\(\[]\s*(?:feat|ft)\.?\s+[^\)\]]+[\)\]]|\s+(?:feat|ft)\.?\s+.+$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex LrcOffsetRegex = new(@"^\[offset\s*:\s*([+-]?\d+)\s*\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex LrcLineRegex = new(@"^((?:\[\d+:\d+(?:\.\d+)?\]\s*)+)(.*)$", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex LrcTimestampRegex = new(@"\[(\d+):(\d+(?:\.\d+)?)\]", RegexOptions.Compiled, RegexTimeout);

    private static readonly TrackCacheEntry EmptyInitialEntry = new([], TrackStatus.NotFound, 0, 0, 0);
    private static readonly TrackCacheEntry LoadingEntry = new([], TrackStatus.Loading, 0, 0, 0);

    private readonly HttpClient _http;
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception, string>? _logWarn;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, TrackCacheEntry> _cache = new(StringComparer.Ordinal);

    private string _currentTrackKey = string.Empty;
    private TrackCacheEntry _currentEntry = EmptyInitialEntry;
    private int _disposed;

    public LyricsEngine(
        string? userAgent = null,
        Action<string>? logInfo = null,
        Action<Exception, string>? logWarn = null)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(6)
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        if (string.IsNullOrWhiteSpace(userAgent) ||
            !_http.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd("YtmSyncedLyrics/1.0");
        }
    }

    public async Task LoadTrackAsync(
        string rawTitle,
        string rawArtist,
        double? durationSeconds = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string title = (rawTitle ?? string.Empty).Trim();
        string artist = (rawArtist ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(title))
            return;

        string trackKey = $"{artist.ToLowerInvariant()}|{title.ToLowerInvariant()}";
        long now = Environment.TickCount64;
        int priorFailures = 0;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(trackKey, out var cached))
            {
                bool cacheStillValid = cached.Status switch
                {
                    TrackStatus.Found => true,
                    TrackStatus.NotFound or TrackStatus.Instrumental => now < cached.ExpiresOrRetryAtTick,
                    TrackStatus.TransientError => now < cached.ExpiresOrRetryAtTick,
                    _ => false
                };

                if (cacheStillValid)
                {
                    _cache[trackKey] = cached with { LastAccessTick = now };
                    _currentTrackKey = trackKey;
                    _currentEntry = cached;
                    return;
                }

                priorFailures = cached.FailureCount;
            }

            if (!string.Equals(_currentTrackKey, trackKey, StringComparison.Ordinal))
            {
                _currentTrackKey = trackKey;
                _currentEntry = LoadingEntry;
            }
        }

        string cleanTitle = CleanYouTubeTitle(title);
        string titleNoFeat = StripFeaturing(cleanTitle);
        string cleanArtist = artist.Replace(" - Topic", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        var queryCandidates = new List<string>();
        if (!cleanTitle.Contains(" - ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(cleanArtist))
        {
            queryCandidates.Add($"{cleanArtist} {cleanTitle}");
            queryCandidates.Add(cleanTitle);
        }
        else
        {
            queryCandidates.Add(cleanTitle);
            if (!string.IsNullOrWhiteSpace(cleanArtist))
                queryCandidates.Add($"{cleanArtist} {cleanTitle}");
        }

        if (!string.IsNullOrWhiteSpace(titleNoFeat) && !string.Equals(titleNoFeat, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(cleanArtist))
                queryCandidates.Add($"{cleanArtist} {titleNoFeat}");
            queryCandidates.Add(titleNoFeat);
        }

        Exception? lastTransientError = null;
        long? retryAfterMs = null;
        bool sawInstrumental = false;
        bool anyQuerySucceeded = false;

        try
        {
            foreach (var query in queryCandidates
                         .Where(q => !string.IsNullOrWhiteSpace(q))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var result = await QueryLrclibAsync(query, cleanTitle, cleanArtist, durationSeconds, ct);
                    anyQuerySucceeded = true;

                    if (result.Lines.Count > 0)
                    {
                        var foundEntry = new TrackCacheEntry(result.Lines, TrackStatus.Found, 0, 0, Environment.TickCount64);
                        StoreEntry(trackKey, foundEntry);
                        _logInfo?.Invoke($"Loaded {result.Lines.Count} synced lyric line(s) for '{title}' (query: '{query}').");
                        return;
                    }

                    if (result.IsInstrumentalMatch)
                        sawInstrumental = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    anyQuerySucceeded = true;
                }
                catch (LrclibRateLimitException ex)
                {
                    lastTransientError = ex;
                    retryAfterMs = ex.RetryAfterMs;
                    break; // Stop sending more queries while rate-limited
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ObjectDisposedException)
                {
                    lastTransientError = ex;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_cacheLock)
            {
                if (string.Equals(_currentTrackKey, trackKey, StringComparison.Ordinal) &&
                    _currentEntry.Status == TrackStatus.Loading)
                {
                    _currentTrackKey = string.Empty;
                    _currentEntry = EmptyInitialEntry;
                }
            }
            throw;
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!anyQuerySucceeded && lastTransientError != null)
        {
            int failureCount = Math.Min(priorFailures + 1, 10);
            long defaultBackoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(failureCount - 1, 3))); // 15s -> 30s -> 60s -> 120s
            long backoffMs = retryAfterMs.HasValue
                ? Math.Clamp(retryAfterMs.Value, 15_000L, 300_000L)
                : defaultBackoffMs;

            var retryEntry = new TrackCacheEntry([], TrackStatus.TransientError, Environment.TickCount64 + backoffMs, failureCount, Environment.TickCount64);
            StoreEntry(trackKey, retryEntry);
            _logWarn?.Invoke(lastTransientError, $"LRCLIB lookup failed for '{title}'; retrying in {backoffMs / 1000}s.");
            return;
        }

        var missStatus = sawInstrumental ? TrackStatus.Instrumental : TrackStatus.NotFound;
        var missEntry = new TrackCacheEntry([], missStatus, Environment.TickCount64 + MissCacheTtlMs, 0, Environment.TickCount64);
        StoreEntry(trackKey, missEntry);
        _logInfo?.Invoke(sawInstrumental
            ? $"Track '{title}' by '{artist}' is marked instrumental on LRCLIB."
            : $"No synced lyrics found on LRCLIB for '{title}' by '{artist}'.");
    }

    private void StoreEntry(string trackKey, TrackCacheEntry entry)
    {
        lock (_cacheLock)
        {
            _cache[trackKey] = entry;
            _currentTrackKey = trackKey;
            _currentEntry = entry;

            while (_cache.Count > MaxCacheEntries)
            {
                string? oldestKey = null;
                long oldestTick = long.MaxValue;
                foreach (var kvp in _cache)
                {
                    if (!string.Equals(kvp.Key, trackKey, StringComparison.Ordinal) &&
                        kvp.Value.LastAccessTick < oldestTick)
                    {
                        oldestTick = kvp.Value.LastAccessTick;
                        oldestKey = kvp.Key;
                    }
                }

                if (oldestKey == null)
                    break;

                _cache.Remove(oldestKey);
            }
        }
    }

    private async Task<QueryResult> QueryLrclibAsync(
        string query,
        string cleanTitle,
        string cleanArtist,
        double? durationSeconds,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            long? retryAfterMs = ParseRetryAfterMs(resp);
            throw new LrclibRateLimitException(retryAfterMs);
        }

        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);

        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return new QueryResult([], false);

        List<LyricLine>? bestLines = null;
        int bestScore = int.MinValue;
        bool foundInstrumental = false;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string candidateTitle = GetStringProperty(item, "trackName");
            string candidateArtist = GetStringProperty(item, "artistName");
            double? candidateDuration = GetDoubleProperty(item, "duration");
            bool isInstrumental = item.TryGetProperty("instrumental", out var instProp) && instProp.ValueKind == JsonValueKind.True;

            int score = ScoreCandidate(cleanTitle, cleanArtist, durationSeconds, candidateTitle, candidateArtist, candidateDuration);

            if (isInstrumental && score >= 25)
                foundInstrumental = true;

            string lrc = GetStringProperty(item, "syncedLyrics");
            if (string.IsNullOrWhiteSpace(lrc))
                continue;

            var parsed = ParseLrc(lrc);
            if (parsed.Count == 0)
                continue;

            if (score > bestScore)
            {
                bestScore = score;
                bestLines = parsed;
            }
        }

        return new QueryResult(bestLines ?? [], bestLines == null && foundInstrumental);
    }

    private static int ScoreCandidate(
        string targetTitle,
        string targetArtist,
        double? targetDuration,
        string candidateTitle,
        string candidateArtist,
        double? candidateDuration)
    {
        int score = 0;

        if (targetDuration is > 0 && candidateDuration is > 0)
        {
            double diff = Math.Abs(candidateDuration.Value - targetDuration.Value);
            if (diff <= 2.0) score += 50;
            else if (diff <= 5.0) score += 30;
            else if (diff <= 15.0) score += 10;
            else if (diff > 30.0) score -= 20;
        }

        if (!string.IsNullOrWhiteSpace(targetTitle) && !string.IsNullOrWhiteSpace(candidateTitle))
        {
            if (string.Equals(candidateTitle, targetTitle, StringComparison.OrdinalIgnoreCase))
                score += 25;
            else if (candidateTitle.Contains(targetTitle, StringComparison.OrdinalIgnoreCase) ||
                     targetTitle.Contains(candidateTitle, StringComparison.OrdinalIgnoreCase))
                score += 10;
        }

        if (!string.IsNullOrWhiteSpace(targetArtist) && !string.IsNullOrWhiteSpace(candidateArtist))
        {
            if (string.Equals(candidateArtist, targetArtist, StringComparison.OrdinalIgnoreCase))
                score += 20;
            else if (candidateArtist.Contains(targetArtist, StringComparison.OrdinalIgnoreCase) ||
                     targetArtist.Contains(candidateArtist, StringComparison.OrdinalIgnoreCase))
                score += 10;
        }

        return score;
    }

    private static long? ParseRetryAfterMs(HttpResponseMessage resp)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter == null)
            return null;

        if (retryAfter.Delta.HasValue)
            return (long)Math.Max(0, retryAfter.Delta.Value.TotalMilliseconds);

        if (retryAfter.Date.HasValue)
            return (long)Math.Max(0, (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds);

        return null;
    }

    private static string GetStringProperty(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static double? GetDoubleProperty(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) &&
           prop.ValueKind == JsonValueKind.Number &&
           prop.TryGetDouble(out double value) &&
           double.IsFinite(value)
            ? value
            : null;

    public LyricWindow GetWindowAt(double currentTimeSeconds)
    {
        TrackCacheEntry entry;
        lock (_cacheLock)
        {
            entry = _currentEntry;
        }

        if (entry.Lines.Count == 0)
        {
            string message = entry.Status switch
            {
                TrackStatus.Loading => "Loading lyrics...",
                TrackStatus.Instrumental => "♪ Instrumental",
                TrackStatus.TransientError => "Lyrics unavailable — retrying...",
                _ => "No synced lyrics found"
            };
            return new LyricWindow(string.Empty, message, string.Empty);
        }

        double time = double.IsFinite(currentTimeSeconds) ? Math.Max(0, currentTimeSeconds) : 0;
        var lines = entry.Lines;

        int activeIndex = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].TimeSeconds <= time)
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
        try
        {
            string clean = TitleNoiseRegex.Replace(title, string.Empty);
            clean = TrailingNoiseRegex.Replace(clean, string.Empty);
            return MultiSpaceRegex.Replace(clean, " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return title.Trim();
        }
    }

    private static string StripFeaturing(string title)
    {
        try
        {
            string clean = FeaturingRegex.Replace(title, string.Empty);
            return MultiSpaceRegex.Replace(clean, " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return title.Trim();
        }
    }

    private static List<LyricLine> ParseLrc(string lrcContent)
    {
        var result = new List<LyricLine>();
        double offsetSeconds = 0.0;

        foreach (var rawLine in lrcContent.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            try
            {
                var offsetMatch = LrcOffsetRegex.Match(trimmed);
                if (offsetMatch.Success)
                {
                    if (double.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out double offsetMs))
                    {
                        offsetSeconds = Math.Clamp(offsetMs, -MaxLrcOffsetMs, MaxLrcOffsetMs) / 1000.0;
                    }
                    continue;
                }

                var lineMatch = LrcLineRegex.Match(trimmed);
                if (!lineMatch.Success)
                    continue;

                string text = lineMatch.Groups[2].Value.Trim();
                if (string.IsNullOrEmpty(text))
                    continue;

                foreach (Match timeMatch in LrcTimestampRegex.Matches(lineMatch.Groups[1].Value))
                {
                    if (double.TryParse(timeMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes) &&
                        double.TryParse(timeMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                    {
                        double timestamp = Math.Max(0, (minutes * 60) + seconds - offsetSeconds);
                        if (double.IsFinite(timestamp))
                            result.Add(new LyricLine(timestamp, text));
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip pathological line without failing the entire track
            }
        }

        return result.OrderBy(l => l.TimeSeconds).ToList();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _http.Dispose();
    }

    private enum TrackStatus
    {
        Loading,
        Found,
        NotFound,
        Instrumental,
        TransientError
    }

    private sealed record TrackCacheEntry(
        List<LyricLine> Lines,
        TrackStatus Status,
        long ExpiresOrRetryAtTick,
        int FailureCount,
        long LastAccessTick
    );

    private sealed record QueryResult(List<LyricLine> Lines, bool IsInstrumentalMatch);

    private sealed class LrclibRateLimitException(long? retryAfterMs) : HttpRequestException("LRCLIB returned HTTP 429 Too Many Requests.", null, HttpStatusCode.TooManyRequests)
    {
        public long? RetryAfterMs { get; } = retryAfterMs;
    }
}