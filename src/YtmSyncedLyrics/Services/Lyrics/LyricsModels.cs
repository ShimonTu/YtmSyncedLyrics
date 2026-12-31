using System;
using System.Collections.Generic;

namespace YtmSyncedLyrics.Services;
public sealed record LyricLine(double TimeSeconds, string Text);

public sealed record LyricWindow(string Previous, string Current, string Next);

public sealed record LyricMatchCandidate(
    long? LrclibId,
    string Title,
    string Artist,
    string Album,
    double? DurationSeconds,
    double Score,
    string StepLabel,
    IReadOnlyList<LyricLine> Lines
);

public sealed record CandidateEvaluation(
    double Score,
    string RejectionReason,
    bool AlbumMatched,
    double? DurationDiffSeconds,
    int LineCount
)
{
    public bool IsAccepted(double minScore)
        => !double.IsNegativeInfinity(Score) && Score >= minScore;
}

public sealed record TitleAlias(string Title, bool IsAlternateScript);

public sealed record ArtistCandidate(string Artist, bool IsLooseSplit);

[Flags]
internal enum ScriptFamily
{
    None = 0,
    Latin = 1 << 0,
    Cyrillic = 1 << 1,
    Greek = 1 << 2,
    Hebrew = 1 << 3,
    Arabic = 1 << 4,
    Indic = 1 << 5,
    ThaiOrSea = 1 << 6,
    Hangul = 1 << 7,
    CjkOrKana = 1 << 8
}
