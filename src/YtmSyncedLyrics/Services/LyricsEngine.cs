using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;

public sealed record LyricLine(double TimeSeconds, string Text);

public sealed record LyricWindow(string Previous, string Current, string Next);

public static partial class LyricMatcher
{
    public const double MinAcceptedScore = 65.0;
    public const double MaxDurationDiffSeconds = 10.0;
    public const double MinTitleSimilarity = 0.70;
    public const double MinArtistSimilarity = 0.60;

    // Stricter gates for the final broad q= fallback to avoid matching wrong songs or covers
    public const double MinBroadAcceptedScore = 85.0;
    public const double MaxBroadDurationDiffSeconds = 6.0;
    public const double MinBroadTitleSimilarity = 0.85;
    public const double MinBroadArtistSimilarity = 0.75;
    public const double MaxEmbeddedArtistDurationDiffSeconds = 3.0;
    public const double MinEmbeddedRemainderTitleSimilarity = 0.90;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly string[][] HardVersionTagGroups =
    [
        ["live"],
        ["acoustic"],
        ["remix"],
        ["slowed"],
        ["sped up", "speed up"],
        ["nightcore"],
        ["cover"],
        ["karaoke"],
        ["demo"],
        ["instrumental"],
        ["unplugged"],
        ["orchestral"],
        ["reprise"],
        ["a cappella", "acapella"],
        ["mashup"]
    ];

    private static readonly string[] SoftVersionTags =
    [
        "radio edit",
        "extended"
    ];

    private static readonly string[] TributeArtistIndicators =
    [
        "tribute",
        "karaoke",
        "cover band",
        "made famous",
        "originally performed",
        "soundalike",
        "backing track"
    ];

    // Guarded with a negative lookahead so groups like "(Live - 2011 Remaster)" or "(Official Live Video)" are kept intact.
    private static readonly Regex VideoNoiseParenRegex = new(
        @"\s*(?:\((?![^\)]*\b(?:live|acoustic|remix|slowed|sped\s*up|speed\s*up|nightcore|cover|karaoke|demo|instrumental|unplugged|orchestral|reprise|radio\s*edit|extended|a\s*cappella|acapella|mashup)\b)[^\)]*\b(?:official|music\s+video|lyric(?:s)?\s+video|with\s+lyrics|lyrics|lyric|visualizer|audio\s+only|audio|video|hd|4k|hq|mv|remastered|remaster|clean(?:\s+version)?|explicit)\b[^\)]*\)|\[(?![^\]]*\b(?:live|acoustic|remix|slowed|sped\s*up|speed\s*up|nightcore|cover|karaoke|demo|instrumental|unplugged|orchestral|reprise|radio\s*edit|extended|a\s*cappella|acapella|mashup)\b)[^\]]*\b(?:official|music\s+video|lyric(?:s)?\s+video|with\s+lyrics|lyrics|lyric|visualizer|audio\s+only|audio|video|hd|4k|hq|mv|remastered|remaster|clean(?:\s+version)?|explicit)\b[^\]]*\])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TrailingNoiseRegex = new(
        @"\s*[\-|–—]\s*(?:official\s+(?:music\s+)?(?:video|audio|lyric(?:s)?\s+video|visualizer)|lyric(?:s)?\s+video|lyrics|visualizer)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FeaturingRegex = new(
        @"(?:\s*[\(\[]\s*(?:feat|ft|featuring)\.?\s+[^\)\]]+[\)\]]|\s+(?:feat|ft|featuring)\.?\s+.+$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ArtistNoiseRegex = new(
        @"(?:\s*-\s*topic|\s+vevo|\s+official)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CamelVevoRegex = new(
        @"(?<=[\p{Ll}\d])VEVO\s*$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CollabSplitRegex = new(
        @"\s*(?:,|;|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b)\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex RemasterSuffixRegex = new(
        @"\b(?:\d{4}\s+remaster(?:ed)?|remaster(?:ed)?\s+\d{4}|remaster(?:ed)?\s+version|remaster(?:ed)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ParenOrBracketRegex = new(
        @"[\(\[][^\)\]]*[\)\]]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SpacedDashSplitRegex = new(
        @"^(?<left>.{2,80}?)\s+[\-–—]\s+(?<right>.{2,})$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnspacedDashSplitRegex = new(
        @"^(?<left>[^\-–—]{2,60}?)\s*[\-–—]\s*(?<right>[^\-–—]{2,})$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled, RegexTimeout);

    public static string CleanTitleForQuery(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return string.Empty;

        try
        {
            string current = rawTitle.Trim();
            string prev;
            do
            {
                prev = current;
                current = VideoNoiseParenRegex.Replace(current, string.Empty);
                current = TrailingNoiseRegex.Replace(current, string.Empty);
                current = MultiSpaceRegex.Replace(current, " ").Trim();
            } while (!string.Equals(current, prev, StringComparison.Ordinal));

            return current;
        }
        catch (RegexMatchTimeoutException)
        {
            return rawTitle.Trim();
        }
    }

    public static string StripFeaturing(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        try
        {
            string cleaned = FeaturingRegex.Replace(title, string.Empty);
            return MultiSpaceRegex.Replace(cleaned, " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return title.Trim();
        }
    }

    public static string CleanArtistForQuery(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist))
            return string.Empty;

        try
        {
            string cleaned = rawArtist.Trim();
            cleaned = ArtistNoiseRegex.Replace(cleaned, string.Empty).Trim();
            cleaned = CamelVevoRegex.Replace(cleaned, string.Empty).Trim();
            cleaned = FeaturingRegex.Replace(cleaned, string.Empty).Trim();
            return MultiSpaceRegex.Replace(cleaned, " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return rawArtist.Trim();
        }
    }

    public static string ExtractPrimaryArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return string.Empty;

        try
        {
            string[] parts = CollabSplitRegex.Split(artist.Trim());
            if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
                return CleanArtistForQuery(parts[0]);

            return CleanArtistForQuery(artist);
        }
        catch (RegexMatchTimeoutException)
        {
            return CleanArtistForQuery(artist);
        }
    }

