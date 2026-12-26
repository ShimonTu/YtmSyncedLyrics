using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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

internal static partial class MetadataNormalizer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex TrailingNoiseRegex = new(
        @"\s*[\-|–—｜]\s*(?:official\s+(?:music\s+)?(?:video|audio|lyric(?:s)?\s+video|visualizer|mv)|lyric(?:s)?\s+video|lyrics|visualizer|audio\s+only|mv|of(?:f)?icial(?:\s+video|\s+audio)?|officiel|offiziell|официальное\s+видео|клип|רשמי|קליפ\s+רשמי|فيديو\s+رسمي|كليب\s+رسمي|官方\s*mv|官方|公式\s*mv|公式|공식\s*뮤비|공식|뮤비)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TrailingRemasterRegex = new(
        @"\s*[\-|–—｜]\s*(?:(?:\d{4}\s+)?remaster(?:ed)?(?:\s+\d{4})?(?:\s+version)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FeaturingRegex = new(
        @"(?:\s*[\(\[【〔]\s*(?:feat|ft|featuring)\.?\s+[^\)\]】〕]+[\)\]】〕]|\s+(?:feat|ft|featuring)\.?\s+.+$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ArtistNoiseRegex = new(
        @"(?:\s*[\-|–—]\s*topic|\s+vevo|\s+official(?:\s+channel)?|\s+channel|\s+公式|\s+官方|\s+공식|\s+רשמי|\s+الرسمية)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CamelVevoRegex = new(
        @"(?<=[\p{Ll}\d])VEVO\s*$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CollabSplitRegex = new(
        @"\s*(?:,|;|、|，|；|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b)\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Requires surrounding whitespace so unspaced names like "R&B", "A&M", or "AC/DC" are not split
    private static readonly Regex LooseCollabSplitRegex = new(
        @"\s+(?:&|\+|×|x|with|/)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex RemasterSuffixRegex = new(
        @"\b(?:\d{4}\s+remaster(?:ed)?|remaster(?:ed)?\s+\d{4}|remaster(?:ed)?\s+version|remaster(?:ed)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex InstrumentalWordRegex = new(
        @"\b(?:instrumental|inst)\b\.?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex EditionLeadingPhraseRegex = new(
        @"^(?:live\s+(?:at|from|in|on)\b|recorded\s+live\b|from\s+(?:the\s+)?[""“'「])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex YearOrOrdinalRegex = new(
        @"^(?:(?:19|20)\d{2}|\d+(?:st|nd|rd|th))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> EditionSuffixWords = new(StringComparer.Ordinal)
    {
        "remaster", "remastered", "version", "edit", "mix", "remix", "edition", "deluxe",
        "expanded", "anniversary", "bonus", "track", "single", "album", "original",
        "mono", "stereo", "explicit", "clean", "radio", "extended", "club", "dub",
        "acoustic", "live", "unplugged", "orchestral", "symphonic", "reprise",
        "instrumental", "inst", "karaoke", "cover", "demo", "slowed", "reverb",
        "sped", "speed", "up", "nightcore", "session", "sessions", "studio",
        "audio", "video", "official", "lyric", "lyrics", "visualizer", "visualiser",
        "hd", "4k", "hq", "mv", "pv", "special", "collector", "collectors",
        "reissue", "digital", "vinyl", "lp", "ep", "master", "mastered"
    };

    private static readonly HashSet<string> StandaloneEditionWords = new(StringComparer.Ordinal)
    {
        "remaster", "remastered", "reissue", "instrumental", "inst", "karaoke",
        "reprise", "unplugged", "live", "acoustic", "remix", "demo", "slowed", "nightcore"
    };

    private static readonly HashSet<string> MultiWordEditionMarkers = new(StringComparer.Ordinal)
    {
        "version", "edit", "mix", "edition", "bonus", "mono", "stereo", "explicit",
        "clean", "extended", "radio", "club", "dub", "session", "sessions", "anniversary",
        "audio", "video", "visualizer", "visualiser", "reverb", "deluxe", "expanded",
        "mastered", "remaster", "remastered", "reissue"
    };

    private static readonly HashSet<string> ProtectedBandNames = new(StringComparer.Ordinal)
    {
        "tyler the creator",
        "florence the machine",
        "florence and the machine",
        "simon and garfunkel",
        "earth wind and fire",
        "hall and oates",
        "daryl hall and john oates",
        "kool and the gang",
        "brooks and dunn",
        "crosby stills nash and young",
        "emerson lake and palmer",
        "mumford and sons",
        "above and beyond",
        "echo and the bunnymen",
        "iron and wine",
        "tegan and sara",
        "belle and sebastian",
        "blood sweat and tears",
        "peter paul and mary",
        "sly and the family stone",
        "the mamas and the papas",
        "nick cave and the bad seeds",
        "huey lewis and the news",
        "bob marley and the wailers",
        "hootie and the blowfish",
        "king gizzard and the lizard wizard",
        "angus and julia stone",
        "she and him",
        "sam and dave",
        "sonny and cher",
        "toots and the maytals",
        "of monsters and men"
    };

    private static readonly Regex SpacedDashSplitRegex = new(
        @"^(?<left>.{1,80}?)\s+[\-–—|｜]\s+(?<right>.{1,})$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnspacedDashSplitRegex = new(
        @"^(?<left>[^\-–—]{2,60}?)\s*[\-–—]\s*(?<right>[^\-–—]{2,})$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CjkQuoteSplitRegex = new(
        @"^(?<artist>[^「『]{1,50}?)\s*[「『](?<title>[^」』]{1,80})[」』]\s*$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex AliasSlashSplitRegex = new(
        @"\s+(?:/|｜|\|)\s+",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BracketStripCheckRegex = new(
        @"[\(\[【〔][^\)\]】〕]*[\)\]】〕]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly string[] NoiseKeywords =
    [
        "official", "music video", "lyric video", "lyrics video", "with lyrics", "lyrics", "lyric",
        "visualizer", "visualiser", "audio only", "audio", "video", "hd", "4k", "hq", "mv", "pv",
        "remastered", "remaster", "clean version", "clean", "explicit", "full song", "full video",
        "oficial", "officiel", "offiziell", "letra", "paroles", "videoclip", "clip officiel",
        "официальное", "клип", "текст", "премьера",
        "רשמי", "קליפ", "מילים", "אודיו",
        "رسمي", "كليب", "كلمات", "اغنية",
        "官方", "歌词", "歌詞", "完整版", "高清", "純享", "纯享",
        "公式", "リリック", "歌詞付き", "フル",
        "공식", "가사", "뮤비", "뮤직비디오"
    ];

    internal static readonly string[][] HardVersionTagGroups =
    [
        ["live", "en vivo", "ao vivo", "en direct", "ライブ", "라이브", "现场", "現場", "בהופעה", "לייב", "مباشر", "лайв"],
        ["acoustic", "acustico", "acoustique", "akustik", "アコースティック", "어쿠스틱", "不插电", "不插電", "אקוסטי", "אקוסטית", "أكوستيك", "акустика", "акустическая"],
        ["remix", "re-mix", "リミックス", "리믹스", "混音", "רמיקס", "ريمكس", "ремикс"],
        ["slowed", "slowed down", "慢放", "איטי"],
        ["sped up", "speed up", "배속", "מהיר"],
        ["nightcore"],
        ["cover", "カバー", "커버", "翻唱", "קאבר", "كفر", "кавер"],
        ["karaoke", "カラオケ", "노래방", "카라오케", "伴奏", "קריוקי", "كاريوكي", "караоке", "минус"],
        ["demo", "デモ", "데모", "דמו", "ديمو", "демо"],
        ["instrumental", "inst", "インスト", "インストゥルメンタル", "인스트", "纯音乐", "純音樂", "אינסטרומנטלי", "موسيقى", "инструментал"],
        ["unplugged", "אנפלאגד"],
        ["orchestral", "symphonic", "תזמורתי", "оркестр"],
        ["reprise"],
        ["a cappella", "acapella", "אקפלה", "акапелла"],
        ["mashup", "מאשאפ", "мэшап"]
    ];

    internal static readonly string[] SoftVersionTags =
    [
        "radio edit",
        "extended"
    ];

    internal static readonly string[] TributeArtistIndicators =
    [
        "tribute",
        "karaoke",
        "cover band",
        "made famous",
        "originally performed",
        "soundalike",
        "backing track",
        "tributo",
        "hommage",
        "קריוקי",
        "טריביוט",
        "カラオケ",
        "노래방",
        "караоке",
        "كاريوكي"
    ];

    private static readonly string[] AllVersionTags = HardVersionTagGroups
        .SelectMany(g => g)
        .Concat(SoftVersionTags)
        .ToArray();

    /// <summary>
    /// Tier 1 (Query Form): strips invisible BiDi/control marks, applies NFKC so full-width ASCII/brackets
    /// become consistent, recomposes Thai sara am, and preserves legitimate combining marks and word-internal ZWNJ.
    /// </summary>
    public static string NormalizeForQuery(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string normalized = RecomposeThaiSaraAm(input.Normalize(NormalizationForm.FormKC));
        var sb = new StringBuilder(normalized.Length);

        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (IsStrippableInvisibleChar(c))
                continue;

            if (c == '\u200C')
            {
                bool betweenLetters = i > 0 && i + 1 < normalized.Length &&
                                      char.IsLetter(normalized[i - 1]) && char.IsLetter(normalized[i + 1]);
                if (betweenLetters)
                    sb.Append(c);
                continue;
            }

            if (c == '\u200D')
            {
                bool betweenChars = i > 0 && i + 1 < normalized.Length &&
                                    !char.IsWhiteSpace(normalized[i - 1]) && !char.IsWhiteSpace(normalized[i + 1]);
                if (betweenChars)
                    sb.Append(c);
                continue;
            }

            sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
        }

        return CollapseSpaces(sb.ToString());
    }

    /// <summary>
    /// Tier 2 (Script-Safe Comparison Form): preserves Japanese dakuten/handakuten, Indic matras/virama,
    /// Thai vowel/tone marks (including precomposed sara am), Korean syllables, and Vietnamese tones while
    /// selectively folding non-phonemic marks (Hebrew niqqud, Arabic tashkeel/tatweel, Russian yo->ye,
    /// Persian/Arabic keyboard variants).
    /// </summary>
    public static string NormalizeComparison(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string form = RecomposeThaiSaraAm(input.Normalize(NormalizationForm.FormKC))
            .Replace('’', '\'')
            .Replace('‘', '\'')
            .Replace('`', '\'')
            .Replace('\u05F3', '\'') // Hebrew geresh
            .Replace('\u05F4', '\'') // Hebrew gershayim
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace('\u05BE', ' ')  // Hebrew maqaf
            .Replace('\u0640', '\0') // Arabic tatweel (removed below)
            .Replace('\u200C', ' ')  // ZWNJ -> word break for consistent cross-keyboard comparison
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace("&", " and ", StringComparison.Ordinal)
            .ToLowerInvariant();

        var sb = new StringBuilder(form.Length);
        bool prevSpace = true;

        foreach (char c in form)
        {
            if (c == '\0' || IsStrippableInvisibleChar(c) || c == '\u200D')
                continue;

            if (IsOptionalVocalizationMark(c))
                continue;

            char mapped = FoldSafeScriptChar(c);
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(mapped);

            if (char.IsLetterOrDigit(mapped) ||
                cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                sb.Append(mapped);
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

    /// <summary>
    /// Tier 3 (Relaxed Latin-Fold Form): strips Latin diacritics only (e.g., accented European letters)
    /// for a bounded secondary similarity check without altering non-Latin scripts.
    /// </summary>
    public static string NormalizeLatinFold(string? input)
    {
        string safe = NormalizeComparison(input);
        if (safe.Length == 0 || !ContainsScript(safe, ScriptFamily.Latin) || ContainsVietnameseSpecificChars(safe))
            return safe;

        string decomposed = safe.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        for (int i = 0; i < decomposed.Length; i++)
        {
            char c = decomposed[i];
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                // Keep non-spacing marks attached to non-Latin base characters (e.g., Thai, Indic, combining kana)
                bool followsLatin = i > 0 && IsBasicLatinLetter(decomposed[i - 1]);
                if (followsLatin)
                    continue;
            }

            sb.Append(c);
        }

        return RecomposeThaiSaraAm(sb.ToString().Normalize(NormalizationForm.FormKC));
    }

    public static string CleanTitleForQuery(string rawTitle)
    {
        string current = NormalizeForQuery(rawTitle);
        if (current.Length == 0)
            return string.Empty;

        try
        {
            string prev;
            do
            {
                prev = current;
                current = StripNoiseBrackets(current);
                current = TrailingNoiseRegex.Replace(current, string.Empty);
                current = TrailingRemasterRegex.Replace(current, string.Empty);
                current = CollapseSpaces(current);
            } while (!string.Equals(current, prev, StringComparison.Ordinal));

            return current;
        }
        catch (RegexMatchTimeoutException)
        {
            return current;
        }
    }

    public static string StripFeaturing(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        try
        {
            return CollapseSpaces(FeaturingRegex.Replace(title, string.Empty));
        }
        catch (RegexMatchTimeoutException)
        {
            return title.Trim();
        }
    }

    public static string StripRemasterText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        try
        {
            return CollapseSpaces(RemasterSuffixRegex.Replace(text, string.Empty));
        }
        catch (RegexMatchTimeoutException)
        {
            return text.Trim();
        }
    }

    public static string StripInstrumentalTag(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        try
        {
            return CollapseSpaces(InstrumentalWordRegex.Replace(text, " "));
        }
        catch (RegexMatchTimeoutException)
        {
            return text.Trim();
        }
    }

    public static bool IsProtectedBandName(string? artist)
    {
        string norm = NormalizeComparison(artist);
        return norm.Length > 0 && ProtectedBandNames.Contains(norm);
    }

    public static string CleanArtistForQuery(string rawArtist)
    {
        string cleaned = NormalizeForQuery(rawArtist);
        if (cleaned.Length == 0)
            return string.Empty;

        try
        {
            cleaned = ArtistNoiseRegex.Replace(cleaned, string.Empty).Trim();
            cleaned = CamelVevoRegex.Replace(cleaned, string.Empty).Trim();
            cleaned = FeaturingRegex.Replace(cleaned, string.Empty).Trim();
            return CollapseSpaces(cleaned);
        }
        catch (RegexMatchTimeoutException)
        {
            return cleaned;
        }
    }

    /// <summary>
    /// Extracts ordered individual artists from multi-artist credits (strict separators like "," / "feat."
    /// as well as spaced connectors like "&amp;", "+", "×", "x", "with", and "/").
    /// Returns an empty list if the string represents a single artist or a protected band name.
    /// </summary>
    public static List<ArtistCandidate> ExtractArtistCandidates(string artist)
    {
        var results = new List<ArtistCandidate>();
        string normalized = NormalizeForQuery(artist);
        if (normalized.Length == 0 || IsProtectedBandName(normalized))
            return results;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string fullNorm = NormalizeComparison(normalized);

        void AddPart(string rawPart, bool isLoose)
        {
            string cleaned = CleanArtistForQuery(rawPart);
            if (!IsUsableSegment(cleaned, minSpaceDelimitedLength: 2))
                return;

            string norm = NormalizeComparison(cleaned);
            if (norm.Length == 0 || string.Equals(norm, fullNorm, StringComparison.Ordinal))
                return;

            if (seen.Add(norm))
                results.Add(new ArtistCandidate(cleaned, isLoose));
        }

        try
        {
            string[] strictParts = CollabSplitRegex.Split(normalized);
            foreach (string strictPart in strictParts)
            {
                string trimmedStrict = strictPart.Trim();
                if (trimmedStrict.Length == 0)
                    continue;

                if (IsProtectedBandName(trimmedStrict))
                {
                    if (strictParts.Length > 1)
                        AddPart(trimmedStrict, isLoose: false);
                    continue;
                }

                string[] looseParts = LooseCollabSplitRegex.Split(trimmedStrict);
                if (looseParts.Length > 1)
                {
                    foreach (string loosePart in looseParts)
                        AddPart(loosePart, isLoose: true);
                }
                else if (strictParts.Length > 1)
                {
                    AddPart(trimmedStrict, isLoose: false);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }

        return results;
    }

    public static string ExtractPrimaryArtist(string artist)
    {
        var candidates = ExtractArtistCandidates(artist);
        if (candidates.Count > 0)
            return candidates[0].Artist;

        return CleanArtistForQuery(artist);
    }

    public static bool HasCollabSeparator(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return false;

        string normalized = NormalizeForQuery(artist);
        if (IsProtectedBandName(normalized))
            return false;

        try
        {
            return CollabSplitRegex.IsMatch(normalized) || LooseCollabSplitRegex.IsMatch(normalized);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static bool TrySplitArtistTitle(
        string cleanedTitle,
        out string artist,
        out string title,
        out bool isSpacedSeparator)
    {
        artist = string.Empty;
        title = string.Empty;
        isSpacedSeparator = false;

        string input = NormalizeForQuery(cleanedTitle);
        if (input.Length == 0)
            return false;

        try
        {
            var cjk = CjkQuoteSplitRegex.Match(input);
            if (cjk.Success)
            {
                string left = CleanArtistForQuery(cjk.Groups["artist"].Value);
                string right = CleanTitleForQuery(cjk.Groups["title"].Value);
                if (IsUsableSegment(left) && IsUsableSegment(right))
                {
                    artist = left;
                    title = right;
                    isSpacedSeparator = false;
                    return true;
                }
            }

            var spaced = SpacedDashSplitRegex.Match(input);
            if (spaced.Success)
            {
                string left = CleanArtistForQuery(spaced.Groups["left"].Value);
                string right = CleanTitleForQuery(spaced.Groups["right"].Value);
                if (IsUsableSegment(left, minSpaceDelimitedLength: 2) &&
                    IsUsableSegment(right, minSpaceDelimitedLength: 2) &&
                    !IsEditionOrVersionSuffix(right))
                {
                    artist = left;
                    title = right;
                    isSpacedSeparator = true;
                    return true;
                }
            }

            var unspaced = UnspacedDashSplitRegex.Match(input);
            if (unspaced.Success)
            {
                string rawLeft = unspaced.Groups["left"].Value.Trim();
                string rawRight = unspaced.Groups["right"].Value.Trim();

                string coreLeft = BracketStripCheckRegex.Replace(rawLeft, string.Empty).Trim();
                string coreRight = BracketStripCheckRegex.Replace(rawRight, string.Empty).Trim();

                bool looksLikeMultiWordPair = coreLeft.Contains(' ') || coreRight.Contains(' ') ||
                                              (ContainsUnspacedScript(coreLeft) && ContainsUnspacedScript(coreRight) &&
                                               coreLeft.Length >= 2 && coreRight.Length >= 2);
                bool rightIsPureDigits = coreRight.Length > 0 && coreRight.All(char.IsDigit);

                if (looksLikeMultiWordPair && !rightIsPureDigits && coreLeft.Length >= 2 && coreRight.Length >= 2)
                {
                    string left = CleanArtistForQuery(rawLeft);
                    string right = CleanTitleForQuery(rawRight);
                    if (IsUsableSegment(left, minSpaceDelimitedLength: 2) &&
                        IsUsableSegment(right, minSpaceDelimitedLength: 2) &&
                        !IsEditionOrVersionSuffix(right))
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

    /// <summary>
    /// Extracts alternate dual-script or slash-separated title segments while ignoring noise and version-tag groups.
    /// </summary>
    public static List<TitleAlias> ExtractTitleAliases(string cleanedTitle)
    {
        var aliases = new List<TitleAlias>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string input = NormalizeForQuery(cleanedTitle);
        if (input.Length == 0)
            return aliases;

        string fullNorm = NormalizeComparison(input);
        seen.Add(fullNorm);

        void AddAlias(string candidate, bool altScript)
        {
            string cleaned = CleanTitleForQuery(StripFeaturing(candidate));
            string norm = NormalizeComparison(cleaned);
            if (norm.Length == 0 || !seen.Add(norm))
                return;

            if (!IsUsableSegment(cleaned, minSpaceDelimitedLength: 2))
                return;

            if (LooksNoiseOnly(norm) || ContainsOnlyVersionTag(norm))
                return;

            aliases.Add(new TitleAlias(cleaned, altScript));
        }

        // Pattern 1: "Original Title / English Title" or "Title ｜ Alias"
        try
        {
            string[] slashParts = AliasSlashSplitRegex.Split(input);
            if (slashParts.Length >= 2)
            {
                ScriptFamily firstScript = DetectScripts(slashParts[0]);
                for (int i = 0; i < slashParts.Length; i++)
                {
                    ScriptFamily partScript = DetectScripts(slashParts[i]);
                    bool differs = firstScript != ScriptFamily.None && partScript != ScriptFamily.None && firstScript != partScript;
                    AddAlias(slashParts[i], differs);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Ignore pathological input
        }

        // Pattern 2: "Main Title (Alternate Script Title)"
        var outerBuilder = new StringBuilder(input.Length);
        var bracketSegments = new List<string>();
        int idx = 0;
        while (idx < input.Length)
        {
            char open = input[idx];
            if (TryGetMatchingCloseBracket(open, out char close))
            {
                int end = FindMatchingClose(input, idx, open, close);
                if (end > idx)
                {
                    bracketSegments.Add(input.Substring(idx + 1, end - idx - 1));
                    outerBuilder.Append(' ');
                    idx = end + 1;
                    continue;
                }
            }

            outerBuilder.Append(input[idx]);
            idx++;
        }

        string outerText = CollapseSpaces(outerBuilder.ToString());
        ScriptFamily outerScripts = DetectScripts(outerText);
        if (bracketSegments.Count > 0 && outerText.Length > 0)
        {
            foreach (string seg in bracketSegments)
            {
                string segNorm = NormalizeComparison(seg);
                if (segNorm.Length == 0 || ContainsNoiseKeyword(segNorm) || ContainsAnyVersionTag(segNorm))
                    continue;

                if (seg.Contains("feat", StringComparison.OrdinalIgnoreCase) || seg.Contains("ft.", StringComparison.OrdinalIgnoreCase))
                    continue;

                ScriptFamily segScripts = DetectScripts(seg);
                bool crossScript = outerScripts != ScriptFamily.None &&
                                   segScripts != ScriptFamily.None &&
                                   (outerScripts & segScripts) == 0;

                if (crossScript)
                {
                    AddAlias(outerText, false);
                    AddAlias(seg, true);
                }
            }
        }

        return aliases;
    }

    public static bool ContainsAnyVersionTag(string normalizedText)
    {
        if (string.IsNullOrEmpty(normalizedText))
            return false;

        string padded = $" {normalizedText} ";
        foreach (string tag in AllVersionTags)
        {
            if (ContainsTag(padded, normalizedText, tag))
                return true;
        }

        return false;
    }

    public static bool ContainsTag(string paddedNormalized, string rawNormalized, string tag)
    {
        string normTag = NormalizeComparison(tag);
        if (normTag.Length == 0)
            return false;

        if (ContainsUnspacedScript(normTag))
            return rawNormalized.Contains(normTag, StringComparison.Ordinal);

        return paddedNormalized.Contains($" {normTag} ", StringComparison.Ordinal);
    }

    public static bool ContainsUnspacedScript(string text)
        => (DetectScripts(text) & (ScriptFamily.CjkOrKana | ScriptFamily.ThaiOrSea)) != 0;

    public static bool ContainsUnspacedOrHangulScript(string text)
        => (DetectScripts(text) & (ScriptFamily.CjkOrKana | ScriptFamily.ThaiOrSea | ScriptFamily.Hangul)) != 0;

    public static bool ContainsScript(string text, ScriptFamily family)
        => (DetectScripts(text) & family) != 0;

    public static ScriptFamily DetectScripts(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return ScriptFamily.None;

        ScriptFamily flags = ScriptFamily.None;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if ((cp >= 0x0041 && cp <= 0x024F) || (cp >= 0x1E00 && cp <= 0x1EFF))
                flags |= ScriptFamily.Latin;
            else if (cp >= 0x0400 && cp <= 0x052F)
                flags |= ScriptFamily.Cyrillic;
            else if (cp >= 0x0370 && cp <= 0x03FF)
                flags |= ScriptFamily.Greek;
            else if (cp >= 0x0590 && cp <= 0x05FF)
                flags |= ScriptFamily.Hebrew;
            else if ((cp >= 0x0600 && cp <= 0x06FF) || (cp >= 0x0750 && cp <= 0x077F))
                flags |= ScriptFamily.Arabic;
            else if (cp >= 0x0900 && cp <= 0x0DFF)
                flags |= ScriptFamily.Indic;
            else if ((cp >= 0x0E00 && cp <= 0x0EFF) || (cp >= 0x1000 && cp <= 0x109F) || (cp >= 0x1780 && cp <= 0x17FF))
                flags |= ScriptFamily.ThaiOrSea;
            else if ((cp >= 0x1100 && cp <= 0x11FF) || (cp >= 0x3130 && cp <= 0x318F) || (cp >= 0xAC00 && cp <= 0xD7AF))
                flags |= ScriptFamily.Hangul;
            else if ((cp >= 0x3040 && cp <= 0x30FF) || (cp >= 0x31F0 && cp <= 0x31FF) ||
                     (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x4E00 && cp <= 0x9FFF) ||
                     (cp >= 0xF900 && cp <= 0xFAFF))
                flags |= ScriptFamily.CjkOrKana;
        }

        return flags;
    }

    public static bool ContainsVietnameseSpecificChars(string text)
    {
        foreach (char c in text)
        {
            if (c is 'ă' or 'â' or 'đ' or 'ê' or 'ô' or 'ơ' or 'ư' or
                'Ă' or 'Â' or 'Đ' or 'Ê' or 'Ô' or 'Ơ' or 'Ư' ||
                (c >= '\u1EA0' && c <= '\u1EF9'))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsUsableSegment(string text, int minSpaceDelimitedLength = 2)
    {
        string norm = NormalizeComparison(text);
        if (norm.Length == 0)
            return false;

        if (ContainsUnspacedOrHangulScript(norm))
            return true;

        return norm.Length >= minSpaceDelimitedLength;
    }

    public static List<string> GetGraphemeClusters(string text)
    {
        var list = new List<string>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            if (enumerator.Current is string elem)
                list.Add(elem);
        }

        return list;
    }

    private static bool IsEditionOrVersionSuffix(string text)
    {
        string norm = NormalizeComparison(text);
        if (norm.Length == 0)
            return true;

        try
        {
            if (EditionLeadingPhraseRegex.IsMatch(text.Trim()) || YearOrOrdinalRegex.IsMatch(norm))
                return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return true;

        bool hasStandalone = false;
        bool hasMultiWordMarker = false;
        foreach (string token in tokens)
        {
            if (YearOrOrdinalRegex.IsMatch(token))
                continue;

            if (!EditionSuffixWords.Contains(token))
                return false;

            if (StandaloneEditionWords.Contains(token))
                hasStandalone = true;

            if (MultiWordEditionMarkers.Contains(token))
                hasMultiWordMarker = true;
        }

        return hasStandalone || (tokens.Length >= 2 && hasMultiWordMarker);
    }

    private static string StripNoiseBrackets(string input)
    {
        var sb = new StringBuilder(input.Length);
        int i = 0;

        while (i < input.Length)
        {
            char open = input[i];
            if (TryGetMatchingCloseBracket(open, out char close))
            {
                int end = FindMatchingClose(input, i, open, close);
                if (end > i)
                {
                    string inner = input.Substring(i + 1, end - i - 1);
                    string innerNorm = NormalizeComparison(inner);

                    // Always preserve groups containing any identity-defining version tag
                    bool hasVersionTag = ContainsAnyVersionTag(innerNorm);
                    bool isNoise = !hasVersionTag && ContainsNoiseKeyword(innerNorm);

                    if (isNoise)
                    {
                        sb.Append(' ');
                        i = end + 1;
                        continue;
                    }

                    sb.Append(input, i, end - i + 1);
                    i = end + 1;
                    continue;
                }
            }

            sb.Append(input[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool TryGetMatchingCloseBracket(char open, out char close)
    {
        switch (open)
        {
            case '(': close = ')'; return true;
            case '[': close = ']'; return true;
            case '【': close = '】'; return true;
            case '〔': close = '〕'; return true;
            default: close = '\0'; return false;
        }
    }

    private static int FindMatchingClose(string text, int startIndex, char open, char close)
    {
        int depth = 0;
        for (int i = startIndex; i < text.Length; i++)
        {
            if (text[i] == open)
                depth++;
            else if (text[i] == close)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static bool ContainsNoiseKeyword(string normalizedInner)
    {
        if (normalizedInner.Length == 0)
            return false;

        string padded = $" {normalizedInner} ";
        foreach (string kw in NoiseKeywords)
        {
            if (ContainsTag(padded, normalizedInner, kw))
                return true;
        }

        return false;
    }

    private static bool LooksNoiseOnly(string normalized)
    {
        if (normalized.Length == 0)
            return true;

        if (ContainsNoiseKeyword(normalized))
        {
            string stripped = normalized;
            foreach (string kw in NoiseKeywords)
                stripped = stripped.Replace(NormalizeComparison(kw), " ", StringComparison.Ordinal);

            return CollapseSpaces(stripped).Length == 0;
        }

        return false;
    }

    private static bool ContainsOnlyVersionTag(string normalized)
    {
        foreach (string tag in AllVersionTags)
        {
            if (string.Equals(normalized, NormalizeComparison(tag), StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsStrippableInvisibleChar(char c)
        => c is '\u00AD' // soft hyphen
            or '\u061C'  // Arabic letter mark
            or '\u200B'  // zero-width space
            or '\u200E'  // LRM
            or '\u200F'  // RLM
            or '\u2060'  // word joiner
            or '\uFEFF'  // BOM
            || (c >= '\u202A' && c <= '\u202E') // BiDi embedding/override
            || (c >= '\u2066' && c <= '\u2069'); // BiDi isolate

    private static bool IsOptionalVocalizationMark(char c)
        => (c >= '\u0591' && c <= '\u05BD') || c == '\u05BF' ||
           c == '\u05C1' || c == '\u05C2' || c == '\u05C4' || c == '\u05C5' || c == '\u05C7' || // Hebrew niqqud/cantillation
           (c >= '\u064B' && c <= '\u065F') || c == '\u0670' || (c >= '\u06D6' && c <= '\u06ED'); // Arabic tashkeel

    private static string RecomposeThaiSaraAm(string text)
    {
        if (text.IndexOf('\u0E4D') < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\u0E4D')
            {
                if (i + 1 < text.Length && text[i + 1] == '\u0E32')
                {
                    sb.Append('\u0E33');
                    i++;
                    continue;
                }

                if (i + 2 < text.Length &&
                    text[i + 1] is >= '\u0E48' and <= '\u0E4B' &&
                    text[i + 2] == '\u0E32')
                {
                    sb.Append(text[i + 1]);
                    sb.Append('\u0E33');
                    i += 2;
                    continue;
                }
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static char FoldSafeScriptChar(char c)
        => c switch
        {
            'ё' => 'е',
            'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
            'ى' or 'ی' => 'ي',
            'ک' => 'ك',
            _ => c
        };

    private static bool IsBasicLatinLetter(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    private static string CollapseSpaces(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        try
        {
            return MultiSpaceRegex.Replace(text, " ").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return text.Trim();
        }
    }
}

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

                string text = lineMatch.Groups[2].Value.Trim();
                if (text.Length == 0)
                    continue;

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

        if (parsed.Count == 1)
        {
            string normSingle = MetadataNormalizer.NormalizeComparison(parsed[0].Text);
            if (normSingle.Length == 0 || PlaceholderOnlyTexts.Contains(normSingle))
                return ([], "stub_lrc");

            if (expectedDurationSeconds is > 45.0)
                return ([], "stub_single_line");
        }

        bool allZero = parsed.Count >= 2 && parsed.All(l => l.TimeSeconds <= 0.001);
        if (allZero)
            return ([], "invalid_timestamps");

        if (expectedDurationSeconds is > 10.0 && parsed.Count >= 3)
        {
            double maxAllowed = expectedDurationSeconds.Value + 10.0;
            int overflowCount = parsed.Count(l => l.TimeSeconds > maxAllowed);
            if ((double)overflowCount / parsed.Count > 0.40)
                return ([], "timestamp_overflow");
        }

        return (parsed, null);
    }
}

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
        bool queryHasInstrumentalTag = MetadataNormalizer.ContainsTag(paddedQTag, normQTag, "instrumental") ||
                                       MetadataNormalizer.ContainsTag(paddedQTag, normQTag, "inst");

        if (HasVersionTagMismatch(
                paddedQTag,
                normQTag,
                paddedCTag,
                normCTag,
                isInstrumental,
                hardRejectSoftTags: false,
                out string? mismatchTag,
                out double softVersionPenalty))
        {
            return Reject($"version_mismatch:{mismatchTag}", durDiff);
        }

        double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, isInstrumental && queryHasInstrumentalTag);
        if (titleSim < MinTitleSimilarity)
            return Reject($"low_title_sim_{titleSim:0.00}", durDiff);

        double artistSim = 0.0;
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            if (IsRejectedTributeArtist(queryArtist, candidateArtist))
                return Reject("tribute_artist", durDiff);

            artistSim = GetBestArtistSimilarity(queryArtist, candidateArtist);
            if (artistSim < MinArtistSimilarity)
                return Reject($"low_artist_sim_{artistSim:0.00}", durDiff);
        }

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
            double titleSim = ComputeTitleSimilarity(queryTitle, candidateTitle, stripInstrumentalFromQuery: false);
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
        foreach (string indicator in MetadataNormalizer.TributeArtistIndicators)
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
        out string? mismatchTag,
        out double softPenalty)
    {
        mismatchTag = null;
        softPenalty = 0.0;

        foreach (string[] group in MetadataNormalizer.HardVersionTagGroups)
        {
            bool isInstGroup = string.Equals(group[0], "instrumental", StringComparison.Ordinal);
            bool qHas = group.Any(tag => MetadataNormalizer.ContainsTag(paddedQTag, rawQTag, tag));
            bool cHas = group.Any(tag => MetadataNormalizer.ContainsTag(paddedCTag, rawCTag, tag)) ||
                        (isInstGroup && isInstrumental);
            if (qHas != cHas)
            {
                mismatchTag = group[0];
                return true;
            }
        }

        foreach (string tag in MetadataNormalizer.SoftVersionTags)
        {
            if (MetadataNormalizer.ContainsTag(paddedQTag, rawQTag, tag) !=
                MetadataNormalizer.ContainsTag(paddedCTag, rawCTag, tag))
            {
                if (hardRejectSoftTags)
                {
                    mismatchTag = tag;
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
        bool stripInstrumentalFromQuery)
    {
        string qRem = MetadataNormalizer.StripRemasterText(queryTitle);
        string cRem = MetadataNormalizer.StripRemasterText(candidateTitle);
        string qBase = MetadataNormalizer.StripRemasterText(MetadataNormalizer.StripFeaturing(queryTitle));
        string cBase = MetadataNormalizer.StripRemasterText(MetadataNormalizer.StripFeaturing(candidateTitle));

        if (stripInstrumentalFromQuery)
        {
            qBase = MetadataNormalizer.StripInstrumentalTag(qBase);
        }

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

        foreach (string indicator in MetadataNormalizer.TributeArtistIndicators)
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

internal sealed class LrclibRateLimiter(int interRequestDelayMs)
{
    private readonly object _lock = new();
    private long _blockedUntilTick;
    private long _nextRequestAllowedTick;
    private int _consecutiveThrottles;

    public bool IsBlocked(out TimeSpan remaining)
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            long diff = _blockedUntilTick - now;
            if (diff > 0)
            {
                remaining = TimeSpan.FromMilliseconds(diff);
                return true;
            }

            remaining = TimeSpan.Zero;
            return false;
        }
    }

    public async Task WaitPacingAsync(CancellationToken ct)
    {
        if (interRequestDelayMs <= 0)
            return;

        int waitMs;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            long target = Math.Max(now, _nextRequestAllowedTick);
            waitMs = (int)Math.Clamp(target - now, 0, interRequestDelayMs);
            _nextRequestAllowedTick = target + interRequestDelayMs;
        }

        if (waitMs > 0)
            await Task.Delay(waitMs, ct);
    }

    public void RecordSuccess()
    {
        lock (_lock)
        {
            _consecutiveThrottles = 0;
        }
    }

    public long RecordThrottle(HttpStatusCode statusCode, long? retryAfterMs)
    {
        lock (_lock)
        {
            _consecutiveThrottles = Math.Min(_consecutiveThrottles + 1, 10);
            long defaultBackoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(_consecutiveThrottles - 1, 3)));
            long minBackoffMs = statusCode == HttpStatusCode.ServiceUnavailable ? 5_000L : 15_000L;
            long backoffMs = retryAfterMs.HasValue
                ? Math.Clamp(retryAfterMs.Value, minBackoffMs, 300_000L)
                : defaultBackoffMs;

            long candidateUntil = Environment.TickCount64 + backoffMs;
            if (candidateUntil > _blockedUntilTick)
                _blockedUntilTick = candidateUntil;

            return Math.Max(1_000L, _blockedUntilTick - Environment.TickCount64);
        }
    }
}

public sealed class LyricsEngine : IDisposable
{
    public const int MaxRequestsPerTrack = 5;
    public const int MaxCacheEntries = 400;
    public const double DurationCacheToleranceSeconds = 2.5;
    public const int MaxRetainedCandidates = 5;

    private const int DefaultInterRequestDelayMs = 250;
    private const int RequestTimeoutSeconds = 5;
    private const int TrackLookupBudgetMs = 8_000;
    private const long MissCacheTtlMs = 30 * 60 * 1000L;
    private const int LrclibSearchCap = 20;

    private static readonly TrackCacheEntry EmptyInitialEntry = new([], 0, TrackStatus.NotFound, 0, 0, false, false, false, 0, false);
    private static readonly TrackCacheEntry LoadingEntry = new([], 0, TrackStatus.Loading, 0, 0, false, false, false, 0, false);

    private readonly HttpClient _http;
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception, string>? _logWarn;
    private readonly LrclibRateLimiter _rateLimiter;
    private readonly TimeSpan _trackBudget;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, List<CacheBucket>> _cache = new(StringComparer.Ordinal);

    private string _currentBaseKey = string.Empty;
    private double? _currentDuration;
    private TrackCacheEntry _currentEntry = EmptyInitialEntry;
    private int _disposed;

    public LyricsEngine(
        string? userAgent = null,
        Action<string>? logInfo = null,
        Action<Exception, string>? logWarn = null)
        : this(userAgent, logInfo, logWarn, httpHandler: null, interRequestDelayMs: DefaultInterRequestDelayMs)
    {
    }

    public LyricsEngine(
        string? userAgent,
        Action<string>? logInfo,
        Action<Exception, string>? logWarn,
        HttpMessageHandler? httpHandler)
        : this(userAgent, logInfo, logWarn, httpHandler, interRequestDelayMs: DefaultInterRequestDelayMs)
    {
    }

    public LyricsEngine(
        string? userAgent,
        Action<string>? logInfo,
        Action<Exception, string>? logWarn,
        HttpMessageHandler? httpHandler,
        int interRequestDelayMs,
        int trackBudgetMs = TrackLookupBudgetMs,
        int requestTimeoutSeconds = RequestTimeoutSeconds)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;
        _rateLimiter = new LrclibRateLimiter(Math.Max(0, interRequestDelayMs));
        _trackBudget = TimeSpan.FromMilliseconds(Math.Clamp(trackBudgetMs, 500, 30_000));

        if (httpHandler != null)
        {
            _http = new HttpClient(httpHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 30))
            };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 10))
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 30))
            };
        }

        string pluginAgent = BuildPluginUserAgent();
        bool added = !string.IsNullOrWhiteSpace(userAgent) &&
                     _http.DefaultRequestHeaders.UserAgent.TryParseAdd($"{pluginAgent} {userAgent.Trim()}");
        if (!added)
        {
            _http.DefaultRequestHeaders.UserAgent.Clear();
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd(pluginAgent);
        }
    }

    public int CandidateCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _currentEntry.Candidates.Count;
            }
        }
    }

    public int SelectedCandidateIndex
    {
        get
        {
            lock (_cacheLock)
            {
                return _currentEntry.SelectedIndex;
            }
        }
    }

    public bool SelectNextCandidate()
    {
        lock (_cacheLock)
        {
            if (_currentEntry.Candidates.Count < 2)
                return false;

            int nextIdx = (_currentEntry.SelectedIndex + 1) % _currentEntry.Candidates.Count;
            var updated = _currentEntry with { SelectedIndex = nextIdx, LastAccessTick = Environment.TickCount64 };
            _currentEntry = updated;
            UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, updated);
            return true;
        }
    }

    public bool IsRateLimited(out TimeSpan remaining)
        => _rateLimiter.IsBlocked(out remaining);

    public bool IsTrackCached(
        string rawTitle,
        string rawArtist,
        double? durationSeconds = null,
        string? rawAlbum = null)
    {
        string baseKey = BuildBaseCacheKey(rawTitle, rawArtist);
        if (baseKey.Length == 0)
            return false;

        bool hasAlbum = !string.IsNullOrWhiteSpace(rawAlbum);
        bool hasDuration = durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value);
        long now = Environment.TickCount64;

        lock (_cacheLock)
        {
            if (TryFindBucketLocked(baseKey, durationSeconds, out var bucket))
            {
                return IsBucketFreshLocked(bucket.Entry, hasAlbum, hasDuration, now);
            }
        }

        return false;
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

        string title = MetadataNormalizer.NormalizeForQuery(rawTitle);
        string artist = MetadataNormalizer.NormalizeForQuery(rawArtist);
        string album = MetadataNormalizer.NormalizeForQuery(rawAlbum);
        if (title.Length == 0)
            return;

        bool hasAlbum = album.Length > 0;
        bool hasDuration = durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value);
        double? validDuration = hasDuration ? durationSeconds : null;
        string baseKey = BuildBaseCacheKey(title, artist);
        long now = Environment.TickCount64;

        int priorFailures = 0;
        bool enrichmentRetried = false;
        bool isEnrichmentRetry = false;

        lock (_cacheLock)
        {
            if (TryFindBucketLocked(baseKey, validDuration, out var cached))
            {
                if (IsBucketFreshLocked(cached.Entry, hasAlbum, hasDuration, now))
                {
                    var touched = cached.Entry with { LastAccessTick = now };
                    cached.Entry = touched;
                    _currentBaseKey = baseKey;
                    _currentDuration = cached.DurationSeconds ?? validDuration;
                    _currentEntry = touched;
                    return;
                }

                priorFailures = cached.Entry.FailureCount;
                isEnrichmentRetry = cached.Entry.Status == TrackStatus.NotFound &&
                                    now < cached.Entry.ExpiresOrRetryAtTick &&
                                    !cached.Entry.EnrichmentRetried &&
                                    ((!cached.Entry.HadAlbum && hasAlbum && cached.Entry.AllowAlbumEnrichmentRetry) ||
                                     (!cached.Entry.HadDuration && hasDuration));
                enrichmentRetried = cached.Entry.EnrichmentRetried || isEnrichmentRetry;
            }

            bool trackChanged = !string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) ||
                                !AreDurationsClose(_currentDuration, validDuration);
            if (trackChanged || _currentEntry.Status != TrackStatus.Found)
            {
                _currentBaseKey = baseKey;
                _currentDuration = validDuration;
                _currentEntry = LoadingEntry;
            }
        }

        // Respect shared host-wide 429/503 circuit breaker before sending any HTTP request
        if (_rateLimiter.IsBlocked(out TimeSpan blockedFor))
        {
            var limitedEntry = new TrackCacheEntry(
                [], 0, TrackStatus.RateLimited, Environment.TickCount64 + (long)blockedFor.TotalMilliseconds,
                priorFailures, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreActiveOnlyIfCurrent(baseKey, validDuration, limitedEntry);
            _logInfo?.Invoke($"LRCLIB lookup skipped for '{title}' (global cooldown {Math.Max(1, (int)Math.Ceiling(blockedFor.TotalSeconds))}s remaining).");
            return;
        }

        long startTick = Stopwatch.GetTimestamp();
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(_trackBudget);
        CancellationToken effectiveCt = budgetCts.Token;

        var ctx = AdaptiveQueryPlanner.CreateContext(title, artist, album, validDuration);
        var pool = new Dictionary<string, PooledCandidate>(StringComparer.Ordinal);
        var seenQueries = new HashSet<string>(StringComparer.Ordinal);

        RejectionSummary? bestRejection = null;
        Exception? lastTransientError = null;
        HttpStatusCode? throttleStatus = null;
        long? throttleRetryAfterMs = null;
        bool sawInstrumental = false;
        int requestCount = 0;

        try
        {
            async Task<QueryStepOutcome> ExecutePlanAsync(LookupPlan plan)
            {
                if (requestCount >= MaxRequestsPerTrack)
                    return QueryStepOutcome.BudgetExhausted;

                string dedupKey = BuildPlanDedupKey(plan);
                if (!seenQueries.Add(dedupKey))
                    return QueryStepOutcome.Skipped;

                effectiveCt.ThrowIfCancellationRequested();
                await _rateLimiter.WaitPacingAsync(effectiveCt);
                requestCount++;

                try
                {
                    var outcome = plan.Kind switch
                    {
                        LookupKind.ExactGet => await QueryExactGetAsync(plan, validDuration, effectiveCt),
                        LookupKind.StructuredSearch => await QueryStructuredSearchAsync(plan, validDuration, effectiveCt),
                        _ => await QueryBroadSearchAsync(plan, validDuration, effectiveCt)
                    };

                    _rateLimiter.RecordSuccess();

                    foreach (var accepted in outcome.Accepted)
                    {
                        if (!pool.TryGetValue(accepted.PoolKey, out var existing) || CompareCandidates(accepted, existing) > 0)
                            pool[accepted.PoolKey] = accepted;
                    }

                    if (outcome.BestRejection != null)
                        bestRejection = PickCloserRejection(bestRejection, outcome.BestRejection);

                    if (outcome.SawInstrumental)
                    {
                        sawInstrumental = true;
                        if (plan.Kind == LookupKind.ExactGet && outcome.InstrumentalScore >= 75.0 && pool.Count == 0)
                            return QueryStepOutcome.ExactInstrumentalStop;
                    }

                    return pool.Count > 0 ? QueryStepOutcome.FoundWinner :
                           outcome.RawItemCount >= LrclibSearchCap ? QueryStepOutcome.SaturatedMiss :
                           outcome.RawItemCount == 0 ? QueryStepOutcome.EmptyMiss :
                           QueryStepOutcome.RejectedMiss;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (LrclibThrottleException ex)
                {
                    lastTransientError = ex;
                    throttleStatus = ex.StatusCode;
                    throttleRetryAfterMs = ex.RetryAfterMs;
                    return QueryStepOutcome.Throttled;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ObjectDisposedException)
                {
                    lastTransientError = ex;
                    return QueryStepOutcome.TransientFailure;
                }
            }

            // Step 1: smart entry call (exact album get vs direct structured search)
            var step1Result = await ExecutePlanAsync(ctx.PrimaryEntryPlan);
            if (step1Result is QueryStepOutcome.FoundWinner or QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                goto Finalize;

            // Step 2: escalate only if Step 1 warrants it (skip get-no-album after an unsaturated search)
            if (ctx.PrimaryEntryPlan.Kind == LookupKind.ExactGet)
            {
                var step2 = await ExecutePlanAsync(ctx.StructuredSearchPlan);
                if (step2 is QueryStepOutcome.FoundWinner or QueryStepOutcome.Throttled)
                    goto Finalize;
            }
            else if (step1Result == QueryStepOutcome.SaturatedMiss && ctx.PrecisionGetNoAlbumPlan != null)
            {
                var step2 = await ExecutePlanAsync(ctx.PrecisionGetNoAlbumPlan);
                if (step2 is QueryStepOutcome.FoundWinner or QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                    goto Finalize;
            }

            // Step 3 & 4: signal-driven alternate hypotheses, reserving 1 slot for broad fallback when applicable
            int broadReserve = ctx.BroadPlans.Count > 0 ? 1 : 0;
            bool splitReturnedEmpty = false;

            foreach (var altPlan in ctx.AlternateStrictPlans)
            {
                if (requestCount >= MaxRequestsPerTrack - broadReserve)
                    break;

                if (altPlan.OnlyIfSplitEmpty && !splitReturnedEmpty)
                    continue;

                var altOutcome = await ExecutePlanAsync(altPlan);
                if (altPlan.IsSplitPrimary && altOutcome == QueryStepOutcome.EmptyMiss)
                    splitReturnedEmpty = true;

                if (altOutcome is QueryStepOutcome.FoundWinner or QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                    goto Finalize;
            }

            // Step 5: reserved high-confidence broad q= fallback (uses remaining budget up to hard cap 5)
            foreach (var broadPlan in ctx.BroadPlans)
            {
                if (requestCount >= MaxRequestsPerTrack)
                    break;

                var broadOutcome = await ExecutePlanAsync(broadPlan);
                if (broadOutcome is QueryStepOutcome.FoundWinner or QueryStepOutcome.Throttled)
                    goto Finalize;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_cacheLock)
            {
                if (string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) &&
                    AreDurationsClose(_currentDuration, validDuration) &&
                    _currentEntry.Status == TrackStatus.Loading)
                {
                    _currentBaseKey = string.Empty;
                    _currentDuration = null;
                    _currentEntry = EmptyInitialEntry;
                }
            }
            throw;
        }
        catch (OperationCanceledException)
        {
            lastTransientError ??= new TimeoutException($"LRCLIB track lookup exceeded {_trackBudget.TotalSeconds:0.#}s budget.");
        }

    Finalize:
        if (Volatile.Read(ref _disposed) != 0)
            return;

        long elapsedMs = (long)Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;

        if (pool.Count > 0)
        {
            var ranked = pool.Values.ToList();
            ranked.Sort((a, b) => CompareCandidates(b, a));

            var topCandidates = ranked
                .Take(MaxRetainedCandidates)
                .Select(c => new LyricMatchCandidate(
                    c.LrclibId,
                    c.Title,
                    c.Artist,
                    c.Album,
                    c.DurationSeconds,
                    c.Evaluation.Score,
                    c.StepLabel,
                    c.Lines))
                .ToList();

            var winner = topCandidates[0];
            var foundEntry = new TrackCacheEntry(
                topCandidates, 0, TrackStatus.Found, 0, 0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, foundEntry);

            _logInfo?.Invoke(
                $"Loaded {winner.Lines.Count} synced line(s) for '{title}' -> '{winner.Title}' by '{winner.Artist}' " +
                $"(score={winner.Score:0.0}, step={winner.StepLabel}, calls={requestCount}, {elapsedMs}ms, altMatches={Math.Max(0, topCandidates.Count - 1)}{(isEnrichmentRetry ? ", enriched" : string.Empty)}).");
            return;
        }

        if (throttleStatus.HasValue)
        {
            long backoffMs = _rateLimiter.RecordThrottle(throttleStatus.Value, throttleRetryAfterMs);
            int failureCount = Math.Min(priorFailures + 1, 10);
            var limitedEntry = new TrackCacheEntry(
                [], 0, TrackStatus.RateLimited, Environment.TickCount64 + backoffMs,
                failureCount, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, limitedEntry);

            _logWarn?.Invoke(
                lastTransientError ?? new HttpRequestException($"LRCLIB returned HTTP {(int)throttleStatus.Value}."),
                $"LRCLIB throttled ({(int)throttleStatus.Value}) on '{title}'; global cooldown {Math.Max(1, backoffMs / 1000)}s (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        if (lastTransientError != null)
        {
            int failureCount = Math.Min(priorFailures + 1, 10);
            long backoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(failureCount - 1, 3)));
            var retryEntry = new TrackCacheEntry(
                [], 0, TrackStatus.TransientError, Environment.TickCount64 + backoffMs,
                failureCount, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, retryEntry);
            _logWarn?.Invoke(
                lastTransientError,
                $"LRCLIB lookup failed for '{title}'; retrying in {Math.Max(1, backoffMs / 1000)}s (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        if (sawInstrumental)
        {
            var instEntry = new TrackCacheEntry(
                [], 0, TrackStatus.Instrumental, Environment.TickCount64 + MissCacheTtlMs,
                0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, instEntry);
            _logInfo?.Invoke($"Track '{title}' by '{artist}' marked instrumental on LRCLIB (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        bool allowAlbumEnrichmentRetry = ctx.CouldUseAlbumGet ||
            (bestRejection?.Reason.StartsWith("below_", StringComparison.Ordinal) == true);
        var missEntry = new TrackCacheEntry(
            [], 0, TrackStatus.NotFound, Environment.TickCount64 + MissCacheTtlMs,
            0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, allowAlbumEnrichmentRetry);
        StoreEntry(baseKey, validDuration, missEntry);

        string rejectInfo = bestRejection == null
            ? "no_candidates"
            : $"best_rejected='{bestRejection.Title}' by '{bestRejection.Artist}' reason={bestRejection.Reason}";
        _logInfo?.Invoke(
            $"No reliable synced lyrics for '{title}' by '{artist}' (calls={requestCount}, {elapsedMs}ms, {rejectInfo}).");
    }

    public LyricWindow GetWindowAt(double currentTimeSeconds)
    {
        TrackCacheEntry entry;
        lock (_cacheLock)
        {
            entry = _currentEntry;
        }

        var activeLines = entry.ActiveLines;
        if (activeLines.Count == 0)
        {
            string message = entry.Status switch
            {
                TrackStatus.Loading => "Loading lyrics...",
                TrackStatus.Instrumental => "♪ Instrumental",
                TrackStatus.RateLimited => "Lyrics rate-limited — retrying...",
                TrackStatus.TransientError => "Lyrics unavailable — retrying...",
                _ => "No synced lyrics found"
            };
            return new LyricWindow(string.Empty, message, string.Empty);
        }

        double time = double.IsFinite(currentTimeSeconds) ? Math.Max(0, currentTimeSeconds) : 0;

        int activeIndex = -1;
        for (int i = 0; i < activeLines.Count; i++)
        {
            if (activeLines[i].TimeSeconds <= time)
                activeIndex = i;
            else
                break;
        }

        if (activeIndex == -1)
            return new LyricWindow(string.Empty, "♪ ...", activeLines[0].Text);

        string prev = activeIndex > 0 ? activeLines[activeIndex - 1].Text : string.Empty;
        string curr = activeLines[activeIndex].Text;
        string next = activeIndex + 1 < activeLines.Count ? activeLines[activeIndex + 1].Text : string.Empty;
        return new LyricWindow(prev, curr, next);
    }

    private async Task<QueryOutcome> QueryExactGetAsync(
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

        if (durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value))
            queryParts.Add($"duration={((int)Math.Round(durationSeconds.Value)).ToString(CultureInfo.InvariantCulture)}");

        string url = $"https://lrclib.net/api/get?{string.Join("&", queryParts)}";
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryOutcome.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return QueryOutcome.Empty;

        var accepted = new List<PooledCandidate>(1);
        RejectionSummary? rejection = null;
        bool sawInst = false;
        double instScore = 0.0;

        EvaluateItem(doc.RootElement, plan, durationSeconds, accepted, ref rejection, ref sawInst, ref instScore);
        return new QueryOutcome(1, accepted, rejection, sawInst, instScore);
    }

    private Task<QueryOutcome> QueryStructuredSearchAsync(
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        var queryParts = new List<string> { $"track_name={Uri.EscapeDataString(plan.QueryTitle)}" };
        if (!string.IsNullOrWhiteSpace(plan.QueryArtist))
            queryParts.Add($"artist_name={Uri.EscapeDataString(plan.QueryArtist)}");

        string url = $"https://lrclib.net/api/search?{string.Join("&", queryParts)}";
        return QuerySearchArrayAsync(url, plan, durationSeconds, ct);
    }

    private Task<QueryOutcome> QueryBroadSearchAsync(
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(plan.BroadQuery)}";
        return QuerySearchArrayAsync(url, plan, durationSeconds, ct);
    }

    private async Task<QueryOutcome> QuerySearchArrayAsync(
        string url,
        LookupPlan plan,
        double? durationSeconds,
        CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryOutcome.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return QueryOutcome.Empty;

        int rawCount = 0;
        var accepted = new List<PooledCandidate>();
        RejectionSummary? rejection = null;
        bool sawInst = false;
        double instScore = 0.0;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            rawCount++;
            EvaluateItem(item, plan, durationSeconds, accepted, ref rejection, ref sawInst, ref instScore);
        }

        return new QueryOutcome(rawCount, accepted, rejection, sawInst, instScore);
    }

    private static void EvaluateItem(
        JsonElement item,
        LookupPlan plan,
        double? durationSeconds,
        List<PooledCandidate> accepted,
        ref RejectionSummary? bestRejection,
        ref bool sawInstrumental,
        ref double bestInstrumentalScore)
    {
        long? id = GetInt64Property(item, "id");
        string candidateTitle = GetStringProperty(item, "trackName");
        string candidateArtist = GetStringProperty(item, "artistName");
        string candidateAlbum = GetStringProperty(item, "albumName");
        double? candidateDuration = GetDoubleProperty(item, "duration");
        bool isInstrumental = item.TryGetProperty("instrumental", out var instProp) && instProp.ValueKind == JsonValueKind.True;
        string lrc = GetStringProperty(item, "syncedLyrics");

        List<LyricLine> parsedLines = [];
        string? lrcRejection = null;
        if (!string.IsNullOrWhiteSpace(lrc))
        {
            (parsedLines, lrcRejection) = LrcQualityValidator.ParseAndValidate(lrc, durationSeconds ?? candidateDuration);
        }

        bool hasSyncedLyrics = parsedLines.Count > 0;
        bool isBroad = plan.Kind == LookupKind.BroadSearch;

        if (!hasSyncedLyrics && !isInstrumental)
        {
            string reason = lrcRejection ?? (string.IsNullOrWhiteSpace(lrc) ? "plain_only" : "invalid_lrc");
            bestRejection = PickCloserRejection(bestRejection, new RejectionSummary(candidateTitle, candidateArtist, reason, 1));
            return;
        }

        if (isBroad && !hasSyncedLyrics)
            return;

        CandidateEvaluation eval = isBroad
            ? LyricMatcher.EvaluateBroadCandidate(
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
                parsedLines.Count,
                plan.VersionTagTitle)
            : LyricMatcher.EvaluateStrictCandidate(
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
                parsedLines.Count,
                plan.VersionTagTitle);

        double minScore = isBroad ? LyricMatcher.MinBroadAcceptedScore : LyricMatcher.MinAcceptedScore;
        if (!eval.IsAccepted(minScore))
        {
            // Keep large duration gaps from unrelated artists from hiding closer near-miss diagnostics
            int priority = eval.RejectionReason.StartsWith("below_", StringComparison.Ordinal) ? 5
                         : eval.RejectionReason.StartsWith("version_mismatch", StringComparison.Ordinal) ? 4
                         : eval.RejectionReason.StartsWith("duration_diff", StringComparison.Ordinal) &&
                           (eval.DurationDiffSeconds is null || eval.DurationDiffSeconds <= 20.0) ? 4
                         : eval.RejectionReason.StartsWith("low_artist_sim", StringComparison.Ordinal) ? 3
                         : eval.RejectionReason.StartsWith("broad_confidence", StringComparison.Ordinal) ? 3
                         : eval.RejectionReason.StartsWith("duration_diff", StringComparison.Ordinal) ? 2
                         : 1;
            bestRejection = PickCloserRejection(bestRejection, new RejectionSummary(candidateTitle, candidateArtist, eval.RejectionReason, priority));
            return;
        }

        if (hasSyncedLyrics)
        {
            string poolKey = id.HasValue
                ? $"id:{id.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{MetadataNormalizer.NormalizeComparison(candidateTitle)}|{MetadataNormalizer.NormalizeComparison(candidateArtist)}|{MetadataNormalizer.NormalizeComparison(candidateAlbum)}|{(candidateDuration.HasValue ? ((int)Math.Round(candidateDuration.Value)).ToString(CultureInfo.InvariantCulture) : "unk")}";
            accepted.Add(new PooledCandidate(poolKey, id, candidateTitle, candidateArtist, candidateAlbum, candidateDuration, parsedLines, plan.Label, eval));
        }
        else if (isInstrumental)
        {
            sawInstrumental = true;
            if (eval.Score > bestInstrumentalScore)
                bestInstrumentalScore = eval.Score;
        }
    }

    private static int CompareCandidates(PooledCandidate a, PooledCandidate b)
    {
        // Banded comparison keeps strict weak ordering so List<T>.Sort stays transitive
        long scoreBandA = (long)Math.Floor(a.Evaluation.Score / 1.5);
        long scoreBandB = (long)Math.Floor(b.Evaluation.Score / 1.5);
        if (scoreBandA != scoreBandB)
            return scoreBandA.CompareTo(scoreBandB);

        if (a.Evaluation.AlbumMatched != b.Evaluation.AlbumMatched)
            return a.Evaluation.AlbumMatched ? 1 : -1;

        double durA = a.Evaluation.DurationDiffSeconds ?? double.MaxValue;
        double durB = b.Evaluation.DurationDiffSeconds ?? double.MaxValue;
        long durBandA = durA < double.MaxValue ? (long)Math.Round(durA * 2.0) : long.MaxValue;
        long durBandB = durB < double.MaxValue ? (long)Math.Round(durB * 2.0) : long.MaxValue;
        if (durBandA != durBandB)
            return durBandB.CompareTo(durBandA); // smaller duration difference wins

        if (a.Evaluation.LineCount != b.Evaluation.LineCount)
            return a.Evaluation.LineCount.CompareTo(b.Evaluation.LineCount);

        int exactDurCmp = durB.CompareTo(durA); // smaller duration difference wins
        if (exactDurCmp != 0)
            return exactDurCmp;

        return a.Evaluation.Score.CompareTo(b.Evaluation.Score);
    }

    private static RejectionSummary PickCloserRejection(RejectionSummary? current, RejectionSummary incoming)
        => current == null || incoming.Priority > current.Priority ? incoming : current;

    private static string BuildBaseCacheKey(string rawTitle, string rawArtist)
    {
        string normTitle = MetadataNormalizer.NormalizeComparison(rawTitle);
        if (normTitle.Length == 0)
            return string.Empty;

        string normArtist = MetadataNormalizer.NormalizeComparison(rawArtist);
        return $"{normArtist}|{normTitle}";
    }

    private static string BuildPlanDedupKey(LookupPlan plan)
        => $"{plan.Kind}|{MetadataNormalizer.NormalizeComparison(plan.QueryTitle)}|{MetadataNormalizer.NormalizeComparison(plan.QueryArtist)}|{MetadataNormalizer.NormalizeComparison(plan.QueryAlbum)}|{MetadataNormalizer.NormalizeComparison(plan.BroadQuery)}";

    private static bool AreDurationsClose(double? a, double? b)
    {
        if (!a.HasValue && !b.HasValue)
            return true;

        if (!a.HasValue || !b.HasValue)
            return false;

        return Math.Abs(a.Value - b.Value) <= DurationCacheToleranceSeconds;
    }

    private bool TryFindBucketLocked(string baseKey, double? durationSeconds, out CacheBucket match)
    {
        match = null!;
        if (!_cache.TryGetValue(baseKey, out var buckets))
            return false;

        CacheBucket? best = null;
        double bestDiff = double.MaxValue;
        foreach (var bucket in buckets)
        {
            if (AreDurationsClose(bucket.DurationSeconds, durationSeconds))
            {
                double diff = (bucket.DurationSeconds.HasValue && durationSeconds.HasValue)
                    ? Math.Abs(bucket.DurationSeconds.Value - durationSeconds.Value)
                    : 0.0;
                if (best == null || diff < bestDiff)
                {
                    best = bucket;
                    bestDiff = diff;
                }
            }
        }

        if (best != null)
        {
            match = best;
            return true;
        }

        return false;
    }

    private static bool IsBucketFreshLocked(TrackCacheEntry entry, bool hasAlbum, bool hasDuration, long now)
    {
        if (entry.Status == TrackStatus.Found)
            return true;

        if (now >= entry.ExpiresOrRetryAtTick)
            return false;

        bool albumEnriched = !entry.HadAlbum && hasAlbum && entry.AllowAlbumEnrichmentRetry;
        bool durationEnriched = !entry.HadDuration && hasDuration;
        if (entry.Status == TrackStatus.NotFound && !entry.EnrichmentRetried && (albumEnriched || durationEnriched))
        {
            return false;
        }

        return entry.Status is TrackStatus.NotFound or TrackStatus.Instrumental or TrackStatus.TransientError or TrackStatus.RateLimited;
    }

    private void StoreActiveOnlyIfCurrent(string baseKey, double? durationSeconds, TrackCacheEntry entry)
    {
        lock (_cacheLock)
        {
            if (string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) &&
                AreDurationsClose(_currentDuration, durationSeconds))
            {
                _currentEntry = entry;
            }
        }
    }

    private void StoreEntry(string baseKey, double? durationSeconds, TrackCacheEntry entry)
    {
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(baseKey, out var buckets))
            {
                buckets = [];
                _cache[baseKey] = buckets;
            }

            CacheBucket? existing = null;
            foreach (var b in buckets)
            {
                if (AreDurationsClose(b.DurationSeconds, durationSeconds))
                {
                    existing = b;
                    break;
                }
            }

            double? storedDuration;
            if (existing != null)
            {
                existing.DurationSeconds ??= durationSeconds;
                existing.Entry = entry;
                storedDuration = existing.DurationSeconds;
            }
            else
            {
                buckets.Add(new CacheBucket(durationSeconds, entry));
                storedDuration = durationSeconds;
            }

            _currentBaseKey = baseKey;
            _currentDuration = storedDuration;
            _currentEntry = entry;

            EvictOldestIfNeededLocked(baseKey);
        }
    }

    private void UpdateActiveBucketLocked(string baseKey, double? durationSeconds, TrackCacheEntry updated)
    {
        if (baseKey.Length == 0)
            return;

        if (TryFindBucketLocked(baseKey, durationSeconds, out var bucket))
            bucket.Entry = updated;
    }

    private void EvictOldestIfNeededLocked(string protectedKey)
    {
        int totalEntries = 0;
        foreach (var list in _cache.Values)
            totalEntries += list.Count;

        while (totalEntries > MaxCacheEntries)
        {
            string? oldestKey = null;
            CacheBucket? oldestBucket = null;
            long oldestTick = long.MaxValue;

            foreach (var kvp in _cache)
            {
                bool protect = string.Equals(kvp.Key, protectedKey, StringComparison.Ordinal) && kvp.Value.Count == 1;
                if (protect)
                    continue;

                foreach (var bucket in kvp.Value)
                {
                    if (bucket.Entry.LastAccessTick < oldestTick)
                    {
                        oldestTick = bucket.Entry.LastAccessTick;
                        oldestKey = kvp.Key;
                        oldestBucket = bucket;
                    }
                }
            }

            if (oldestKey == null || oldestBucket == null)
                break;

            var targetList = _cache[oldestKey];
            targetList.Remove(oldestBucket);
            if (targetList.Count == 0)
                _cache.Remove(oldestKey);

            totalEntries--;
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

    private static long? GetInt64Property(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) &&
           prop.ValueKind == JsonValueKind.Number &&
           prop.TryGetInt64(out long value)
            ? value
            : null;

    private static string BuildPluginUserAgent()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        string appVersion = version == null
            ? "1.0.0"
            : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        return $"YtmSyncedLyrics/{appVersion} (https://github.com/ShimonTu/YtmSyncedLyrics)";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _http.Dispose();
    }

    private static class AdaptiveQueryPlanner
    {
        public static PlanningContext CreateContext(
            string rawTitle,
            string rawArtist,
            string rawAlbum,
            double? durationSeconds)
        {
            string cleanTitle = LyricMatcher.CleanTitleForQuery(rawTitle);
            string titleNoFeat = LyricMatcher.StripFeaturing(cleanTitle);
            string searchTitle = string.IsNullOrWhiteSpace(titleNoFeat) ? cleanTitle : titleNoFeat;
            string cleanArtist = LyricMatcher.CleanArtistForQuery(rawArtist);
            var artistCandidates = LyricMatcher.ExtractArtistCandidates(cleanArtist);
            string primaryArtist = artistCandidates.Count > 0 ? artistCandidates[0].Artist : cleanArtist;
            bool hasMultiArtist = artistCandidates.Count > 0;
            bool hasDuration = durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value);

            bool hasSplit = LyricMatcher.TrySplitArtistTitle(cleanTitle, out string splitArtist, out string splitTitle, out bool isSpacedSeparator);
            var aliases = LyricMatcher.ExtractTitleAliases(cleanTitle);

            var structuredSearch = new LookupPlan(
                LookupKind.StructuredSearch,
                "search-structured",
                searchTitle,
                cleanArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                cleanArtist,
                rawAlbum,
                cleanTitle);

            // Multi-artist credits skip get-album so we go straight to structured search (returns up to 20 matches)
            bool couldUseAlbumGet = !hasSplit &&
                                    !hasMultiArtist &&
                                    !string.IsNullOrWhiteSpace(cleanArtist) &&
                                    hasDuration;
            bool canExactAlbumGet = couldUseAlbumGet && !string.IsNullOrWhiteSpace(rawAlbum);

            var primaryEntry = canExactAlbumGet
                ? new LookupPlan(
                    LookupKind.ExactGet,
                    "get-album",
                    cleanTitle,
                    cleanArtist,
                    rawAlbum,
                    string.Empty,
                    cleanTitle,
                    cleanArtist,
                    rawAlbum,
                    cleanTitle)
                : structuredSearch;

            LookupPlan? precisionGetNoAlbum = couldUseAlbumGet
                ? new LookupPlan(
                    LookupKind.ExactGet,
                    "get-no-album",
                    cleanTitle,
                    cleanArtist,
                    string.Empty,
                    string.Empty,
                    cleanTitle,
                    cleanArtist,
                    rawAlbum,
                    cleanTitle)
                : null;

            var alternates = new List<LookupPlan>();

            // Priority 1: dual-script / slash alternate title segment
            foreach (var alias in aliases.OrderByDescending(a => a.IsAlternateScript).Take(2))
            {
                string aliasArtist = !string.IsNullOrWhiteSpace(primaryArtist) ? primaryArtist : cleanArtist;
                alternates.Add(new LookupPlan(
                    LookupKind.StructuredSearch,
                    alias.IsAlternateScript ? "search-alias-script" : "search-alias",
                    alias.Title,
                    aliasArtist,
                    string.Empty,
                    string.Empty,
                    alias.Title,
                    cleanArtist,
                    rawAlbum,
                    cleanTitle));
            }

            // Priority 2: UGC split ("Artist - Song" or "Artist「Song」")
            if (hasSplit)
            {
                string splitTitleNoFeat = LyricMatcher.StripFeaturing(splitTitle);
                string splitQueryTitle = string.IsNullOrWhiteSpace(splitTitleNoFeat) ? splitTitle : splitTitleNoFeat;
                alternates.Add(new LookupPlan(
                    LookupKind.StructuredSearch,
                    "search-split-title",
                    splitQueryTitle,
                    splitArtist,
                    string.Empty,
                    string.Empty,
                    splitTitle,
                    splitArtist,
                    string.Empty,
                    cleanTitle,
                    IsSplitPrimary: true));
            }

            // Priority 3: primary and secondary individual artists from multi-artist credits (keeps exact full artist as TargetArtist)
            for (int i = 0; i < Math.Min(2, artistCandidates.Count); i++)
            {
                string candidateArtist = artistCandidates[i].Artist;
                if (string.Equals(candidateArtist, cleanArtist, StringComparison.OrdinalIgnoreCase))
                    continue;

                alternates.Add(new LookupPlan(
                    LookupKind.StructuredSearch,
                    i == 0 ? "search-primary-artist" : "search-secondary-artist",
                    searchTitle,
                    candidateArtist,
                    string.Empty,
                    string.Empty,
                    cleanTitle,
                    cleanArtist,
                    rawAlbum,
                    cleanTitle));
            }

            // Priority 4: reversed spaced split ("Song - Artist"), only when split-title returned 0 items
            if (hasSplit && isSpacedSeparator)
            {
                string revTitleNoFeat = LyricMatcher.StripFeaturing(splitArtist);
                string revQueryTitle = string.IsNullOrWhiteSpace(revTitleNoFeat) ? splitArtist : revTitleNoFeat;
                alternates.Add(new LookupPlan(
                    LookupKind.StructuredSearch,
                    "search-split-reversed",
                    revQueryTitle,
                    splitTitle,
                    string.Empty,
                    string.Empty,
                    splitArtist,
                    splitTitle,
                    string.Empty,
                    cleanTitle,
                    OnlyIfSplitEmpty: true));
            }

            // Final reserved broad q= plans (uses primary artist for multi-artist credits; keeps full artist for scoring)
            var broadPlans = new List<LookupPlan>();
            string broadTargetTitle = hasSplit ? splitTitle : cleanTitle;
            string broadTargetArtist = hasSplit ? splitArtist : cleanArtist;
            string broadQueryArtist = hasMultiArtist ? primaryArtist : cleanArtist;
            string broadCombinedQuery = hasSplit
                ? $"{splitArtist} {splitTitle}".Trim()
                : $"{broadQueryArtist} {searchTitle}".Trim();
            string broadTitleOnlyQuery = hasSplit ? splitTitle : searchTitle;

            string paddedSearch = $" {MetadataNormalizer.NormalizeComparison(searchTitle)} ";
            string normArtist = MetadataNormalizer.NormalizeComparison(broadQueryArtist);
            bool artistAlreadyInTitle = normArtist.Length > 0 && paddedSearch.Contains($" {normArtist} ", StringComparison.Ordinal);

            if ((hasSplit || (!string.IsNullOrWhiteSpace(broadQueryArtist) && !artistAlreadyInTitle)) &&
                MetadataNormalizer.IsUsableSegment(broadCombinedQuery, minSpaceDelimitedLength: 2))
            {
                broadPlans.Add(new LookupPlan(
                    LookupKind.BroadSearch,
                    "search-broad-combined",
                    broadTargetTitle,
                    broadTargetArtist,
                    rawAlbum,
                    broadCombinedQuery,
                    broadTargetTitle,
                    broadTargetArtist,
                    rawAlbum,
                    cleanTitle));
            }

            if (MetadataNormalizer.IsUsableSegment(broadTitleOnlyQuery, minSpaceDelimitedLength: 2) &&
                !string.Equals(
                    MetadataNormalizer.NormalizeComparison(broadTitleOnlyQuery),
                    MetadataNormalizer.NormalizeComparison(broadCombinedQuery),
                    StringComparison.Ordinal))
            {
                broadPlans.Add(new LookupPlan(
                    LookupKind.BroadSearch,
                    "search-broad-title",
                    broadTargetTitle,
                    broadTargetArtist,
                    rawAlbum,
                    broadTitleOnlyQuery.Trim(),
                    broadTargetTitle,
                    broadTargetArtist,
                    rawAlbum,
                    cleanTitle));
            }

            return new PlanningContext(primaryEntry, structuredSearch, precisionGetNoAlbum, alternates, broadPlans, couldUseAlbumGet);
        }
    }

    private enum TrackStatus
    {
        Loading,
        Found,
        NotFound,
        Instrumental,
        TransientError,
        RateLimited
    }

    private enum LookupKind
    {
        ExactGet,
        StructuredSearch,
        BroadSearch
    }

    private enum QueryStepOutcome
    {
        Skipped,
        BudgetExhausted,
        FoundWinner,
        ExactInstrumentalStop,
        SaturatedMiss,
        EmptyMiss,
        RejectedMiss,
        TransientFailure,
        Throttled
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
        string VersionTagTitle,
        bool IsSplitPrimary = false,
        bool OnlyIfSplitEmpty = false
    );

    private sealed record PlanningContext(
        LookupPlan PrimaryEntryPlan,
        LookupPlan StructuredSearchPlan,
        LookupPlan? PrecisionGetNoAlbumPlan,
        List<LookupPlan> AlternateStrictPlans,
        List<LookupPlan> BroadPlans,
        bool CouldUseAlbumGet
    );

    private sealed record PooledCandidate(
        string PoolKey,
        long? LrclibId,
        string Title,
        string Artist,
        string Album,
        double? DurationSeconds,
        List<LyricLine> Lines,
        string StepLabel,
        CandidateEvaluation Evaluation
    );

    private sealed record RejectionSummary(
        string Title,
        string Artist,
        string Reason,
        int Priority
    );

    private sealed record QueryOutcome(
        int RawItemCount,
        List<PooledCandidate> Accepted,
        RejectionSummary? BestRejection,
        bool SawInstrumental,
        double InstrumentalScore)
    {
        public static readonly QueryOutcome Empty = new(0, [], null, false, 0.0);
    }

    private sealed class CacheBucket(double? durationSeconds, TrackCacheEntry entry)
    {
        public double? DurationSeconds { get; set; } = durationSeconds;
        public TrackCacheEntry Entry { get; set; } = entry;
    }

    private sealed record TrackCacheEntry(
        IReadOnlyList<LyricMatchCandidate> Candidates,
        int SelectedIndex,
        TrackStatus Status,
        long ExpiresOrRetryAtTick,
        int FailureCount,
        bool HadAlbum,
        bool HadDuration,
        bool EnrichmentRetried,
        long LastAccessTick,
        bool AllowAlbumEnrichmentRetry)
    {
        public IReadOnlyList<LyricLine> ActiveLines
            => Candidates.Count > 0 && SelectedIndex >= 0 && SelectedIndex < Candidates.Count
                ? Candidates[SelectedIndex].Lines
                : [];
    }

    private sealed class LrclibThrottleException(HttpStatusCode statusCode, long? retryAfterMs)
        : HttpRequestException($"LRCLIB returned HTTP {(int)statusCode}.", null, statusCode)
    {
        public long? RetryAfterMs { get; } = retryAfterMs;
    }
}