using System;
using System.Collections.Generic;
using System.Linq;

namespace YtmSyncedLyrics.Services;

internal sealed record PlainLyricLine(string Text, bool PrecededByBlankLine);

public sealed record PlainLyricMatch(
    string Title,
    string Artist,
    IReadOnlyList<string> Lines,
    IReadOnlyList<double>? EstimatedStartSeconds,
    bool IsUnverifiedTitleOnly,
    double Score
);

internal static class PlainLyricsPacer
{
    public static List<PlainLyricLine> ParsePlainLines(string rawPlain)
    {
        var result = new List<PlainLyricLine>();
        if (string.IsNullOrWhiteSpace(rawPlain))
            return result;

        bool sawBlankSinceLastLine = false;
        foreach (string raw in rawPlain.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (result.Count > 0)
                    sawBlankSinceLastLine = true;
                continue;
            }

            result.Add(new PlainLyricLine(trimmed, sawBlankSinceLastLine));
            sawBlankSinceLastLine = false;
        }

        return result;
    }

    public static List<PlainLyricLine> ExtractPlainLinesFromLrc(string rawLrc, double? expectedDurationSeconds)
    {
        var result = new List<PlainLyricLine>();
        if (string.IsNullOrWhiteSpace(rawLrc))
            return result;

        var (parsed, rejection) = LrcQualityValidator.ParseAndValidate(rawLrc, expectedDurationSeconds);
        if (rejection != null || parsed.Count == 0)
            return result;

        bool sawBreak = false;
        double lastTime = -1.0;
        foreach (var line in parsed)
        {
            if (line.Text.Length == 0)
            {
                if (result.Count > 0)
                    sawBreak = true;
                continue;
            }

            bool gapBreak = lastTime >= 0 && (line.TimeSeconds - lastTime) > 6.0;
            result.Add(new PlainLyricLine(line.Text, sawBreak || gapBreak));
            sawBreak = false;
            lastTime = line.TimeSeconds;
        }

        return result;
    }

    public static double[]? BuildEstimatedStartSeconds(IReadOnlyList<PlainLyricLine> lines, double? durationSeconds)
    {
        if (lines.Count == 0 || durationSeconds is not > 10.0 || !double.IsFinite(durationSeconds.Value))
            return null;

        double duration = durationSeconds.Value;
        double vocalStart;
        double vocalEnd;
        if (duration >= 45.0)
        {
            vocalStart = Math.Clamp(duration * 0.06, 4.0, 15.0);
            vocalEnd = duration - Math.Clamp(duration * 0.08, 5.0, 20.0);
            if (vocalEnd <= vocalStart + 10.0)
            {
                vocalStart = 0.0;
                vocalEnd = duration;
            }
        }
        else
        {
            vocalStart = 0.0;
            vocalEnd = duration;
        }

        double[] lineWeights = new double[lines.Count];
        double[] pauseBefore = new double[lines.Count];
        double totalWeight = 0.0;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i > 0 && line.PrecededByBlankLine)
            {
                pauseBefore[i] = 1.5;
                totalWeight += pauseBefore[i];
            }

            double w = ComputeLineWeight(line.Text);
            lineWeights[i] = w;
            totalWeight += w;
        }

        if (totalWeight <= 0.0)
            return null;

        double vocalSpan = vocalEnd - vocalStart;
        double[] starts = new double[lines.Count];
        double cumulative = 0.0;

        for (int i = 0; i < lines.Count; i++)
        {
            cumulative += pauseBefore[i];
            starts[i] = vocalStart + ((cumulative / totalWeight) * vocalSpan);
            cumulative += lineWeights[i];
        }

        return starts;
    }

    public static int FindActiveLineIndex(IReadOnlyList<double> starts, double timeSeconds)
    {
        if (starts.Count == 0)
            return -1;

        double time = double.IsFinite(timeSeconds) ? Math.Max(0.0, timeSeconds) : 0.0;
        int lo = 0;
        int hi = starts.Count - 1;
        int active = -1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= time)
            {
                active = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return active;
    }

    private static double ComputeLineWeight(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 1.0;

        if (MetadataNormalizer.ContainsUnspacedOrHangulScript(text))
        {
            string compact = text.Replace(" ", string.Empty, StringComparison.Ordinal);
            int graphemes = MetadataNormalizer.GetGraphemeClusters(compact).Count;
            return 1.0 + (graphemes * 0.12);
        }

        int words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return 1.0 + (words * 0.25);
    }
}