    public static bool HasCollabSeparator(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return false;

        try
        {
            return CollabSplitRegex.IsMatch(artist);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Splits UGC titles like "Artist - Song" or "Perry Como-Magic Moments" into (artist, title).
    /// Avoids splitting single hyphenated words/band names such as "Anti-Hero", "Blink-182", or "Self-Control (Live)".
    /// </summary>
    public static bool TrySplitArtistTitle(
        string cleanedTitle,
        out string artist,
        out string title,
        out bool isSpacedSeparator)
    {
        artist = string.Empty;
        title = string.Empty;
        isSpacedSeparator = false;

        if (string.IsNullOrWhiteSpace(cleanedTitle))
            return false;

        try
        {
            var spaced = SpacedDashSplitRegex.Match(cleanedTitle.Trim());
            if (spaced.Success)
            {
                string left = CleanArtistForQuery(spaced.Groups["left"].Value);
                string right = CleanTitleForQuery(spaced.Groups["right"].Value);
                if (left.Length >= 2 && right.Length >= 2)
                {
                    artist = left;
                    title = right;
                    isSpacedSeparator = true;
                    return true;
                }
            }

            var unspaced = UnspacedDashSplitRegex.Match(cleanedTitle.Trim());
            if (unspaced.Success)
            {
                string rawLeft = unspaced.Groups["left"].Value.Trim();
                string rawRight = unspaced.Groups["right"].Value.Trim();

                // Strip parentheticals when checking word count so "Self-Control (Live)" is not split
                string coreLeft = ParenOrBracketRegex.Replace(rawLeft, string.Empty).Trim();
                string coreRight = ParenOrBracketRegex.Replace(rawRight, string.Empty).Trim();

                bool looksLikeMultiWordPair = coreLeft.Contains(' ') || coreRight.Contains(' ');
                bool rightIsPureDigits = coreRight.Length > 0 && coreRight.All(char.IsDigit);

                if (looksLikeMultiWordPair && !rightIsPureDigits && coreLeft.Length >= 2 && coreRight.Length >= 2)
                {
                    string left = CleanArtistForQuery(rawLeft);
                    string right = CleanTitleForQuery(rawRight);
                    if (left.Length >= 2 && right.Length >= 2)
                    {
                        artist = left;
                        title = right;
                        isSpacedSeparator = false;
                        return true;
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        return false;
    }

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string form = input.Normalize(NormalizationForm.FormKD)
            .Replace('’', '\'')
            .Replace('‘', '\'')
            .Replace('`', '\'')
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace("&", " and ", StringComparison.Ordinal)
            .ToLowerInvariant();

        var sb = new StringBuilder(form.Length);
        bool prevSpace = true;

        foreach (char c in form)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    public static double TokenSimilarity(string a, string b)
    {
        string na = Normalize(a);
        string nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0)
            return 0.0;

        if (string.Equals(na, nb, StringComparison.Ordinal))
            return 1.0;

        var ta = na.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var tb = nb.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        int intersect = ta.Count(tok => tb.Contains(tok));
        int union = ta.Count + tb.Count - intersect;
        double jaccard = union == 0 ? 0.0 : (double)intersect / union;

        double contain = (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal))
            ? (double)Math.Min(na.Length, nb.Length) / Math.Max(na.Length, nb.Length)
            : 0.0;

        // Avoid letting 1-char edits on short titles (e.g., "Star" vs "Stay") pass via Levenshtein
        double lev = Math.Max(na.Length, nb.Length) >= 6
            ? LevenshteinRatio(na, nb)
            : 0.0;

        return Math.Max(jaccard, Math.Max(lev, contain * 0.95));
    }

    public static double ScoreCandidate(
        string queryTitle,
        string queryArtist,
        string? queryAlbum,
        double? queryDurationSeconds,
        string candidateTitle,
        string candidateArtist,
        string? candidateAlbum,
        double? candidateDurationSeconds,
        bool hasSyncedLyrics,
        bool isInstrumental,
        string? versionTagSourceTitle = null)
    {
        double durDiff = queryDurationSeconds is > 1.0 && candidateDurationSeconds is > 1.0
            ? Math.Abs(candidateDurationSeconds.Value - queryDurationSeconds.Value)
            : double.NaN;

        if (!double.IsNaN(durDiff) && durDiff > MaxDurationDiffSeconds)
            return double.NegativeInfinity;

        string tagSource = string.IsNullOrWhiteSpace(versionTagSourceTitle) ? queryTitle : versionTagSourceTitle;
        string paddedQTag = $" {Normalize(tagSource)} ";
        string paddedCTag = $" {Normalize(candidateTitle)} ";
        bool queryHasInstrumentalTag = ContainsPhrase(paddedQTag, "instrumental");

        if (HasVersionTagMismatch(paddedQTag, paddedCTag, isInstrumental, hardRejectSoftTags: false, out double softVersionPenalty))
            return double.NegativeInfinity;

        double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, isInstrumental && queryHasInstrumentalTag);
        if (titleSim < MinTitleSimilarity)
            return double.NegativeInfinity;

        double artistSim = 0.0;
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            artistSim = GetBestArtistSimilarity(queryArtist, candidateArtist);
            if (artistSim < MinArtistSimilarity)
                return double.NegativeInfinity;
        }

        double score = 0.0;
        if (!double.IsNaN(durDiff))
            score += ComputeDurationBonus(durDiff);

        score += titleSim * 35.0;
        score += artistSim * 35.0;
        score -= softVersionPenalty;
        score += ComputeAlbumBonus(queryAlbum, candidateAlbum);

        if (hasSyncedLyrics)
            score += 8.0;
        else if (isInstrumental)
            score += 5.0;

        return score;
    }

    /// <summary>
    /// High-confidence scorer for the final broad q= fallback.
    /// Requires synced lyrics, known duration (within 6s), stricter similarity floors,
    /// and rejects both hard and soft version-tag mismatches to prevent covers from sneaking in.
    /// </summary>
    public static double ScoreBroadCandidate(
        string queryTitle,
        string queryArtist,
        string? queryAlbum,
        double? queryDurationSeconds,
        string candidateTitle,
        string candidateArtist,
        string? candidateAlbum,
        double? candidateDurationSeconds,
        bool hasSyncedLyrics,
        bool isInstrumental,
        string? versionTagSourceTitle = null)
    {
        if (!hasSyncedLyrics)
            return double.NegativeInfinity;

        // Require known duration on both sides before trusting a broad free-text q= result
        if (queryDurationSeconds is not > 1.0 || candidateDurationSeconds is not > 1.0)
            return double.NegativeInfinity;

        double durDiff = Math.Abs(candidateDurationSeconds.Value - queryDurationSeconds.Value);
        if (durDiff > MaxBroadDurationDiffSeconds)
            return double.NegativeInfinity;

        string tagSource = string.IsNullOrWhiteSpace(versionTagSourceTitle) ? queryTitle : versionTagSourceTitle;
        string paddedQTag = $" {Normalize(tagSource)} ";
        string paddedCTag = $" {Normalize(candidateTitle)} ";

        if (HasVersionTagMismatch(paddedQTag, paddedCTag, isInstrumental, hardRejectSoftTags: true, out _))
            return double.NegativeInfinity;

        if (IsRejectedTributeArtist(queryArtist, candidateArtist))
            return double.NegativeInfinity;

        double albumBonus = ComputeAlbumBonus(queryAlbum, candidateAlbum);

        // Path 1: high-confidence direct title + artist match
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, stripInstrumentalFromQuery: false);
            double artistSim = GetBestArtistSimilarity(queryArtist, candidateArtist);

            if (titleSim >= MinBroadTitleSimilarity && artistSim >= MinBroadArtistSimilarity)
            {
                return ComputeDurationBonus(durDiff) + (titleSim * 35.0) + (artistSim * 35.0) + albumBonus + 8.0;
            }
        }

        // Path 2: un-hyphenated UGC upload where the candidate artist appears verbatim inside the title
        // (e.g., "Perry Como Magic Moments" by uploader "yeaaassh") with very tight duration agreement
        if (durDiff <= MaxEmbeddedArtistDurationDiffSeconds &&
            TryMatchEmbeddedArtistTitle(tagSource, candidateTitle, candidateArtist, out double remainderTitleSim))
        {
            return ComputeDurationBonus(durDiff) + (remainderTitleSim * 35.0) + 35.0 + albumBonus + 8.0;
        }

        return double.NegativeInfinity;
    }

