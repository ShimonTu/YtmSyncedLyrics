using System;
using System.Collections.Generic;
using System.Linq;

namespace YtmSyncedLyrics.Services;
public static partial class LyricMatcher
{
    public const double MinAcceptedScore = 65.0;
    public const double MaxDurationDiffSeconds = 10.0;
    public const double MinTitleSimilarity = 0.70;
    public const double MinArtistSimilarity = 0.60;

    // Stricter gates for the final broad q= fallback to keep unrelated songs and covers out
    public const double MinBroadAcceptedScore = 85.0;
    public const double MaxBroadDurationDiffSeconds = 6.0;
    public const double MinBroadTitleSimilarity = 0.85;
    public const double MinBroadArtistSimilarity = 0.75;
    public const double MaxEmbeddedArtistDurationDiffSeconds = 3.0;
    public const double MaxShortEmbeddedArtistDurationDiffSeconds = 2.0;
    public const double MinEmbeddedRemainderTitleSimilarity = 0.90;

    public static string NormalizeForQuery(string? input)
        => MetadataNormalizer.NormalizeForQuery(input);

    public static string Normalize(string? input)
        => MetadataNormalizer.NormalizeComparison(input);

    public static string NormalizeLatinFold(string? input)
        => MetadataNormalizer.NormalizeLatinFold(input);

    public static string CleanTitleForQuery(string rawTitle)
        => MetadataNormalizer.CleanTitleForQuery(rawTitle);

    public static string StripFeaturing(string title)
        => MetadataNormalizer.StripFeaturing(title);

    public static List<string> ExtractFeaturedArtistsFromTitle(string title)
        => MetadataNormalizer.ExtractFeaturedArtistsFromTitle(title);

    public static string StripSubtitleBrackets(string title)
        => MetadataNormalizer.StripSubtitleBrackets(title);

    public static string CleanAlbumForQuery(string? rawAlbum)
        => MetadataNormalizer.CleanAlbumForQuery(rawAlbum);

    public static string StripCoverTag(string title)
        => MetadataNormalizer.StripCoverTag(title);

    public static string ExtractCoverOriginalArtist(string title)
        => MetadataNormalizer.ExtractCoverOriginalArtist(title);

    public static string CleanArtistForQuery(string rawArtist)
        => MetadataNormalizer.CleanArtistForQuery(rawArtist);

    public static List<ArtistCandidate> ExtractArtistCandidates(string artist)
        => MetadataNormalizer.ExtractArtistCandidates(artist);

    public static string ExtractPrimaryArtist(string artist)
        => MetadataNormalizer.ExtractPrimaryArtist(artist);

    public static bool HasCollabSeparator(string artist)
        => MetadataNormalizer.HasCollabSeparator(artist);

    public static bool TrySplitArtistTitle(
        string cleanedTitle,
        out string artist,
        out string title,
        out bool isSpacedSeparator)
        => MetadataNormalizer.TrySplitArtistTitle(cleanedTitle, out artist, out title, out isSpacedSeparator);

    public static List<TitleAlias> ExtractTitleAliases(string cleanedTitle)
        => MetadataNormalizer.ExtractTitleAliases(cleanedTitle);

    public static bool ContainsUnspacedScript(string text)
        => MetadataNormalizer.ContainsUnspacedScript(text);

