using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace YtmSyncedLyrics.Services;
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
        @"(?:\s*[\(\[【〔]\s*(?:feat|ft|featuring)\.?\s+(?<artist>[^\)\]】〕]+)[\)\]】〕]|\s+(?:feat|ft|featuring)\.?\s+(?<artist>.+)$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BracketedWithRegex = new(
        @"\s*[\(\[【〔]\s*with\s+(?<artist>[^\)\]】〕]+)[\)\]】〕]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex AlbumWrapperSuffixRegex = new(
        @"(?:\s*[\-|–—]\s*(?:single|ep)\s*$|\s*[\(\[]\s*(?:deluxe(?:\s+edition)?|expanded(?:\s+edition)?|complete(?:\s+edition)?|special(?:\s+edition)?|collector'?s?\s+edition|\d{4}\s+remaster(?:ed)?|remaster(?:ed)?\s+\d{4}|remaster(?:ed)?)\s*[\)\]]\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SubtitleBracketPatternRegex = new(
        @"^(?:from\s+(?:the\s+)?(?:motion\s+picture|film|movie|series|netflix|disney|anime|game|soundtrack|album|""|“|'|\u300C)|original\s+(?:motion\s+picture\s+)?soundtrack\b|soundtrack\b|ost\b|prod\.?\s+by\b|produced\s+by\b|theme\s+from\b|(?:opening|ending|main)\s+theme\b|bonus\s+track\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CoverWordRegex = new(
        @"(?:\bcover\b|カバー|커버|翻唱|קאבר|كفر|кавер)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TrailingCoverSuffixRegex = new(
        @"\s*[\-|–—｜]\s*(?:cover|カバー|커버|翻唱|קאבר|كفر|кавер)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> NonArtistCoverDescriptors = new(StringComparer.Ordinal)
    {
        "acoustic", "piano", "guitar", "fingerstyle", "violin", "cello", "drum", "drums",
        "bass", "ukulele", "vocal", "vocals", "female", "male", "rock", "metal", "punk",
        "pop", "jazz", "lofi", "lo fi", "chill", "live", "studio", "full", "short",
        "english", "japanese", "korean", "spanish", "french", "hebrew", "arabic", "russian",
        "chinese", "official", "my", "our", "the", "a", "an", "song", "music", "version",
        "ver", "edit", "mix", "band", "solo", "duet", "choir", "orchestral", "instrumental"
    };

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

    private static readonly Regex BackingBandPatternRegex = new(
        @"^[^,&+;/]+?\s+(?:&|\+|and)\s+the\s+(?:[a-z0-9'\-]+\s+){0,3}(?:band|orchestra|ensemble|experience|revolution|heartbreakers|blackhearts|miracles|banshees|crickets|waves|pips|destroyers|attractions|imposters|dominos|vandellas|symphony|quartet|trio|collective|syndicate|project|machine|machines|gang|news|family|seeds|wailers|maytals|bunnymen|blowfish)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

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

    internal readonly record struct NormalizedTag(string Value, string Padded, bool IsUnspaced);

    internal static readonly NormalizedTag[][] NormalizedHardVersionTagGroups = HardVersionTagGroups
        .Select(static g => g.Select(BuildNormalizedTag).ToArray())
        .ToArray();

    internal static readonly NormalizedTag[] NormalizedSoftVersionTags = SoftVersionTags
        .Select(BuildNormalizedTag)
        .ToArray();

    internal static readonly NormalizedTag[] NormalizedTributeArtistIndicators = TributeArtistIndicators
        .Select(BuildNormalizedTag)
        .ToArray();

    internal static readonly NormalizedTag InstrumentalTag = BuildNormalizedTag("instrumental");
    internal static readonly NormalizedTag InstTag = BuildNormalizedTag("inst");

    private static readonly NormalizedTag[] NormalizedAllVersionTags = NormalizedHardVersionTagGroups
        .SelectMany(static g => g)
        .Concat(NormalizedSoftVersionTags)
        .ToArray();

    private static readonly HashSet<string> NormalizedVersionTagSet = new(
        NormalizedAllVersionTags.Select(static t => t.Value),
        StringComparer.Ordinal);

    private static readonly NormalizedTag[] NormalizedNoiseKeywords = NoiseKeywords
        .Select(BuildNormalizedTag)
        .ToArray();

    private static NormalizedTag BuildNormalizedTag(string raw)
    {
        string norm = NormalizeComparison(raw);
        bool unspaced = ContainsUnspacedScript(norm);
        return new NormalizedTag(norm, unspaced ? norm : $" {norm} ", unspaced);
    }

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
            string withoutFeat = FeaturingRegex.Replace(title, string.Empty);
            string withoutWith = BracketedWithRegex.Replace(withoutFeat, string.Empty);
            return CollapseSpaces(withoutWith);
        }
        catch (RegexMatchTimeoutException)
        {
            return title.Trim();
        }
    }

    public static List<string> ExtractFeaturedArtistsFromTitle(string title)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(title))
            return results;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddRawCredit(string rawCredit)
        {
            string trimmed = rawCredit.Trim();
            if (trimmed.Length == 0)
                return;

            var split = ExtractArtistCandidates(trimmed);
            if (split.Count > 0)
            {
                foreach (var part in split)
                {
                    string norm = NormalizeComparison(part.Artist);
                    if (norm.Length > 0 && seen.Add(norm))
                        results.Add(part.Artist);
                }
            }
            else
            {
                string cleaned = CleanArtistForQuery(trimmed);
                string norm = NormalizeComparison(cleaned);
                if (IsUsableSegment(cleaned, minSpaceDelimitedLength: 2) && norm.Length > 0 && seen.Add(norm))
                    results.Add(cleaned);
            }
        }

        try
        {
            foreach (Match m in FeaturingRegex.Matches(title))
                AddRawCredit(m.Groups["artist"].Value);

            foreach (Match m in BracketedWithRegex.Matches(title))
                AddRawCredit(m.Groups["artist"].Value);
        }
        catch (RegexMatchTimeoutException)
        {
            return results;
        }

        return results;
    }

    public static string StripSubtitleBrackets(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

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
                    string inner = input.Substring(i + 1, end - i - 1).Trim();
                    string innerNorm = NormalizeComparison(inner);

                    bool hasVersionTag = ContainsAnyVersionTag(innerNorm);
                    bool isSubtitle = false;
                    if (!hasVersionTag && inner.Length > 0)
                    {
                        try
                        {
                            isSubtitle = SubtitleBracketPatternRegex.IsMatch(inner);
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            isSubtitle = false;
                        }
                    }

                    if (isSubtitle)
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

        return CollapseSpaces(sb.ToString());
    }

    public static string CleanAlbumForQuery(string? rawAlbum)
    {
        string current = NormalizeForQuery(rawAlbum);
        if (current.Length == 0)
            return string.Empty;

        try
        {
            string prev;
            do
            {
                prev = current;
                current = AlbumWrapperSuffixRegex.Replace(current, string.Empty).Trim();
            } while (!string.Equals(current, prev, StringComparison.Ordinal));

            return CollapseSpaces(current);
        }
        catch (RegexMatchTimeoutException)
        {
            return current;
        }
    }

    public static bool ContainsCoverTag(string? text)
    {
        string norm = NormalizeComparison(text);
        if (norm.Length == 0)
            return false;

        string padded = $" {norm} ";
        foreach (NormalizedTag[] group in NormalizedHardVersionTagGroups)
        {
            if (!string.Equals(group[0].Value, "cover", StringComparison.Ordinal))
                continue;

            foreach (NormalizedTag tag in group)
            {
                if (ContainsTag(padded, norm, tag))
                    return true;
            }
        }

        return false;
    }

    public static string StripCoverTag(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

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
                    if (ContainsCoverTag(inner))
                    {
                        string withoutCover = CollapseSpaces(CoverWordRegex.Replace(inner, " "));
                        string withoutCoverNorm = NormalizeComparison(withoutCover);
                        if (withoutCoverNorm.Length > 0 && ContainsAnyVersionTag(withoutCoverNorm))
                        {
                            sb.Append(open).Append(withoutCover).Append(close);
                        }
                        else
                        {
                            sb.Append(' ');
                        }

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

        string result = sb.ToString();
        try
        {
            result = TrailingCoverSuffixRegex.Replace(result, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep bracket-stripped form
        }

        return CollapseSpaces(result);
    }

    public static string ExtractCoverOriginalArtist(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        int i = 0;
        while (i < title.Length)
        {
            char open = title[i];
            if (TryGetMatchingCloseBracket(open, out char close))
            {
                int end = FindMatchingClose(title, i, open, close);
                if (end > i)
                {
                    string inner = title.Substring(i + 1, end - i - 1).Trim();
                    if (ContainsCoverTag(inner))
                    {
                        // Ignore "(Cover by <YouTuber>)" where "by" names the cover performer rather than original artist
                        if (!inner.StartsWith("cover by ", StringComparison.OrdinalIgnoreCase))
                        {
                            string remainder = CollapseSpaces(CoverWordRegex.Replace(inner, " "));
                            if (remainder.StartsWith("by ", StringComparison.OrdinalIgnoreCase))
                                remainder = remainder[3..].Trim();
                            if (remainder.EndsWith(" by", StringComparison.OrdinalIgnoreCase))
                                remainder = remainder[..^3].Trim();

                            string norm = NormalizeComparison(remainder);
                            if (norm.Length > 0 && !ContainsAnyVersionTag(norm))
                            {
                                string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                bool allDescriptors = tokens.Length > 0 && tokens.All(NonArtistCoverDescriptors.Contains);
                                if (!allDescriptors && IsUsableSegment(remainder, minSpaceDelimitedLength: 2))
                                    return CleanArtistForQuery(remainder);
                            }
                        }
                    }

                    i = end + 1;
                    continue;
                }
            }

            i++;
        }

        return string.Empty;
    }

    public static bool IsDistinctiveTitleForUnlabeledCover(string? title)
    {
        string norm = NormalizeComparison(StripCoverTag(StripSubtitleBrackets(StripFeaturing(title ?? string.Empty))));
        if (norm.Length == 0)
            return false;

        if (ContainsUnspacedOrHangulScript(norm))
        {
            string compact = norm.Replace(" ", string.Empty, StringComparison.Ordinal);
            return GetGraphemeClusters(compact).Count >= 4;
        }

        string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length >= 2 && norm.Length >= 7;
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
        if (string.IsNullOrWhiteSpace(artist))
            return false;

        string norm = NormalizeComparison(artist);
        if (norm.Length == 0)
            return false;

        if (ProtectedBandNames.Contains(norm))
            return true;

        try
        {
            string queryForm = NormalizeForQuery(artist);
            return !CollabSplitRegex.IsMatch(queryForm) && BackingBandPatternRegex.IsMatch(queryForm);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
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
        foreach (NormalizedTag tag in NormalizedAllVersionTags)
        {
            if (ContainsTag(padded, normalizedText, tag))
                return true;
        }

        return false;
    }

    public static bool ContainsTag(string paddedNormalized, string rawNormalized, NormalizedTag tag)
    {
        if (tag.Value.Length == 0)
            return false;

        return tag.IsUnspaced
            ? rawNormalized.Contains(tag.Value, StringComparison.Ordinal)
            : paddedNormalized.Contains(tag.Padded, StringComparison.Ordinal);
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
        foreach (NormalizedTag kw in NormalizedNoiseKeywords)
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
            foreach (NormalizedTag kw in NormalizedNoiseKeywords)
                stripped = stripped.Replace(kw.Value, " ", StringComparison.Ordinal);

            return CollapseSpaces(stripped).Length == 0;
        }

        return false;
    }

    private static bool ContainsOnlyVersionTag(string normalized)
        => NormalizedVersionTagSet.Contains(normalized);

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
