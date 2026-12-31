using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace YtmSyncedLyrics.Services;
public static partial class LrcQualityValidator
{
    private const double MaxLrcOffsetMs = 15_000.0;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex LrcOffsetRegex = new(
        @"^\[offset\s*:\s*([+-]?\d+)\s*\]$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex LrcLineRegex = new(
        @"^((?:\[\d+:\d+(?:\.\d+)?\]\s*)+)(.*)$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex LrcTimestampRegex = new(
        @"\[(\d+):(\d+(?:\.\d+)?)\]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex EnhancedLrcTagRegex = new(
        @"<\d+:\d+(?:\.\d+)?>",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultiSpaceRegex = new(
        @"\s+",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> PlaceholderOnlyTexts = new(StringComparer.Ordinal)
    {
        "instrumental", "music", "inst", "pure music", "纯音乐", "インスト", "אינסטרומנטלי", "موسيقى"
    };

    public static (List<LyricLine> Lines, string? RejectionReason) ParseAndValidate(
        string? lrcContent,
        double? expectedDurationSeconds)
    {
        if (string.IsNullOrWhiteSpace(lrcContent))
            return ([], "empty_lrc");

        var parsed = new List<LyricLine>();
        double offsetSeconds = 0.0;

        foreach (string rawLine in lrcContent.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
                continue;

            try
            {
                var offsetMatch = LrcOffsetRegex.Match(trimmed);
                if (offsetMatch.Success)
                {
                    if (double.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out double offsetMs))
                        offsetSeconds = Math.Clamp(offsetMs, -MaxLrcOffsetMs, MaxLrcOffsetMs) / 1000.0;
                    continue;
                }

                var lineMatch = LrcLineRegex.Match(trimmed);
                if (!lineMatch.Success)
                    continue;

                string rawText = lineMatch.Groups[2].Value;
                string cleanedText = rawText.Contains('<')
                    ? EnhancedLrcTagRegex.Replace(rawText, string.Empty)
                    : rawText;
                string text = MultiSpaceRegex.Replace(cleanedText, " ").Trim();

                foreach (Match timeMatch in LrcTimestampRegex.Matches(lineMatch.Groups[1].Value))
                {
                    if (double.TryParse(timeMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes) &&
                        double.TryParse(timeMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                    {
                        double timestamp = Math.Max(0, (minutes * 60) + seconds - offsetSeconds);
                        if (double.IsFinite(timestamp))
                            parsed.Add(new LyricLine(timestamp, text));
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip pathological line without failing the entire track
            }
        }

        if (parsed.Count == 0)
            return ([], "plain_or_unparseable_lrc");

        parsed.Sort(static (a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

        var nonEmpty = parsed.Where(static l => l.Text.Length > 0).ToList();
        if (nonEmpty.Count == 0)
            return ([], "plain_or_unparseable_lrc");

        if (nonEmpty.Count == 1)
        {
            string normSingle = MetadataNormalizer.NormalizeComparison(nonEmpty[0].Text);
            if (normSingle.Length == 0 || PlaceholderOnlyTexts.Contains(normSingle))
                return ([], "stub_lrc");

            if (expectedDurationSeconds is > 45.0)
                return ([], "stub_single_line");
        }

        bool allZero = nonEmpty.Count >= 2 && nonEmpty.All(l => l.TimeSeconds <= 0.001);
        if (allZero)
            return ([], "invalid_timestamps");

        if (expectedDurationSeconds is > 10.0 && nonEmpty.Count >= 3)
        {
            double maxAllowed = expectedDurationSeconds.Value + 10.0;
            int overflowCount = nonEmpty.Count(l => l.TimeSeconds > maxAllowed);
            if ((double)overflowCount / nonEmpty.Count > 0.40)
                return ([], "timestamp_overflow");
        }

        // Preserve intentional blank interlude/outro markers after the first lyric line without leading/duplicate blanks
        var result = new List<LyricLine>(parsed.Count);
        bool sawLyric = false;
        bool lastWasBlank = false;
        foreach (var line in parsed)
        {
            if (line.Text.Length == 0)
            {
                if (sawLyric && !lastWasBlank)
                {
                    result.Add(line);
                    lastWasBlank = true;
                }
            }
            else
            {
                result.Add(line);
                sawLyric = true;
                lastWasBlank = false;
            }
        }

        return (result, null);
    }
}