    public static double TokenSimilarity(string a, string b)
    {
        string na = MetadataNormalizer.NormalizeComparison(a);
        string nb = MetadataNormalizer.NormalizeComparison(b);
        if (na.Length == 0 || nb.Length == 0)
            return 0.0;

        if (string.Equals(na, nb, StringComparison.Ordinal))
            return 1.0;

        double primary = ComputeScriptAwareSimilarity(na, nb);
        if (primary >= 0.96)
            return primary;

        // Bounded secondary fold for accented Latin differences without collapsing Vietnamese or non-Latin scripts
        string fa = MetadataNormalizer.NormalizeLatinFold(a);
        string fb = MetadataNormalizer.NormalizeLatinFold(b);
        if (!string.Equals(fa, na, StringComparison.Ordinal) || !string.Equals(fb, nb, StringComparison.Ordinal))
        {
            double folded = string.Equals(fa, fb, StringComparison.Ordinal)
                ? 0.96
                : Math.Min(0.92, ComputeScriptAwareSimilarity(fa, fb) * 0.96);
            return Math.Max(primary, folded);
        }

        return primary;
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
        => EvaluateStrictCandidate(
            queryTitle,
            queryArtist,
            queryAlbum,
            queryDurationSeconds,
            candidateTitle,
            candidateArtist,
            candidateAlbum,
            candidateDurationSeconds,
            hasSyncedLyrics,
            isInstrumental,
            lineCount: hasSyncedLyrics ? 1 : 0,
            versionTagSourceTitle).Score;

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
        => EvaluateBroadCandidate(
            queryTitle,
            queryArtist,
            queryAlbum,
            queryDurationSeconds,
            candidateTitle,
            candidateArtist,
            candidateAlbum,
            candidateDurationSeconds,
            hasSyncedLyrics,
            isInstrumental,
            lineCount: hasSyncedLyrics ? 1 : 0,
            versionTagSourceTitle).Score;

    public static CandidateEvaluation EvaluateStrictCandidate(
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
        int lineCount,
        string? versionTagSourceTitle = null)
    {
        double? durDiff = ComputeDurationDiff(queryDurationSeconds, candidateDurationSeconds);
        if (durDiff.HasValue && durDiff.Value > MaxDurationDiffSeconds)
            return Reject($"duration_diff_{durDiff.Value:0.0}s", durDiff);

        string tagSource = string.IsNullOrWhiteSpace(versionTagSourceTitle) ? queryTitle : versionTagSourceTitle;
        string normQTag = MetadataNormalizer.NormalizeComparison(tagSource);
        string normCTag = MetadataNormalizer.NormalizeComparison(candidateTitle);
        string paddedQTag = $" {normQTag} ";
        string paddedCTag = $" {normCTag} ";
        bool queryHasInstrumentalTag = MetadataNormalizer.ContainsTag(paddedQTag, normQTag, MetadataNormalizer.InstrumentalTag) ||
                                       MetadataNormalizer.ContainsTag(paddedQTag, normQTag, MetadataNormalizer.InstTag);
        bool queryHasCoverTag = MetadataNormalizer.ContainsCoverTag(tagSource);

        double artistSim = 0.0;
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            if (IsRejectedTributeArtist(queryArtist, candidateArtist))
                return Reject("tribute_artist", durDiff);

            artistSim = GetBestArtistSimilarity(queryArtist, candidateArtist);
            if (artistSim < MinArtistSimilarity)
                return Reject($"low_artist_sim_{artistSim:0.00}", durDiff);
        }

        // Allow same-artist covers (e.g. "Blank Space (Cover)" by "Boyce Avenue" -> "Blank Space" by "Boyce Avenue")
        bool allowQueryOnlyCover = queryHasCoverTag && artistSim >= 0.85;

        if (HasVersionTagMismatch(
                paddedQTag,
                normQTag,
                paddedCTag,
                normCTag,
                isInstrumental,
                hardRejectSoftTags: false,
                allowQueryOnlyCover,
                out string? mismatchTag,
                out double softVersionPenalty))
        {
            return Reject($"version_mismatch:{mismatchTag}", durDiff);
        }

        double titleSim = ComputeTitleSimilarity(
            queryTitle,
            candidateTitle,
            isInstrumental && queryHasInstrumentalTag,
            allowQueryOnlyCover);
        if (titleSim < MinTitleSimilarity)
            return Reject($"low_title_sim_{titleSim:0.00}", durDiff);

        bool albumMatched = IsAlbumMatch(queryAlbum, candidateAlbum);
        double score = 0.0;
        if (durDiff.HasValue)
            score += ComputeDurationBonus(durDiff.Value);

        score += titleSim * 35.0;
        score += artistSim * 35.0;
        score -= softVersionPenalty;
        if (albumMatched)
            score += 10.0;

        if (hasSyncedLyrics)
            score += 8.0;
        else if (isInstrumental)
            score += 5.0;

        if (score < MinAcceptedScore)
            return new CandidateEvaluation(score, $"below_threshold_{score:0.0}", albumMatched, durDiff, lineCount);

        return new CandidateEvaluation(score, string.Empty, albumMatched, durDiff, lineCount);
    }