    private static bool TryMatchEmbeddedArtistTitle(
        string queryTitle,
        string candidateTitle,
        string candidateArtist,
        out double remainderTitleSim)
    {
        remainderTitleSim = 0.0;

        string normQuery = Normalize(StripRemasterText(StripFeaturing(queryTitle)));
        string normCandTitle = Normalize(StripRemasterText(StripFeaturing(candidateTitle)));
        string normCandArtist = Normalize(candidateArtist);

        if (normQuery.Length == 0 || normCandTitle.Length == 0 || normCandArtist.Length < 4)
            return false;

        string paddedQuery = $" {normQuery} ";
        foreach (string indicator in TributeArtistIndicators)
        {
            if (ContainsPhrase(paddedQuery, indicator))
                return false;
        }

        string paddedArtist = $" {normCandArtist} ";
        int idx = paddedQuery.IndexOf(paddedArtist, StringComparison.Ordinal);
        if (idx < 0)
            return false;

        string remainder = (paddedQuery[..idx] + " " + paddedQuery[(idx + paddedArtist.Length)..]).Trim();
        if (remainder.Length < 2)
            return false;

        remainderTitleSim = TokenSimilarity(remainder, normCandTitle);
        return remainderTitleSim >= MinEmbeddedRemainderTitleSimilarity;
    }

