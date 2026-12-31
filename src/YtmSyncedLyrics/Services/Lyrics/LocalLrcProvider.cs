using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace YtmSyncedLyrics.Services;

internal static class LocalLrcProvider
{
    private const int MaxLrcFileBytes = 512 * 1024;
    private const double MinFuzzyPairSimilarity = 0.85;
    private const double MinFuzzyTitleSimilarity = 0.90;

    public static string? ResolveDefaultDirectory(string? dataDirectory = null)
    {
        string? root = PluginSettingsHelper.ResolvePluginDataDirectory(dataDirectory);
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, "lyrics");
    }

    public static string? EnsureDirectoryExists(string? dataDirectory = null, Action<Exception?, string>? logWarn = null)
    {
        string? lyricsDir = ResolveDefaultDirectory(dataDirectory);
        if (string.IsNullOrWhiteSpace(lyricsDir))
            return null;

        try
        {
            Directory.CreateDirectory(lyricsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logWarn?.Invoke(ex, $"Failed to create local lyrics override directory '{lyricsDir}'.");
            return null;
        }

        return Directory.Exists(lyricsDir) ? lyricsDir : null;
    }

    public static long GetDirectoryWriteUtcTicks(string? lyricsDirectory)
    {
        if (string.IsNullOrWhiteSpace(lyricsDirectory))
            return 0;

        try
        {
            return Directory.Exists(lyricsDirectory)
                ? Directory.GetLastWriteTimeUtc(lyricsDirectory).Ticks
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public static bool TryLoad(
        string? lyricsDirectory,
        string rawTitle,
        string rawArtist,
        double? expectedDurationSeconds,
        out List<LyricLine> lines,
        out string matchedFileName,
        Action<string>? logInfo = null)
    {
        lines = [];
        matchedFileName = string.Empty;

        if (string.IsNullOrWhiteSpace(lyricsDirectory) || !Directory.Exists(lyricsDirectory))
            return false;

        string cleanTitle = MetadataNormalizer.CleanTitleForQuery(rawTitle);
        string strippedTitle = MetadataNormalizer.StripCoverTag(
            MetadataNormalizer.StripSubtitleBrackets(MetadataNormalizer.StripFeaturing(cleanTitle)));
        string cleanArtist = MetadataNormalizer.CleanArtistForQuery(rawArtist);

        var titleForms = new List<string>(4);
        var pairForms = new List<string>(8);
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        var seenPairs = new HashSet<string>(StringComparer.Ordinal);

        void AddTitleForm(string? value)
        {
            string norm = MetadataNormalizer.NormalizeComparison(value);
            if (norm.Length > 0 && seenTitles.Add(norm))
                titleForms.Add(norm);
        }

        void AddPairForms(string? artist, string? title)
        {
            string normA = MetadataNormalizer.NormalizeComparison(artist);
            string normT = MetadataNormalizer.NormalizeComparison(title);
            if (normA.Length == 0 || normT.Length == 0)
                return;

            string artistFirst = $"{normA} {normT}";
            if (seenPairs.Add(artistFirst))
                pairForms.Add(artistFirst);

            string titleFirst = $"{normT} {normA}";
            if (seenPairs.Add(titleFirst))
                pairForms.Add(titleFirst);
        }

        AddTitleForm(strippedTitle);
        AddTitleForm(cleanTitle);
        AddTitleForm(rawTitle);

        AddPairForms(cleanArtist, strippedTitle);
        AddPairForms(cleanArtist, cleanTitle);
        AddPairForms(rawArtist, rawTitle);

        if (MetadataNormalizer.TrySplitArtistTitle(cleanTitle, out string splitArtist, out string splitTitle, out _))
        {
            string strippedSplitTitle = MetadataNormalizer.StripCoverTag(
                MetadataNormalizer.StripSubtitleBrackets(MetadataNormalizer.StripFeaturing(splitTitle)));
            AddTitleForm(strippedSplitTitle);
            AddTitleForm(splitTitle);
            AddPairForms(splitArtist, strippedSplitTitle);
            AddPairForms(splitArtist, splitTitle);
        }

        if (titleForms.Count == 0)
            return false;

        string? exactPairPath = null;
        string? exactTitlePath = null;
        string? fuzzyPairPath = null;
        double bestFuzzyPairScore = 0.0;
        string? fuzzyTitlePath = null;
        double bestFuzzyTitleScore = 0.0;

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(lyricsDirectory, "*.lrc", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(filePath);
                string normStem = MetadataNormalizer.NormalizeComparison(stem);
                if (normStem.Length == 0)
                    continue;

                if (exactPairPath == null && seenPairs.Contains(normStem))
                {
                    exactPairPath = filePath;
                    break;
                }

                if (exactTitlePath == null && seenTitles.Contains(normStem))
                {
                    exactTitlePath = filePath;
                    continue;
                }

                foreach (string pair in pairForms)
                {
                    double sim = LyricMatcher.TokenSimilarity(normStem, pair);
                    if (sim >= MinFuzzyPairSimilarity && sim > bestFuzzyPairScore)
                    {
                        bestFuzzyPairScore = sim;
                        fuzzyPairPath = filePath;
                    }
                }

                foreach (string title in titleForms)
                {
                    if (title.Length < 6 && !MetadataNormalizer.ContainsUnspacedOrHangulScript(title))
                        continue;

                    double sim = LyricMatcher.TokenSimilarity(normStem, title);
                    if (sim >= MinFuzzyTitleSimilarity && sim > bestFuzzyTitleScore)
                    {
                        bestFuzzyTitleScore = sim;
                        fuzzyTitlePath = filePath;
                    }
                }
            }

            string? chosenPath = exactPairPath ?? exactTitlePath ?? fuzzyPairPath ?? fuzzyTitlePath;
            if (chosenPath == null)
                return false;

            var info = new FileInfo(chosenPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxLrcFileBytes)
                return false;

            string content = File.ReadAllText(chosenPath, Encoding.UTF8);
            var (parsed, rejection) = LrcQualityValidator.ParseAndValidate(content, expectedDurationSeconds);
            if (rejection != null || parsed.Count == 0)
            {
                logInfo?.Invoke($"Local .lrc file '{Path.GetFileName(chosenPath)}' matched '{rawTitle}' but was rejected ({rejection ?? "empty"}).");
                return false;
            }

            lines = parsed;
            matchedFileName = Path.GetFileName(chosenPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