    public static CandidateEvaluation EvaluateBroadCandidate(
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
        int lineCount,
        string? versionTagSourceTitle = null)
    {
        if (!hasSyncedLyrics)
            return Reject("no_synced_lyrics", null);

        if (queryDurationSeconds is not > 1.0 || candidateDurationSeconds is not > 1.0)
            return Reject("missing_duration_broad", null);

        double durDiff = Math.Abs(candidateDurationSeconds.Value - queryDurationSeconds.Value);
        if (durDiff > MaxBroadDurationDiffSeconds)
            return Reject($"duration_diff_{durDiff:0.0}s", durDiff);

        string tagSource = string.IsNullOrWhiteSpace(versionTagSourceTitle) ? queryTitle : versionTagSourceTitle;
        string normQTag = MetadataNormalizer.NormalizeComparison(tagSource);
        string normCTag = MetadataNormalizer.NormalizeComparison(candidateTitle);
        string paddedQTag = $" {normQTag} ";
        string paddedCTag = $" {normCTag} ";

        if (HasVersionTagMismatch(
                paddedQTag,
                normQTag,
                paddedCTag,
                normCTag,
                isInstrumental,
                hardRejectSoftTags: true,
                allowQueryOnlyCover: false,
                out string? mismatchTag,
                out _))
        {
            return Reject($"version_mismatch:{mismatchTag}", durDiff);
        }

        if (IsRejectedTributeArtist(queryArtist, candidateArtist))
            return Reject("tribute_artist", durDiff);

        bool albumMatched = IsAlbumMatch(queryAlbum, candidateAlbum);
        double albumBonus = albumMatched ? 10.0 : 0.0;

        // Path 1: strict direct title + artist (including multi-artist collab credits) against the best hypothesis
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, stripInstrumentalFromQuery: false, stripCoverFromQuery: false);
            var (artistSim, usedLoosePartialSplit) = EvaluateArtistSimilarity(queryArtist, candidateArtist);