    private static bool HasVersionTagMismatch(
        string paddedQTag,
        string paddedCTag,
        bool isInstrumental,
        bool hardRejectSoftTags,
        out double softPenalty)
    {
        softPenalty = 0.0;

        foreach (var group in HardVersionTagGroups)
        {
            bool isInstGroup = string.Equals(group[0], "instrumental", StringComparison.Ordinal);
            bool qHas = group.Any(tag => ContainsPhrase(paddedQTag, tag));
            bool cHas = group.Any(tag => ContainsPhrase(paddedCTag, tag)) || (isInstGroup && isInstrumental);
            if (qHas != cHas)
                return true;
        }

        foreach (string tag in SoftVersionTags)
        {
            if (ContainsPhrase(paddedQTag, tag) != ContainsPhrase(paddedCTag, tag))
            {
                if (hardRejectSoftTags)
                    return true;

                softPenalty += 25.0;
            }
        }

        return false;
    }

    private static double ComputeTitleSimilarity(string queryTitle, string candidateTitle, bool stripInstrumentalFromQuery)
    {
        string qTitleBase = StripRemasterText(StripFeaturing(queryTitle));
        string cTitleBase = StripRemasterText(StripFeaturing(candidateTitle));

        if (stripInstrumentalFromQuery)
            qTitleBase = qTitleBase.Replace("instrumental", string.Empty, StringComparison.OrdinalIgnoreCase);

        return Math.Max(
            TokenSimilarity(StripRemasterText(queryTitle), StripRemasterText(candidateTitle)),
            TokenSimilarity(qTitleBase, cTitleBase));
    }

    private static double ComputeDurationBonus(double durDiff)
        => durDiff <= 1.0 ? 40.0
         : durDiff <= 2.0 ? 32.0
         : durDiff <= 4.0 ? 20.0
         : durDiff <= 6.0 ? 8.0
         : -10.0;

    private static double ComputeAlbumBonus(string? queryAlbum, string? candidateAlbum)
        => !string.IsNullOrWhiteSpace(queryAlbum) &&
           !string.IsNullOrWhiteSpace(candidateAlbum) &&
           string.Equals(Normalize(queryAlbum), Normalize(candidateAlbum), StringComparison.Ordinal)
            ? 10.0
            : 0.0;

