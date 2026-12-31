using System;
using System.Collections.Generic;
using System.Linq;

namespace YtmSyncedLyrics.Services;

internal enum LookupKind
{
    ExactGet,
    StructuredSearch,
    BroadSearch
}

internal sealed record LookupPlan(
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
    bool OnlyIfSplitEmpty = false,
    bool PlainFallbackOnly = false
);

internal sealed record PlanningContext(
    LookupPlan PrimaryEntryPlan,
    LookupPlan StructuredSearchPlan,
    LookupPlan? PrecisionGetNoAlbumPlan,
    List<LookupPlan> AlternateStrictPlans,
    List<LookupPlan> BroadPlans,
    bool CouldUseAlbumGet,
    bool HasCoverTag,
    string CoverOriginalArtist
);

internal static class AdaptiveQueryPlanner
{
    public static PlanningContext CreateContext(
        string rawTitle,
        string rawArtist,
        string rawAlbum,
        double? durationSeconds)
    {
        string cleanTitle = LyricMatcher.CleanTitleForQuery(rawTitle);
        var titleFeaturedArtists = LyricMatcher.ExtractFeaturedArtistsFromTitle(cleanTitle);
        string titleNoFeat = LyricMatcher.StripFeaturing(cleanTitle);
        string titleNoSub = LyricMatcher.StripSubtitleBrackets(titleNoFeat);
        bool hasCoverTag = MetadataNormalizer.ContainsCoverTag(cleanTitle);
        string coverOriginalArtist = hasCoverTag ? LyricMatcher.ExtractCoverOriginalArtist(cleanTitle) : string.Empty;

        string baseTitle = string.IsNullOrWhiteSpace(titleNoSub)
            ? (string.IsNullOrWhiteSpace(titleNoFeat) ? cleanTitle : titleNoFeat)
            : titleNoSub;
        string titleNoCover = hasCoverTag ? LyricMatcher.StripCoverTag(baseTitle) : baseTitle;
        string searchTitle = string.IsNullOrWhiteSpace(titleNoCover) ? baseTitle : titleNoCover;

        string cleanArtist = LyricMatcher.CleanArtistForQuery(rawArtist);
        string cleanAlbum = LyricMatcher.CleanAlbumForQuery(rawAlbum);
        var artistCandidates = LyricMatcher.ExtractArtistCandidates(cleanArtist);

        // Merge collaborators extracted from "(feat. ...)" / "(with ...)" in the title
        var mergedArtists = new List<ArtistCandidate>(artistCandidates);
        var seenArtistNorms = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(cleanArtist))
            seenArtistNorms.Add(MetadataNormalizer.NormalizeComparison(cleanArtist));
        foreach (var cand in artistCandidates)
            seenArtistNorms.Add(MetadataNormalizer.NormalizeComparison(cand.Artist));

        var extraTitleArtists = new List<string>();
        foreach (string featArtist in titleFeaturedArtists)
        {
            string norm = MetadataNormalizer.NormalizeComparison(featArtist);
            if (norm.Length > 0 && seenArtistNorms.Add(norm))
            {
                extraTitleArtists.Add(featArtist);
                if (mergedArtists.Count == 0 && !string.IsNullOrWhiteSpace(cleanArtist))
                    mergedArtists.Add(new ArtistCandidate(cleanArtist, IsLooseSplit: false));
                mergedArtists.Add(new ArtistCandidate(featArtist, IsLooseSplit: false));
            }
        }

        string effectiveTargetArtist = extraTitleArtists.Count > 0 && !string.IsNullOrWhiteSpace(cleanArtist)
            ? $"{cleanArtist}, {string.Join(", ", extraTitleArtists)}"
            : cleanArtist;