            if (titleSim >= MinBroadTitleSimilarity && artistSim >= MinBroadArtistSimilarity)
            {
                if (usedLoosePartialSplit && !albumMatched && durDiff > MaxEmbeddedArtistDurationDiffSeconds)
                    return Reject($"loose_artist_duration_diff_{durDiff:0.0}s", durDiff);

                double score = ComputeDurationBonus(durDiff) + (titleSim * 35.0) + (artistSim * 35.0) + albumBonus + 8.0;
                return score >= MinBroadAcceptedScore
                    ? new CandidateEvaluation(score, string.Empty, albumMatched, durDiff, lineCount)
                    : new CandidateEvaluation(score, $"below_broad_threshold_{score:0.0}", albumMatched, durDiff, lineCount);
            }
        }

        // Path 2: un-hyphenated UGC upload where the candidate artist appears inside the raw title
        // Supports short 1-3 character artists (including CJK/Korean/short Latin) with a tighter <= 2s duration gate
        if (TryMatchEmbeddedArtistTitle(tagSource, candidateTitle, candidateArtist, durDiff, out double remainderTitleSim))
        {
            double score = ComputeDurationBonus(durDiff) + (remainderTitleSim * 35.0) + 35.0 + albumBonus + 8.0;
            return score >= MinBroadAcceptedScore
                ? new CandidateEvaluation(score, string.Empty, albumMatched, durDiff, lineCount)
                : new CandidateEvaluation(score, $"below_broad_threshold_{score:0.0}", albumMatched, durDiff, lineCount);
        }

        return Reject("broad_confidence_too_low", durDiff);
    }

    public static CandidateEvaluation EvaluateTitleOnlyPlainCandidate(
        string queryTitle,
        double? queryDurationSeconds,
        string candidateTitle,
        string candidateArtist,
        double? candidateDurationSeconds,
        bool isInstrumental,
        int lineCount,
        bool allowShortTitle,
        string? versionTagSourceTitle = null)
    {
        if (isInstrumental || lineCount < 2)
            return Reject("not_plain_vocal", null);

        if (!allowShortTitle && !MetadataNormalizer.IsDistinctiveTitleForUnlabeledCover(queryTitle))
            return Reject("ambiguous_short_title", null);

        double? durDiff = ComputeDurationDiff(queryDurationSeconds, candidateDurationSeconds);
        if (durDiff.HasValue && queryDurationSeconds.HasValue)
        {
            double maxAllowedDiff = Math.Max(30.0, queryDurationSeconds.Value * 0.20);
            if (durDiff.Value > maxAllowedDiff)
                return Reject($"cover_duration_diff_{durDiff.Value:0.0}s", durDiff);
        }

        string tagSource = string.IsNullOrWhiteSpace(versionTagSourceTitle) ? queryTitle : versionTagSourceTitle;
        string normQTag = MetadataNormalizer.NormalizeComparison(tagSource);
        string normCTag = MetadataNormalizer.NormalizeComparison(candidateTitle);
        string paddedQTag = $" {normQTag} ";
        string paddedCTag = $" {normCTag} ";

        if (HasVersionTagMismatch(
                paddedQTag,
                normQTag,
                paddedCTag,
                normCTag,
                isInstrumental,
                hardRejectSoftTags: false,
                allowQueryOnlyCover: true,
                out string? mismatchTag,
                out double softPenalty))
        {
            return Reject($"version_mismatch:{mismatchTag}", durDiff);
        }

        if (IsRejectedTributeArtist(string.Empty, candidateArtist))
            return Reject("tribute_artist", durDiff);

        double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, stripInstrumentalFromQuery: false, stripCoverFromQuery: true);
        if (titleSim < 0.95)
            return Reject($"low_cover_title_sim_{titleSim:0.00}", durDiff);

        double score = (titleSim * 70.0) - softPenalty + Math.Min(15.0, lineCount * 0.3);
        if (durDiff.HasValue)
            score += Math.Max(0.0, 20.0 - (durDiff.Value * 0.5));

        return new CandidateEvaluation(score, string.Empty, AlbumMatched: false, durDiff, lineCount);
    }

    private static double ComputeScriptAwareSimilarity(string na, string nb)
    {
        bool unspaced = MetadataNormalizer.ContainsUnspacedScript(na) || MetadataNormalizer.ContainsUnspacedScript(nb);
        bool compactKorean = !unspaced &&
                             (MetadataNormalizer.ContainsScript(na, ScriptFamily.Hangul) ||
                              MetadataNormalizer.ContainsScript(nb, ScriptFamily.Hangul)) &&
                             !na.Contains(' ') && !nb.Contains(' ');

        if (unspaced || compactKorean)
            return ComputeUnspacedSimilarity(na, nb);

        var ta = na.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var tb = nb.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        int intersect = ta.Count(tok => tb.Contains(tok));
        int union = ta.Count + tb.Count - intersect;
        double jaccard = union == 0 ? 0.0 : (double)intersect / union;

        double contain = 0.0;
        if (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal))
        {
            // Keep short single-word titles protected from spurious substring containment
            int minLen = Math.Min(na.Length, nb.Length);
            int maxLen = Math.Max(na.Length, nb.Length);
            contain = minLen >= 4 ? (double)minLen / maxLen * 0.95 : 0.0;
        }

        var ga = MetadataNormalizer.GetGraphemeClusters(na);
        var gb = MetadataNormalizer.GetGraphemeClusters(nb);
        int maxGraphemes = Math.Max(ga.Count, gb.Count);

        // Require >= 6 graphemes before using edit distance so short distinct words do not collide
        double lev = maxGraphemes >= 6 ? LevenshteinRatio(ga, gb) : 0.0;

        return Math.Max(jaccard, Math.Max(lev, contain));
    }

    private static double ComputeUnspacedSimilarity(string na, string nb)
    {
        string ca = na.Replace(" ", string.Empty, StringComparison.Ordinal);
        string cb = nb.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (ca.Length == 0 || cb.Length == 0)
            return 0.0;

        if (string.Equals(ca, cb, StringComparison.Ordinal))
            return 1.0;

        var ga = MetadataNormalizer.GetGraphemeClusters(ca);
        var gb = MetadataNormalizer.GetGraphemeClusters(cb);
        int minCount = Math.Min(ga.Count, gb.Count);
        int maxCount = Math.Max(ga.Count, gb.Count);

        // Short-text safeguard: 1-3 character unspaced titles must match exactly
        if (maxCount <= 3)
            return 0.0;

        double dice = minCount >= 2 ? ComputeBigramDice(ga, gb) : 0.0;
        double contain = (minCount >= 2 && (ca.Contains(cb, StringComparison.Ordinal) || cb.Contains(ca, StringComparison.Ordinal)))
            ? (double)minCount / maxCount * 0.95
            : 0.0;
        double lev = maxCount >= 4 ? LevenshteinRatio(ga, gb) : 0.0;

        return Math.Max(dice, Math.Max(lev, contain));
    }

    private static double ComputeBigramDice(List<string> ga, List<string> gb)
    {
        if (ga.Count < 2 || gb.Count < 2)
            return 0.0;

        var counts = new Dictionary<string, int>(ga.Count, StringComparer.Ordinal);
        for (int i = 0; i < ga.Count - 1; i++)
        {
            string bg = ga[i] + ga[i + 1];
            counts[bg] = counts.GetValueOrDefault(bg) + 1;
        }

        int intersection = 0;
        for (int i = 0; i < gb.Count - 1; i++)
        {
            string bg = gb[i] + gb[i + 1];
            if (counts.TryGetValue(bg, out int c) && c > 0)
            {
                intersection++;
                counts[bg] = c - 1;
            }
        }

        int total = (ga.Count - 1) + (gb.Count - 1);
        return total == 0 ? 0.0 : (2.0 * intersection) / total;
    }

    private static bool TryMatchEmbeddedArtistTitle(
        string queryTitle,
        string candidateTitle,
        string candidateArtist,
        double durDiffSeconds,
        out double remainderTitleSim)
    {
        remainderTitleSim = 0.0;

        string normQuery = MetadataNormalizer.NormalizeComparison(
            MetadataNormalizer.StripRemasterText(MetadataNormalizer.StripFeaturing(queryTitle)));
        string normCandTitle = MetadataNormalizer.NormalizeComparison(
            MetadataNormalizer.StripRemasterText(MetadataNormalizer.StripFeaturing(candidateTitle)));
        string normCandArtist = MetadataNormalizer.NormalizeComparison(candidateArtist);

        if (normQuery.Length == 0 || normCandTitle.Length == 0 || normCandArtist.Length == 0)
            return false;

        bool artistIsUnspaced = MetadataNormalizer.ContainsUnspacedOrHangulScript(normCandArtist);
        var artistGraphemes = MetadataNormalizer.GetGraphemeClusters(normCandArtist);
        int artistLen = artistGraphemes.Count;

        if (!artistIsUnspaced && artistLen < 2)
            return false;

        // Require tighter duration agreement for short (1-3 char) artist names to guard against coincidences
        double maxAllowedDiff = artistLen <= 3
            ? MaxShortEmbeddedArtistDurationDiffSeconds
            : MaxEmbeddedArtistDurationDiffSeconds;
        if (durDiffSeconds > maxAllowedDiff)
            return false;

        string paddedQuery = $" {normQuery} ";
        foreach (MetadataNormalizer.NormalizedTag indicator in MetadataNormalizer.NormalizedTributeArtistIndicators)
        {
            if (MetadataNormalizer.ContainsTag(paddedQuery, normQuery, indicator))
                return false;
        }

        string remainder;
        if (artistIsUnspaced && artistLen >= 2)
        {
            int idx = normQuery.IndexOf(normCandArtist, StringComparison.Ordinal);
            if (idx < 0)
                return false;

            remainder = (normQuery[..idx] + " " + normQuery[(idx + normCandArtist.Length)..]).Trim();
        }
        else
        {
            string paddedArtist = $" {normCandArtist} ";
            int idx = paddedQuery.IndexOf(paddedArtist, StringComparison.Ordinal);
            if (idx < 0)
                return false;

            remainder = (paddedQuery[..idx] + " " + paddedQuery[(idx + paddedArtist.Length)..]).Trim();
        }

        if (!MetadataNormalizer.IsUsableSegment(remainder, minSpaceDelimitedLength: 2))
            return false;

        remainderTitleSim = TokenSimilarity(remainder, normCandTitle);
        return remainderTitleSim >= MinEmbeddedRemainderTitleSimilarity;
    }

    private static bool HasVersionTagMismatch(
        string paddedQTag,
        string rawQTag,
        string paddedCTag,
        string rawCTag,
        bool isInstrumental,
        bool hardRejectSoftTags,
        bool allowQueryOnlyCover,
        out string? mismatchTag,
        out double softPenalty)
    {
        mismatchTag = null;
        softPenalty = 0.0;

        foreach (MetadataNormalizer.NormalizedTag[] group in MetadataNormalizer.NormalizedHardVersionTagGroups)
        {
            bool isInstGroup = string.Equals(group[0].Value, "instrumental", StringComparison.Ordinal);
            bool isCoverGroup = string.Equals(group[0].Value, "cover", StringComparison.Ordinal);
            bool qHas = false;
            bool cHas = isInstGroup && isInstrumental;
            foreach (MetadataNormalizer.NormalizedTag tag in group)
            {
                if (!qHas && MetadataNormalizer.ContainsTag(paddedQTag, rawQTag, tag))
                    qHas = true;
                if (!cHas && MetadataNormalizer.ContainsTag(paddedCTag, rawCTag, tag))
                    cHas = true;
                if (qHas && cHas)
                    break;
            }

            if (qHas != cHas)
            {
                if (isCoverGroup && allowQueryOnlyCover && qHas && !cHas)
                    continue;

                mismatchTag = group[0].Value;
                return true;
            }
        }

        foreach (MetadataNormalizer.NormalizedTag tag in MetadataNormalizer.NormalizedSoftVersionTags)
        {
            if (MetadataNormalizer.ContainsTag(paddedQTag, rawQTag, tag) !=
                MetadataNormalizer.ContainsTag(paddedCTag, rawCTag, tag))
            {
                if (hardRejectSoftTags)
                {
                    mismatchTag = tag.Value;
                    return true;
                }

                softPenalty += 25.0;
            }
        }

        return false;
    }

    private static double ComputeTitleSimilarity(
        string queryTitle,
        string candidateTitle,
        bool stripInstrumentalFromQuery,
        bool stripCoverFromQuery)
    {
        string qRem = MetadataNormalizer.StripRemasterText(queryTitle);
        string cRem = MetadataNormalizer.StripRemasterText(candidateTitle);
        string qBase = MetadataNormalizer.StripRemasterText(
            MetadataNormalizer.StripSubtitleBrackets(MetadataNormalizer.StripFeaturing(queryTitle)));
        string cBase = MetadataNormalizer.StripRemasterText(
            MetadataNormalizer.StripSubtitleBrackets(MetadataNormalizer.StripFeaturing(candidateTitle)));

        if (stripCoverFromQuery)
            qBase = MetadataNormalizer.StripCoverTag(qBase);

        if (stripInstrumentalFromQuery)
            qBase = MetadataNormalizer.StripInstrumentalTag(qBase);

        return Math.Max(TokenSimilarity(qRem, cRem), TokenSimilarity(qBase, cBase));
    }

    private static double? ComputeDurationDiff(double? queryDuration, double? candidateDuration)
        => queryDuration is > 1.0 && candidateDuration is > 1.0
            ? Math.Abs(candidateDuration.Value - queryDuration.Value)
            : null;

    private static double ComputeDurationBonus(double durDiff)
        => durDiff <= 1.0 ? 40.0
         : durDiff <= 2.0 ? 32.0
         : durDiff <= 4.0 ? 20.0
         : durDiff <= 6.0 ? 8.0
         : -10.0;

    private static bool IsAlbumMatch(string? queryAlbum, string? candidateAlbum)
    {
        if (string.IsNullOrWhiteSpace(queryAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
            return false;

        string na = MetadataNormalizer.NormalizeComparison(queryAlbum);
        string nb = MetadataNormalizer.NormalizeComparison(candidateAlbum);
        return na.Length > 0 && string.Equals(na, nb, StringComparison.Ordinal);
    }

    private static bool IsRejectedTributeArtist(string queryArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist))
            return false;

        string normQ = MetadataNormalizer.NormalizeComparison(queryArtist);
        string normC = MetadataNormalizer.NormalizeComparison(candidateArtist);
        string paddedQ = $" {normQ} ";
        string paddedC = $" {normC} ";

        foreach (MetadataNormalizer.NormalizedTag indicator in MetadataNormalizer.NormalizedTributeArtistIndicators)
        {
            if (!MetadataNormalizer.ContainsTag(paddedQ, normQ, indicator) &&
                MetadataNormalizer.ContainsTag(paddedC, normC, indicator))
            {
                return true;
            }
        }

        return false;
    }

    private static double GetBestArtistSimilarity(string queryArtist, string candidateArtist)
        => EvaluateArtistSimilarity(queryArtist, candidateArtist).Similarity;

    private static (double Similarity, bool UsedLoosePartialSplit) EvaluateArtistSimilarity(
        string queryArtist,
        string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist))
            return (0.0, false);

        if (IsRejectedTributeArtist(queryArtist, candidateArtist))
            return (0.0, false);

        double direct = TokenSimilarity(queryArtist, candidateArtist);
        if (direct >= 0.90)
            return (direct, false);

        if (!MetadataNormalizer.HasCollabSeparator(queryArtist) && !MetadataNormalizer.HasCollabSeparator(candidateArtist))
            return (direct, false);

        double best = direct;
        bool usedLoosePartial = false;
        var queryParts = MetadataNormalizer.ExtractArtistCandidates(queryArtist);
        var candParts = MetadataNormalizer.ExtractArtistCandidates(candidateArtist);

        void Consider(double score, bool isLoose)
        {
            if (score > best)
            {
                best = score;
                usedLoosePartial = isLoose;
            }
            else if (usedLoosePartial && !isLoose && Math.Abs(score - best) < 1e-9)
            {
                usedLoosePartial = false;
            }
        }

        // Query lists multiple artists; candidate may credit only one (e.g., "Beit Habubot & ..." -> "Beit Habubot")
        for (int i = 0; i < queryParts.Count; i++)
        {
            var part = queryParts[i];
            if (!MetadataNormalizer.IsUsableSegment(part.Artist, 2))
                continue;

            double sim = TokenSimilarity(part.Artist, candidateArtist);
            if (sim >= 0.88)
            {
                double weight = i == 0
                    ? (part.IsLooseSplit ? 0.90 : 0.95)
                    : (part.IsLooseSplit ? 0.84 : 0.88);
                Consider(sim * weight, part.IsLooseSplit);
            }
        }

        // Reverse: candidate lists multiple artists; query credits only one
        for (int i = 0; i < candParts.Count; i++)
        {
            var part = candParts[i];
            if (!MetadataNormalizer.IsUsableSegment(part.Artist, 2))
                continue;

            double sim = TokenSimilarity(queryArtist, part.Artist);
            if (sim >= 0.88)
            {
                double weight = i == 0
                    ? (part.IsLooseSplit ? 0.90 : 0.95)
                    : (part.IsLooseSplit ? 0.84 : 0.88);
                Consider(sim * weight, part.IsLooseSplit);
            }
        }

        // Both list multiple artists and share the primary collaborator
        if (queryParts.Count > 0 && candParts.Count > 0)
        {
            double primarySim = TokenSimilarity(queryParts[0].Artist, candParts[0].Artist);
            if (primarySim >= 0.88)
            {
                bool isLoose = queryParts[0].IsLooseSplit || candParts[0].IsLooseSplit;
                double weight = isLoose ? 0.90 : 0.95;
                Consider(primarySim * weight, isLoose);
            }
        }

        return (best, usedLoosePartial);
    }

    private static double LevenshteinRatio(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0.0;

        if (a.Count > 128 || b.Count > 128)
            return 0.0;

        int[] prev = new int[b.Count + 1];
        int[] curr = new int[b.Count + 1];
        for (int j = 0; j <= b.Count; j++)
            prev[j] = j;

        for (int i = 1; i <= a.Count; i++)
        {
            curr[0] = i;
            string ga = a[i - 1];
            for (int j = 1; j <= b.Count; j++)
            {
                int cost = string.Equals(ga, b[j - 1], StringComparison.Ordinal) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        int maxLen = Math.Max(a.Count, b.Count);
        return 1.0 - ((double)prev[b.Count] / maxLen);
    }

    private static CandidateEvaluation Reject(string reason, double? durDiff)
        => new(double.NegativeInfinity, reason, AlbumMatched: false, DurationDiffSeconds: durDiff, LineCount: 0);
}