    private static bool IsRejectedTributeArtist(string queryArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist))
            return false;

        string paddedQ = $" {Normalize(queryArtist)} ";
        string paddedC = $" {Normalize(candidateArtist)} ";
        foreach (string indicator in TributeArtistIndicators)
        {
            if (!ContainsPhrase(paddedQ, indicator) && ContainsPhrase(paddedC, indicator))
                return true;
        }

        return false;
    }

    private static double GetBestArtistSimilarity(string queryArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist))
            return 0.0;

        if (IsRejectedTributeArtist(queryArtist, candidateArtist))
            return 0.0;

        double direct = TokenSimilarity(queryArtist, candidateArtist);
        if (direct >= 0.90)
            return direct;

        if (HasCollabSeparator(queryArtist) || HasCollabSeparator(candidateArtist))
        {
            string primaryQ = ExtractPrimaryArtist(queryArtist);
            string primaryC = ExtractPrimaryArtist(candidateArtist);
            if (primaryQ.Length >= 2 && primaryC.Length >= 2)
            {
                double primarySim = TokenSimilarity(primaryQ, primaryC);
                if (primarySim >= 0.85)
                    return Math.Max(direct, primarySim * 0.95);
            }
        }

        return direct;
    }

    private static string StripRemasterText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        try
        {
            return MultiSpaceRegex.Replace(RemasterSuffixRegex.Replace(text, string.Empty), " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static bool ContainsPhrase(string paddedNormalized, string phrase)
        => !string.IsNullOrEmpty(phrase) && paddedNormalized.Contains($" {phrase} ", StringComparison.Ordinal);

    private static double LevenshteinRatio(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
            return 0.0;

        if (string.Equals(a, b, StringComparison.Ordinal))
            return 1.0;

        if (a.Length > 128 || b.Length > 128)
            return 0.0;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        int maxLen = Math.Max(a.Length, b.Length);
        return 1.0 - ((double)prev[b.Length] / maxLen);
    }
}

public sealed class LyricsEngine : IDisposable
{
    private const int MaxCacheEntries = 50;
    private const int MaxStrictRequestsPerTrack = 6;
    private const int MaxBroadRequestsPerTrack = 2;
    private const int InterRequestDelayMs = 250;
    private const long MissCacheTtlMs = 30 * 60 * 1000L; // Re-check missing tracks after 30 minutes
    private const double MaxLrcOffsetMs = 15_000.0;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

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
        : this(userAgent, logInfo, logWarn, httpHandler: null)
    {
    }

    public LyricsEngine(
        string? userAgent,
        Action<string>? logInfo,
        Action<Exception, string>? logWarn,
        HttpMessageHandler? httpHandler)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;

        if (httpHandler != null)
        {
            _http = new HttpClient(httpHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(12)
            };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(8)
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(12)
            };
        }

        if (string.IsNullOrWhiteSpace(userAgent) ||
            !_http.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd("YtmSyncedLyrics/1.0");
        }
    }

    public Task LoadTrackAsync(
        string rawTitle,
        string rawArtist,
        double? durationSeconds = null,
        CancellationToken ct = default)
        => LoadTrackAsync(rawTitle, rawArtist, durationSeconds, rawAlbum: null, ct);

    public async Task LoadTrackAsync(
        string rawTitle,
        string rawArtist,
        double? durationSeconds,
        string? rawAlbum,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string title = (rawTitle ?? string.Empty).Trim();
        string artist = (rawArtist ?? string.Empty).Trim();
        string album = (rawAlbum ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(title))
            return;

        string durBucket = durationSeconds is > 0 && double.IsFinite(durationSeconds.Value)
            ? ((int)Math.Round(durationSeconds.Value)).ToString(CultureInfo.InvariantCulture)
            : "unk";
        string trackKey = $"{artist.ToLowerInvariant()}|{title.ToLowerInvariant()}|{durBucket}";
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

        var (strictPlans, broadPlans) = BuildLookupPlans(title, artist, album);
        var executionSequence = strictPlans
            .Take(MaxStrictRequestsPerTrack)
            .Concat(broadPlans.Take(MaxBroadRequestsPerTrack));

        Exception? lastTransientError = null;
        HttpStatusCode? rateLimitStatus = null;
        long? retryAfterMs = null;
        bool sawInstrumental = false;
        int requestCount = 0;

        try
        {
            foreach (var plan in executionSequence)
            {
                ct.ThrowIfCancellationRequested();

                if (requestCount > 0)
                    await Task.Delay(InterRequestDelayMs, ct);

                requestCount++;

                try
                {
                    var result = plan.Kind switch
                    {
                        LookupKind.ExactGet => await QueryExactGetAsync(plan, durationSeconds, ct),
                        LookupKind.StructuredSearch => await QueryStructuredSearchAsync(plan, durationSeconds, ct),
                        _ => await QueryBroadSearchAsync(plan, durationSeconds, ct)
                    };

                    if (result.Lines.Count > 0)
                    {
                        var foundEntry = new TrackCacheEntry(result.Lines, TrackStatus.Found, 0, 0, Environment.TickCount64);
                        StoreEntry(trackKey, foundEntry);
                        _logInfo?.Invoke(
                            $"Loaded {result.Lines.Count} synced lyric line(s) for '{title}' -> matched '{result.MatchedTitle}' by '{result.MatchedArtist}' (score={result.Score:0.0}, step={plan.Label}).");
                        return;
                    }

                    if (result.IsInstrumentalMatch)
                    {
                        sawInstrumental = true;
                        // Trust an exact /api/get instrumental hit so we do not fall through to a vocal cover
                        if (plan.Kind == LookupKind.ExactGet)
                            break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (LrclibThrottleException ex)
                {
                    lastTransientError = ex;
                    rateLimitStatus = ex.StatusCode;
                    retryAfterMs = ex.RetryAfterMs;
                    break;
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

        if (sawInstrumental)
        {
            var instEntry = new TrackCacheEntry([], TrackStatus.Instrumental, Environment.TickCount64 + MissCacheTtlMs, 0, Environment.TickCount64);
            StoreEntry(trackKey, instEntry);
            _logInfo?.Invoke($"Track '{title}' by '{artist}' is marked instrumental on LRCLIB.");
            return;
        }

        if (lastTransientError != null)
        {
            int failureCount = Math.Min(priorFailures + 1, 10);
            long defaultBackoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(failureCount - 1, 3))); // 15s -> 30s -> 60s -> 120s
            long minBackoffMs = rateLimitStatus == HttpStatusCode.ServiceUnavailable ? 5_000L : 15_000L;
            long backoffMs = retryAfterMs.HasValue
                ? Math.Clamp(retryAfterMs.Value, minBackoffMs, 300_000L)
                : defaultBackoffMs;

            var retryEntry = new TrackCacheEntry([], TrackStatus.TransientError, Environment.TickCount64 + backoffMs, failureCount, Environment.TickCount64);
            StoreEntry(trackKey, retryEntry);
            _logWarn?.Invoke(lastTransientError, $"LRCLIB lookup failed for '{title}'; retrying in {Math.Max(1, backoffMs / 1000)}s.");
            return;
        }

        var missEntry = new TrackCacheEntry([], TrackStatus.NotFound, Environment.TickCount64 + MissCacheTtlMs, 0, Environment.TickCount64);
        StoreEntry(trackKey, missEntry);
        _logInfo?.Invoke($"No reliable synced lyrics match found on LRCLIB for '{title}' by '{artist}'.");
    }

    private static (List<LookupPlan> StrictPlans, List<LookupPlan> BroadPlans) BuildLookupPlans(
        string rawTitle,
        string rawArtist,
        string rawAlbum)
    {
        string cleanTitle = LyricMatcher.CleanTitleForQuery(rawTitle);
        string titleNoFeat = LyricMatcher.StripFeaturing(cleanTitle);
        string searchTitle = string.IsNullOrWhiteSpace(titleNoFeat) ? cleanTitle : titleNoFeat;
        string cleanArtist = LyricMatcher.CleanArtistForQuery(rawArtist);
        string primaryArtist = LyricMatcher.ExtractPrimaryArtist(cleanArtist);

        var strictPlans = new List<LookupPlan>();
        var broadPlans = new List<LookupPlan>();
        var seenStrict = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenBroad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddStrict(LookupPlan plan)
        {
            if (string.IsNullOrWhiteSpace(plan.QueryTitle))
                return;

            string key = $"{plan.Kind}|{plan.QueryTitle}|{plan.QueryArtist}|{plan.QueryAlbum}";
            if (seenStrict.Add(key))
                strictPlans.Add(plan);
        }

        void AddBroad(LookupPlan plan)
        {
            if (string.IsNullOrWhiteSpace(plan.BroadQuery))
                return;

            if (seenBroad.Add(plan.BroadQuery.Trim()))
                broadPlans.Add(plan);
        }

        // Step 1: exact /api/get with album
        if (!string.IsNullOrWhiteSpace(cleanArtist) && !string.IsNullOrWhiteSpace(rawAlbum))
        {
            AddStrict(new LookupPlan(
                LookupKind.ExactGet,
                "get-album",
                cleanTitle,
                cleanArtist,
                rawAlbum,
                string.Empty,
                cleanTitle,
                cleanArtist,
                rawAlbum,
                cleanTitle));
        }

        // Step 2: exact /api/get without album
        if (!string.IsNullOrWhiteSpace(cleanArtist))
        {
            AddStrict(new LookupPlan(
                LookupKind.ExactGet,
                "get-no-album",
                cleanTitle,
                cleanArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                cleanArtist,
                rawAlbum,
                cleanTitle));
        }

        // Step 3: structured /api/search (no free-text q=)
        AddStrict(new LookupPlan(
            LookupKind.StructuredSearch,
            "search-structured",
            searchTitle,
            cleanArtist,
            string.Empty,
            string.Empty,
            cleanTitle,
            cleanArtist,
            rawAlbum,
            cleanTitle));

        // Step 4a: split UGC titles like "Artist - Song" or "Perry Como-Magic Moments"
        bool hasSplit = LyricMatcher.TrySplitArtistTitle(cleanTitle, out string splitArtist, out string splitTitle, out bool isSpacedSeparator);
        if (hasSplit)
        {
            string splitTitleNoFeat = LyricMatcher.StripFeaturing(splitTitle);
            string splitQueryTitle = string.IsNullOrWhiteSpace(splitTitleNoFeat) ? splitTitle : splitTitleNoFeat;

            AddStrict(new LookupPlan(
                LookupKind.ExactGet,
                "get-split-title",
                splitQueryTitle,
                splitArtist,
                string.Empty,
                string.Empty,
                splitTitle,
                splitArtist,
                string.Empty,
                cleanTitle));

            AddStrict(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-split-title",
                splitQueryTitle,
                splitArtist,
                string.Empty,
                string.Empty,
                splitTitle,
                splitArtist,
                string.Empty,
                cleanTitle));
        }

        // Step 4b: primary-artist fallback for collaborations like "Artist A, Artist B"
        if (!string.IsNullOrWhiteSpace(primaryArtist) &&
            !string.Equals(primaryArtist, cleanArtist, StringComparison.OrdinalIgnoreCase))
        {
            AddStrict(new LookupPlan(
                LookupKind.ExactGet,
                "get-primary-artist",
                searchTitle,
                primaryArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                primaryArtist,
                rawAlbum,
                cleanTitle));

            AddStrict(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-primary-artist",
                searchTitle,
                primaryArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                primaryArtist,
                rawAlbum,
                cleanTitle));
        }

        // Step 4c: reversed split ("Song Name - Artist Name") for spaced separators only
        if (hasSplit && isSpacedSeparator)
        {
            string revTitleNoFeat = LyricMatcher.StripFeaturing(splitArtist);
            string revQueryTitle = string.IsNullOrWhiteSpace(revTitleNoFeat) ? splitArtist : revTitleNoFeat;

            AddStrict(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-split-reversed",
                revQueryTitle,
                splitTitle,
                string.Empty,
                string.Empty,
                splitArtist,
                splitTitle,
                string.Empty,
                cleanTitle));
        }

        // Final step (reserved budget): broad q= search scored under stricter high-confidence rules
        string broadTitleText = hasSplit ? $"{splitArtist} {splitTitle}" : searchTitle;
        string paddedBroadTitle = $" {LyricMatcher.Normalize(broadTitleText)} ";
        string normCleanArtist = LyricMatcher.Normalize(cleanArtist);

        if (!string.IsNullOrWhiteSpace(cleanArtist) &&
            (normCleanArtist.Length == 0 || !paddedBroadTitle.Contains($" {normCleanArtist} ", StringComparison.Ordinal)))
        {
            AddBroad(new LookupPlan(
                LookupKind.BroadSearch,
                "search-broad-combined",
                cleanTitle,
                cleanArtist,
                rawAlbum,
                $"{cleanArtist} {broadTitleText}".Trim(),
                cleanTitle,
                cleanArtist,
                rawAlbum,
                cleanTitle));
        }

        if (broadTitleText.Length >= 4)
        {
            AddBroad(new LookupPlan(
                LookupKind.BroadSearch,
                "search-broad-title",
                cleanTitle,
                cleanArtist,
                rawAlbum,
                broadTitleText.Trim(),
                cleanTitle,
                cleanArtist,
                rawAlbum,
                cleanTitle));
        }

        return (strictPlans, broadPlans);
    }

    private async Task<QueryResult> QueryExactGetAsync(
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        var queryParts = new List<string>
        {
            $"track_name={Uri.EscapeDataString(plan.QueryTitle)}",
            $"artist_name={Uri.EscapeDataString(plan.QueryArtist)}"
        };

        if (!string.IsNullOrWhiteSpace(plan.QueryAlbum))
            queryParts.Add($"album_name={Uri.EscapeDataString(plan.QueryAlbum)}");

        if (durationSeconds is > 0 && double.IsFinite(durationSeconds.Value))
        {
            int roundedDur = (int)Math.Round(durationSeconds.Value);
            queryParts.Add($"duration={roundedDur.ToString(CultureInfo.InvariantCulture)}");
        }

        string url = $"https://lrclib.net/api/get?{string.Join("&", queryParts)}";
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryResult.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return QueryResult.Empty;

        var evaluated = EvaluateItem(doc.RootElement, plan, durationSeconds);
        if (evaluated == null)
            return QueryResult.Empty;

        if (evaluated.Lines.Count > 0)
            return new QueryResult(evaluated.Lines, false, evaluated.Title, evaluated.Artist, evaluated.Score);

        if (evaluated.IsInstrumental)
            return new QueryResult([], true, evaluated.Title, evaluated.Artist, evaluated.Score);

        return QueryResult.Empty;
    }

    private Task<QueryResult> QueryStructuredSearchAsync(
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        var queryParts = new List<string>
        {
            $"track_name={Uri.EscapeDataString(plan.QueryTitle)}"
        };

        if (!string.IsNullOrWhiteSpace(plan.QueryArtist))
            queryParts.Add($"artist_name={Uri.EscapeDataString(plan.QueryArtist)}");

        string url = $"https://lrclib.net/api/search?{string.Join("&", queryParts)}";
        return QuerySearchArrayAsync(url, plan, durationSeconds, ct);
    }

    private Task<QueryResult> QueryBroadSearchAsync(
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(plan.BroadQuery)}";
        return QuerySearchArrayAsync(url, plan, durationSeconds, ct);
    }

    private async Task<QueryResult> QuerySearchArrayAsync(
        string url,
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryResult.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return QueryResult.Empty;

        EvaluatedCandidate? best = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var evaluated = EvaluateItem(item, plan, durationSeconds);
            if (evaluated == null)
                continue;

            if (best == null || evaluated.Score > best.Score)
                best = evaluated;
        }

        if (best == null)
            return QueryResult.Empty;

        if (best.Lines.Count > 0)
            return new QueryResult(best.Lines, false, best.Title, best.Artist, best.Score);

        if (best.IsInstrumental)
            return new QueryResult([], true, best.Title, best.Artist, best.Score);

        return QueryResult.Empty;
    }

    private static EvaluatedCandidate? EvaluateItem(
        JsonElement item,
        LookupPlan plan,
        double? durationSeconds)
    {
        string candidateTitle = GetStringProperty(item, "trackName");
        string candidateArtist = GetStringProperty(item, "artistName");
        string candidateAlbum = GetStringProperty(item, "albumName");
        double? candidateDuration = GetDoubleProperty(item, "duration");
        bool isInstrumental = item.TryGetProperty("instrumental", out var instProp) && instProp.ValueKind == JsonValueKind.True;

        string lrc = GetStringProperty(item, "syncedLyrics");
        var parsedLines = string.IsNullOrWhiteSpace(lrc) ? [] : ParseLrc(lrc);
        bool hasSyncedLyrics = parsedLines.Count > 0;

        bool isBroad = plan.Kind == LookupKind.BroadSearch;
        if (isBroad && !hasSyncedLyrics)
            return null;

        if (!hasSyncedLyrics && !isInstrumental)
            return null;

        double score = isBroad
            ? LyricMatcher.ScoreBroadCandidate(
                plan.TargetTitle,
                plan.TargetArtist,
                plan.TargetAlbum,
                durationSeconds,
                candidateTitle,
                candidateArtist,
                candidateAlbum,
                candidateDuration,
                hasSyncedLyrics,
                isInstrumental,
                plan.VersionTagTitle)
            : LyricMatcher.ScoreCandidate(
                plan.TargetTitle,
                plan.TargetArtist,
                plan.TargetAlbum,
                durationSeconds,
                candidateTitle,
                candidateArtist,
                candidateAlbum,
                candidateDuration,
                hasSyncedLyrics,
                isInstrumental,
                plan.VersionTagTitle);

        double minScore = isBroad ? LyricMatcher.MinBroadAcceptedScore : LyricMatcher.MinAcceptedScore;
        if (double.IsNegativeInfinity(score) || score < minScore)
            return null;

        return new EvaluatedCandidate(candidateTitle, candidateArtist, parsedLines, isInstrumental, score);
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

    private enum LookupKind
    {
        ExactGet,
        StructuredSearch,
        BroadSearch
    }

    private sealed record LookupPlan(
        LookupKind Kind,
        string Label,
        string QueryTitle,
        string QueryArtist,
        string QueryAlbum,
        string BroadQuery,
        string TargetTitle,
        string TargetArtist,
        string TargetAlbum,
        string VersionTagTitle
    );

    private sealed record EvaluatedCandidate(
        string Title,
        string Artist,
        List<LyricLine> Lines,
        bool IsInstrumental,
        double Score
    );

    private sealed record TrackCacheEntry(
        List<LyricLine> Lines,
        TrackStatus Status,
        long ExpiresOrRetryAtTick,
        int FailureCount,
        long LastAccessTick
    );

    private sealed record QueryResult(
        List<LyricLine> Lines,
        bool IsInstrumentalMatch,
        string MatchedTitle,
        string MatchedArtist,
        double Score)
    {
        public static readonly QueryResult Empty = new([], false, string.Empty, string.Empty, double.NegativeInfinity);
    }

    private sealed class LrclibThrottleException(HttpStatusCode statusCode, long? retryAfterMs)
        : HttpRequestException($"LRCLIB returned HTTP {(int)statusCode}.", null, statusCode)
    {
        public long? RetryAfterMs { get; } = retryAfterMs;
    }
}