        string primaryArtist = mergedArtists.Count > 0 ? mergedArtists[0].Artist : cleanArtist;
        bool hasMultiArtist = mergedArtists.Count > 0;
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
            effectiveTargetArtist,
            cleanAlbum,
            cleanTitle);

        LookupPlan? splitPrimaryPlan = null;
        if (hasSplit)
        {
            string splitBase = LyricMatcher.StripSubtitleBrackets(LyricMatcher.StripFeaturing(splitTitle));
            if (hasCoverTag)
            {
                string splitNoCover = LyricMatcher.StripCoverTag(splitBase);
                if (!string.IsNullOrWhiteSpace(splitNoCover))
                    splitBase = splitNoCover;
            }

            string splitQueryTitle = string.IsNullOrWhiteSpace(splitBase) ? splitTitle : splitBase;
            splitPrimaryPlan = new LookupPlan(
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
                IsSplitPrimary: true);
        }

        // Multi-artist credits, title featured/with tags, and cover titles skip get-album for direct structured search
        bool couldUseAlbumGet = !hasSplit &&
                                !hasMultiArtist &&
                                !hasCoverTag &&
                                string.Equals(cleanTitle, searchTitle, StringComparison.Ordinal) &&
                                !string.IsNullOrWhiteSpace(cleanArtist) &&
                                hasDuration;
        bool canExactAlbumGet = couldUseAlbumGet && !string.IsNullOrWhiteSpace(cleanAlbum);

        // When a YouTube title splits cleanly as "Artist - Song", prioritize that split on Call #1
        var primaryEntry = splitPrimaryPlan != null
            ? splitPrimaryPlan
            : canExactAlbumGet
                ? new LookupPlan(
                    LookupKind.ExactGet,
                    "get-album",
                    searchTitle,
                    cleanArtist,
                    cleanAlbum,
                    string.Empty,
                    cleanTitle,
                    effectiveTargetArtist,
                    cleanAlbum,
                    cleanTitle)
                : structuredSearch;

        LookupPlan? precisionGetNoAlbum = couldUseAlbumGet
            ? new LookupPlan(
                LookupKind.ExactGet,
                "get-no-album",
                searchTitle,
                cleanArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                effectiveTargetArtist,
                cleanAlbum,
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
                effectiveTargetArtist,
                cleanAlbum,
                cleanTitle));
        }

        // Priority 2: reversed spaced split ("Song - Artist") when split-title returned empty, plus raw structured fallback
        if (hasSplit && isSpacedSeparator)
        {
            string revTitleNoFeat = LyricMatcher.StripSubtitleBrackets(LyricMatcher.StripFeaturing(splitArtist));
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

        if (splitPrimaryPlan != null &&
            !string.IsNullOrWhiteSpace(cleanArtist) &&
            !string.Equals(
                MetadataNormalizer.NormalizeComparison(cleanArtist),
                MetadataNormalizer.NormalizeComparison(splitArtist),
                StringComparison.Ordinal))
        {
            alternates.Add(structuredSearch);
        }

        // Priority 3: individual artists from multi-artist credits or title "(feat./with ...)" credits
        for (int i = 0; i < Math.Min(2, mergedArtists.Count); i++)
        {
            string candidateArtist = mergedArtists[i].Artist;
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
                effectiveTargetArtist,
                cleanAlbum,
                cleanTitle));
        }

        // Priority 4: accent-folded Latin query when title or artist contains European diacritics
        string foldedTitle = MetadataNormalizer.NormalizeLatinFold(searchTitle);
        string foldedArtist = MetadataNormalizer.NormalizeLatinFold(primaryArtist);
        bool titleDiffersOnFold = !string.Equals(foldedTitle, MetadataNormalizer.NormalizeComparison(searchTitle), StringComparison.Ordinal);
        bool artistDiffersOnFold = !string.Equals(foldedArtist, MetadataNormalizer.NormalizeComparison(primaryArtist), StringComparison.Ordinal);
        if ((titleDiffersOnFold || artistDiffersOnFold) && !string.IsNullOrWhiteSpace(foldedTitle))
        {
            alternates.Add(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-latin-fold",
                foldedTitle,
                foldedArtist,
                string.Empty,
                string.Empty,
                cleanTitle,
                effectiveTargetArtist,
                cleanAlbum,
                cleanTitle));
        }

        // Priority 5: labeled cover original artist lookup (plain fallback only, never hijacks synced)
        if (hasCoverTag && !string.IsNullOrWhiteSpace(coverOriginalArtist))
        {
            alternates.Add(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-cover-original",
                searchTitle,
                coverOriginalArtist,
                string.Empty,
                string.Empty,
                searchTitle,
                coverOriginalArtist,
                string.Empty,
                cleanTitle,
                PlainFallbackOnly: true));
        }

        // Priority 6: structured title-only search (cleaner than q= when artist spelling/channel differs or for cover plain fallback)
        if (!string.IsNullOrWhiteSpace(cleanArtist) &&
            MetadataNormalizer.IsUsableSegment(searchTitle, minSpaceDelimitedLength: 2))
        {
            alternates.Add(new LookupPlan(
                LookupKind.StructuredSearch,
                "search-title-only",
                searchTitle,
                string.Empty,
                string.Empty,
                string.Empty,
                cleanTitle,
                effectiveTargetArtist,
                cleanAlbum,
                cleanTitle));
        }

        // Final reserved broad q= plans (uses primary artist for multi-artist credits; keeps full artist for scoring)
        var broadPlans = new List<LookupPlan>();
        string broadTargetTitle = hasSplit ? splitTitle : cleanTitle;
        string broadTargetArtist = hasSplit ? splitArtist : effectiveTargetArtist;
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
                cleanAlbum,
                broadCombinedQuery,
                broadTargetTitle,
                broadTargetArtist,
                cleanAlbum,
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
                cleanAlbum,
                broadTitleOnlyQuery.Trim(),
                broadTargetTitle,
                broadTargetArtist,
                cleanAlbum,
                cleanTitle));
        }

        return new PlanningContext(
            primaryEntry,
            structuredSearch,
            precisionGetNoAlbum,
            alternates,
            broadPlans,
            couldUseAlbumGet,
            hasCoverTag,
            coverOriginalArtist);
    }
}
