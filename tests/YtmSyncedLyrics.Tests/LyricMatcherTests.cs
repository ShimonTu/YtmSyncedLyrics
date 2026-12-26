using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using YtmSyncedLyrics.Services;

namespace YtmSyncedLyrics.Tests;

[TestFixture]
public sealed class LyricMatcherTests
{
    private const string TwoLineSyncedLrc = "[00:01.00] First line\n[00:05.00] Second line";

    [TestCase("End of Beginning (Official Video)", "End of Beginning")]
    [TestCase("Song Name [Official Music Video] [4K]", "Song Name")]
    [TestCase("Song Name (2011 Remaster)", "Song Name")]
    [TestCase("Song Name (Live - 2011 Remaster)", "Song Name (Live - 2011 Remaster)")]
    [TestCase("Song Name (Official Live Video)", "Song Name (Official Live Video)")]
    [TestCase("Song Name - Official Audio", "Song Name")]
    [TestCase("Bohemian Rhapsody - Remastered 2011", "Bohemian Rhapsody")]
    [TestCase("Song Name - 2011 Remastered Version", "Song Name")]
    [TestCase("Bohemian Rhapsody - Remastered 2011 (Official Video)", "Bohemian Rhapsody")]
    [TestCase("Video Games", "Video Games")]
    [TestCase("夜に駆ける【Official MV】", "夜に駆ける")]
    [TestCase("夜に駆ける【歌詞付き】", "夜に駆ける")]
    [TestCase("שלום (קליפ רשמי)", "שלום")]
    [TestCase("Song Name (ライブ)", "Song Name (ライブ)")]
    public void CleanTitleForQuery_PreservesVersionIdentityAcrossScripts(string raw, string expected)
    {
        Assert.That(LyricMatcher.CleanTitleForQuery(raw), Is.EqualTo(expected));
    }

    [Test]
    public void Normalize_PreservesScriptDistinctMarksAndStripsInvisibleBidi()
    {
        // Japanese dakuten must not collapse が into か
        Assert.That(LyricMatcher.Normalize("が"), Is.Not.EqualTo(LyricMatcher.Normalize("か")));

        // Full-width ASCII and brackets normalize consistently via NFKC
        Assert.That(LyricMatcher.Normalize("ＡＢＣ（Live）"), Is.EqualTo("abc live"));

        // Hebrew BiDi marks and optional niqqud fold cleanly
        Assert.That(LyricMatcher.Normalize("\u200Fשָׁלוֹם\u200E"), Is.EqualTo(LyricMatcher.Normalize("שלום")));

        // Arabic tashkeel, tatweel, and hamza/alef variants fold cleanly
        Assert.That(LyricMatcher.Normalize("أُغْنِيَـة"), Is.EqualTo(LyricMatcher.Normalize("اغنية")));

        // Russian yo -> ye
        Assert.That(LyricMatcher.Normalize("Ёлка"), Is.EqualTo(LyricMatcher.Normalize("елка")));

        // Hindi spacing vowel sign (matra) and Thai vowel/tone marks must stay intact
        Assert.That(LyricMatcher.Normalize("कि"), Is.Not.EqualTo(LyricMatcher.Normalize("क")));
        Assert.That(LyricMatcher.Normalize("น้ำ"), Is.Not.EqualTo(LyricMatcher.Normalize("นม")));
        Assert.That(LyricMatcher.Normalize("น้ำ"), Is.EqualTo("น้ำ"));
    }

    [Test]
    public void TokenSimilarity_HandlesUnspacedScriptsShortWordsAndLatinFold()
    {
        // Unspaced Japanese: similar longer title passes, short distinct 1-3 char titles require exact match
        Assert.That(LyricMatcher.TokenSimilarity("夜に駆ける", "夜に駆けるよ"), Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadTitleSimilarity));
        Assert.That(LyricMatcher.TokenSimilarity("恋人", "恋人"), Is.EqualTo(1.0));
        Assert.That(LyricMatcher.TokenSimilarity("恋人", "恋心"), Is.EqualTo(0.0));
        Assert.That(LyricMatcher.TokenSimilarity("愛の歌", "恋の歌"), Is.EqualTo(0.0));

        // Short Latin distinct words must not collide via Levenshtein
        Assert.That(LyricMatcher.TokenSimilarity("Star", "Stay"), Is.EqualTo(0.0));

        // Relaxed Latin diacritic folding matches Café and Cafe safely
        Assert.That(LyricMatcher.TokenSimilarity("Café", "Cafe"), Is.GreaterThanOrEqualTo(0.92));

        // Compact Korean single-syllable words require exact match
        Assert.That(LyricMatcher.TokenSimilarity("가", "각"), Is.EqualTo(0.0));
    }

    [TestCase("Perry Como-Magic Moments", "Perry Como", "Magic Moments", false)]
    [TestCase("Djo - End of Beginning", "Djo", "End of Beginning", true)]
    [TestCase("YOASOBI「夜に駆ける」", "YOASOBI", "夜に駆ける", false)]
    public void TrySplitArtistTitle_SplitsUgcAndCjkQuoteUploads(string raw, string expectedArtist, string expectedTitle, bool expectedSpaced)
    {
        bool ok = LyricMatcher.TrySplitArtistTitle(raw, out string artist, out string title, out bool isSpaced);

        Assert.That(ok, Is.True);
        Assert.That(artist, Is.EqualTo(expectedArtist));
        Assert.That(title, Is.EqualTo(expectedTitle));
        Assert.That(isSpaced, Is.EqualTo(expectedSpaced));
    }

    [TestCase("Anti-Hero")]
    [TestCase("Blink-182")]
    [TestCase("Self-Control (Live)")]
    public void TrySplitArtistTitle_IgnoresHyphenatedTitles(string raw)
    {
        bool ok = LyricMatcher.TrySplitArtistTitle(raw, out _, out _, out _);
        Assert.That(ok, Is.False);
    }

    [Test]
    public void ExtractTitleAliases_DetectsDualScriptAndIgnoresNoiseOrVersionBrackets()
    {
        var slashAliases = LyricMatcher.ExtractTitleAliases("夜に駆ける / Racing into the Night");
        Assert.That(slashAliases.Any(a => a.Title == "Racing into the Night" && a.IsAlternateScript), Is.True);

        var parenAliases = LyricMatcher.ExtractTitleAliases("밤편지 (Through the Night)");
        Assert.That(parenAliases.Any(a => a.Title == "Through the Night" && a.IsAlternateScript), Is.True);
        Assert.That(parenAliases.Any(a => a.Title == "밤편지"), Is.True);

        Assert.That(LyricMatcher.ExtractTitleAliases("Song Name (Official Video)"), Is.Empty);
        Assert.That(LyricMatcher.ExtractTitleAliases("Song Name (Live Version)"), Is.Empty);
    }

    [Test]
    public void ScoreCandidate_RejectsCoverLiveRemixTributeAndMultilingualVersionMismatches()
    {
        double remixVsStudio = LyricMatcher.ScoreCandidate(
            "Another Brick in the Wall (Remix)", "Pink Floyd", null, 200,
            "Another Brick in the Wall", "Pink Floyd", null, 200,
            hasSyncedLyrics: true, isInstrumental: false);

        double liveVsStudio = LyricMatcher.ScoreCandidate(
            "Hotel California (Live)", "Eagles", null, 390,
            "Hotel California", "Eagles", null, 390,
            hasSyncedLyrics: true, isInstrumental: false);

        double jpLiveVsStudio = LyricMatcher.ScoreCandidate(
            "夜に駆ける (ライブ)", "YOASOBI", null, 261,
            "夜に駆ける", "YOASOBI", null, 261,
            hasSyncedLyrics: true, isInstrumental: false);

        double hebrewLiveVsStudio = LyricMatcher.ScoreCandidate(
            "שלום (בהופעה)", "Artist", null, 210,
            "שלום", "Artist", null, 210,
            hasSyncedLyrics: true, isInstrumental: false);

        double tributeArtist = LyricMatcher.ScoreCandidate(
            "Blank Space", "Taylor Swift", null, 231,
            "Blank Space", "Taylor Swift Tribute Band", null, 231,
            hasSyncedLyrics: true, isInstrumental: false);

        double wrongDuration = LyricMatcher.ScoreCandidate(
            "Track", "Artist", null, 180,
            "Track", "Artist", null, 198,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(double.IsNegativeInfinity(remixVsStudio), Is.True);
        Assert.That(double.IsNegativeInfinity(liveVsStudio), Is.True);
        Assert.That(double.IsNegativeInfinity(jpLiveVsStudio), Is.True);
        Assert.That(double.IsNegativeInfinity(hebrewLiveVsStudio), Is.True);
        Assert.That(double.IsNegativeInfinity(tributeArtist), Is.True);
        Assert.That(double.IsNegativeInfinity(wrongDuration), Is.True);
    }

    [Test]
    public void ScoreCandidate_DoesNotFalseTriggerVersionTagsOnSubstrings()
    {
        double alive = LyricMatcher.ScoreCandidate(
            "Alive", "Pearl Jam", null, 341,
            "Alive", "Pearl Jam", null, 341,
            hasSyncedLyrics: true, isInstrumental: false);

        double discover = LyricMatcher.ScoreCandidate(
            "Discover", "Artist", null, 200,
            "Discover", "Artist", null, 200,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(alive, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
        Assert.That(discover, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
    }

    [Test]
    public void ScoreCandidate_NormalizesApostrophesAndAmpersands()
    {
        double score = LyricMatcher.ScoreCandidate(
            "Don't Stop Believin'", "Simon & Garfunkel", null, 250,
            "Dont Stop Believin", "Simon and Garfunkel", null, 250,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(score, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
    }

    [Test]
    public void ScoreBroadCandidate_EnforcesHighConfidenceAndRejectsCovers()
    {
        double exactMatch = LyricMatcher.ScoreBroadCandidate(
            "Blank Space", "Taylor Swift", null, 231,
            "Blank Space", "Taylor Swift", null, 232,
            hasSyncedLyrics: true, isInstrumental: false);

        double coverWrongArtist = LyricMatcher.ScoreBroadCandidate(
            "Blank Space", "Some Cover Channel", null, 231,
            "Blank Space", "Taylor Swift", null, 231,
            hasSyncedLyrics: true, isInstrumental: false);

        double softTagMismatch = LyricMatcher.ScoreBroadCandidate(
            "Example Track (Radio Edit)", "Some Artist", null, 200,
            "Example Track", "Some Artist", null, 200,
            hasSyncedLyrics: true, isInstrumental: false);

        double missingDuration = LyricMatcher.ScoreBroadCandidate(
            "Blank Space", "Taylor Swift", null, null,
            "Blank Space", "Taylor Swift", null, 231,
            hasSyncedLyrics: true, isInstrumental: false);

        double tooFarDuration = LyricMatcher.ScoreBroadCandidate(
            "Blank Space", "Taylor Swift", null, 231,
            "Blank Space", "Taylor Swift", null, 239,
            hasSyncedLyrics: true, isInstrumental: false);

        double lowSimilarity = LyricMatcher.ScoreBroadCandidate(
            "Alpha Beta Gamma", "Artist One", null, 200,
            "Alpha Beta Delta", "Artist Two", null, 200,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(exactMatch, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
        Assert.That(double.IsNegativeInfinity(coverWrongArtist), Is.True);
        Assert.That(double.IsNegativeInfinity(softTagMismatch), Is.True);
        Assert.That(double.IsNegativeInfinity(missingDuration), Is.True);
        Assert.That(double.IsNegativeInfinity(tooFarDuration), Is.True);
        Assert.That(double.IsNegativeInfinity(lowSimilarity), Is.True);
    }

    [Test]
    public void ScoreBroadCandidate_RecoversEmbeddedArtistIncludingShortArtistsWithTightDuration()
    {
        double validUpload = LyricMatcher.ScoreBroadCandidate(
            "Perry Como Magic Moments", "yeaaassh", null, 199.5,
            "Magic Moments", "Perry Como", null, 199.0,
            hasSyncedLyrics: true, isInstrumental: false);

        double driftedDuration = LyricMatcher.ScoreBroadCandidate(
            "Perry Como Magic Moments", "yeaaassh", null, 199.5,
            "Magic Moments", "Perry Como", null, 204.5,
            hasSyncedLyrics: true, isInstrumental: false);

        double labeledCover = LyricMatcher.ScoreBroadCandidate(
            "Perry Como Magic Moments (Cover)", "yeaaassh", null, 199.5,
            "Magic Moments", "Perry Como", null, 199.0,
            hasSyncedLyrics: true, isInstrumental: false);

        // Short 2-char artist allowed within <= 2.0s, rejected past 2.0s
        double shortArtistTight = LyricMatcher.ScoreBroadCandidate(
            "IU 밤편지", "RandomUploader", null, 253.0,
            "밤편지", "IU", null, 252.0,
            hasSyncedLyrics: true, isInstrumental: false);

        double shortArtistTooLoose = LyricMatcher.ScoreBroadCandidate(
            "IU 밤편지", "RandomUploader", null, 253.0,
            "밤편지", "IU", null, 255.6,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(validUpload, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
        Assert.That(double.IsNegativeInfinity(driftedDuration), Is.True);
        Assert.That(double.IsNegativeInfinity(labeledCover), Is.True);
        Assert.That(shortArtistTight, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
        Assert.That(double.IsNegativeInfinity(shortArtistTooLoose), Is.True);
    }

    [Test]
    public void LrcQualityValidator_RejectsStubsZeroTimestampsAndOverflows()
    {
        var (stubLines, stubReason) = LrcQualityValidator.ParseAndValidate("[00:00.00] Instrumental", 200);
        Assert.That(stubLines, Is.Empty);
        Assert.That(stubReason, Is.EqualTo("stub_lrc"));

        var (singleLines, singleReason) = LrcQualityValidator.ParseAndValidate("[00:10.00] Lonely line", 200);
        Assert.That(singleLines, Is.Empty);
        Assert.That(singleReason, Is.EqualTo("stub_single_line"));

        var (zeroLines, zeroReason) = LrcQualityValidator.ParseAndValidate("[00:00.00] A\n[00:00.00] B", 200);
        Assert.That(zeroLines, Is.Empty);
        Assert.That(zeroReason, Is.EqualTo("invalid_timestamps"));

        var (overflowLines, overflowReason) = LrcQualityValidator.ParseAndValidate(
            "[04:00.00] A\n[04:10.00] B\n[04:20.00] C", 180);
        Assert.That(overflowLines, Is.Empty);
        Assert.That(overflowReason, Is.EqualTo("timestamp_overflow"));

        var (validLines, validReason) = LrcQualityValidator.ParseAndValidate(
            "[offset:+500]\n[00:02.00] One\n[00:05.00] Two", 180);
        Assert.That(validReason, Is.Null);
        Assert.That(validLines.Count, Is.EqualTo(2));
        Assert.That(validLines[0].TimeSeconds, Is.EqualTo(1.5).Within(0.01));
    }

    [Test]
    public async Task LoadTrackAsync_StopsAfterSingleExactAlbumGet()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
            {
                string json = JsonSerializer.Serialize(new
                {
                    id = 1,
                    trackName = "End of Beginning",
                    artistName = "Djo",
                    albumName = "DECIDE",
                    duration = 159.0,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("End of Beginning", "Djo", 159.2, "DECIDE");

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(handler.RequestedUrls[0], Does.Contain("/api/get?"));
        Assert.That(handler.RequestedUrls[0], Does.Contain("album_name=DECIDE"));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("First line"));
    }

    [Test]
    public async Task LoadTrackAsync_AlbumMissJumpsDirectlyToStructuredSearch()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
                return JsonResponse(HttpStatusCode.NotFound, "{}");

            if (req.RequestUri.AbsolutePath == "/api/search")
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 2,
                        trackName = "Sample Song",
                        artistName = "Sample Artist",
                        albumName = "Deluxe Edition",
                        duration = 200.0,
                        instrumental = false,
                        syncedLyrics = TwoLineSyncedLrc
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Sample Song", "Sample Artist", 200.0, "Single Edition");

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(2));
        Assert.That(handler.RequestedUrls[0], Does.Contain("album_name="));
        Assert.That(handler.RequestedUrls[1], Does.Contain("/api/search?track_name="));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("First line"));
    }

    [Test]
    public async Task LoadTrackAsync_NoAlbumSkipsExactGetAndStartsWithStructuredSearch()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/search")
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 3,
                        trackName = "No Album Song",
                        artistName = "Artist",
                        duration = 210.0,
                        instrumental = false,
                        syncedLyrics = TwoLineSyncedLrc
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("No Album Song", "Artist", 210.0);

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(handler.RequestedUrls[0], Does.Contain("/api/search?track_name="));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("First line"));
    }

    [Test]
    public async Task LoadTrackAsync_FallsThroughPlainOnlyGetToStructuredSearch()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
            {
                string plainOnly = JsonSerializer.Serialize(new
                {
                    id = 10,
                    trackName = "Test Song",
                    artistName = "Test Artist",
                    albumName = "Album",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = ""
                });
                return JsonResponse(HttpStatusCode.OK, plainOnly);
            }

            if (req.RequestUri.AbsolutePath == "/api/search")
            {
                string results = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 11,
                        trackName = "Test Song",
                        artistName = "Wrong Artist",
                        duration = 200.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Wrong lyrics\n[00:05.00] Wrong two"
                    },
                    new
                    {
                        id = 12,
                        trackName = "Test Song",
                        artistName = "Test Artist",
                        duration = 201.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Correct lyrics\n[00:05.00] Correct two"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, results);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Test Song", "Test Artist", 200.0, "Album");

        Assert.That(handler.RequestedUrls[1], Does.Contain("/api/search?track_name="));
        Assert.That(handler.RequestedUrls[1], Does.Not.Contain("q="));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Correct lyrics"));
    }

    [Test]
    public async Task LoadTrackAsync_MatchesDualScriptTitleViaAliasStep()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (req.RequestUri.AbsolutePath == "/api/search" &&
                query.Contains("Through%20the%20Night", StringComparison.OrdinalIgnoreCase) &&
                !query.Contains("%EB%B0%A4%ED%8E%B8%EC%A7%80", StringComparison.OrdinalIgnoreCase))
            {
                string results = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 20,
                        trackName = "Through the Night",
                        artistName = "IU",
                        duration = 253.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Good night\n[00:05.00] Sweet dreams"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, results);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("밤편지 (Through the Night)", "IU", 253.0);

        Assert.That(handler.RequestedUrls.Count, Is.LessThanOrEqualTo(3));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Good night"));
    }

    [Test]
    public async Task LoadTrackAsync_UsesBroadFallbackAfterStrictMissesAndRejectsBadCover()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("q=", StringComparison.Ordinal))
            {
                if (!query.Contains("yeaaassh", StringComparison.OrdinalIgnoreCase))
                {
                    string results = JsonSerializer.Serialize(new[]
                    {
                        new
                        {
                            id = 30,
                            trackName = "Magic Moments",
                            artistName = "Random Cover Singer",
                            duration = 199.5,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Cover lyrics\n[00:05.00] Cover two"
                        },
                        new
                        {
                            id = 31,
                            trackName = "Magic Moments (Live)",
                            artistName = "Perry Como",
                            duration = 199.5,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Live lyrics\n[00:05.00] Live two"
                        },
                        new
                        {
                            id = 32,
                            trackName = "Magic Moments",
                            artistName = "Perry Como",
                            duration = 199.0,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Real Perry Como lyrics\n[00:05.00] Line two"
                        }
                    });
                    return JsonResponse(HttpStatusCode.OK, results);
                }

                return JsonResponse(HttpStatusCode.OK, "[]");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Perry Como Magic Moments", "yeaaassh", 199.5);

        Assert.That(handler.RequestedUrls.Any(u => u.Contains("/api/search?q=", StringComparison.Ordinal)), Is.True);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Real Perry Como lyrics"));
    }

    [Test]
    public async Task LoadTrackAsync_EnforcesHardCapOfFiveRequestsOnTotalMiss()
    {
        using var handler = new StubHttpHandler(req =>
            req.RequestUri!.AbsolutePath == "/api/get"
                ? JsonResponse(HttpStatusCode.NotFound, "{}")
                : JsonResponse(HttpStatusCode.OK, "[]"));

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Artist A - Song Name", "Band One, Band Two", 200.0, "Album");

        Assert.That(handler.RequestedUrls.Count, Is.LessThanOrEqualTo(LyricsEngine.MaxRequestsPerTrack));
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(LyricsEngine.MaxRequestsPerTrack));
        Assert.That(handler.RequestedUrls.Any(u => u.Contains("/api/search?q=", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public async Task LoadTrackAsync_GlobalCircuitBreakerBlocksSubsequentDifferentTrack()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            var resp = JsonResponse(HttpStatusCode.TooManyRequests, "");
            resp.Headers.TryAddWithoutValidation("Retry-After", "60");
            return resp;
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("First Song", "Artist A", 180.0);
        Assert.That(engine.IsRateLimited(out var remaining), Is.True);
        Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero));
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));

        await engine.LoadTrackAsync("Second Different Song", "Artist B", 210.0);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Lyrics rate-limited — retrying..."));
    }

    [Test]
    public async Task LoadTrackAsync_StopsOn503BeforeBroadFallback()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            var resp = JsonResponse(HttpStatusCode.ServiceUnavailable, "");
            resp.Headers.TryAddWithoutValidation("Retry-After", "1");
            return resp;
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Some Song", "Some Artist", 180.0);

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.GetWindowAt(5.0).Current, Is.EqualTo("Lyrics rate-limited — retrying..."));
    }

    [Test]
    public async Task LoadTrackAsync_DurationToleranceAvoidsDuplicateCalls()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 40,
                    trackName = "Jitter Track",
                    artistName = "Artist",
                    duration = 199.5,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Jitter Track", "Artist", 199.4);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.IsTrackCached("Jitter Track", "Artist", 199.8), Is.True);

        await engine.LoadTrackAsync("Jitter Track", "Artist", 199.8);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task LoadTrackAsync_RetriesOnceWhenMissingAlbumArrivesAfterMiss()
    {
        bool albumArrived = false;
        using var handler = new StubHttpHandler(req =>
        {
            if (albumArrived &&
                req.RequestUri!.AbsolutePath == "/api/get" &&
                req.RequestUri.Query.Contains("album_name=Real%20Album", StringComparison.Ordinal))
            {
                string json = JsonSerializer.Serialize(new
                {
                    id = 50,
                    trackName = "Late Album Song",
                    artistName = "Artist",
                    albumName = "Real Album",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Recovered\n[00:05.00] Line two"
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return req.RequestUri!.AbsolutePath == "/api/get"
                ? JsonResponse(HttpStatusCode.NotFound, "{}")
                : JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Late Album Song", "Artist", 200.0);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("No synced lyrics found"));
        Assert.That(engine.IsTrackCached("Late Album Song", "Artist", 200.0, "Real Album"), Is.False);

        albumArrived = true;
        await engine.LoadTrackAsync("Late Album Song", "Artist", 200.0, "Real Album");
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Recovered"));
    }

    [Test]
    public async Task LoadTrackAsync_RetainsMultipleCandidatesAndBreaksTiesByAlbumAndDuration()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string results = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 101,
                    trackName = "Tie Song",
                    artistName = "Tie Artist",
                    albumName = "Other Album",
                    duration = 200.5,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Runner up\n[00:05.00] Line two"
                },
                new
                {
                    id = 102,
                    trackName = "Tie Song",
                    artistName = "Tie Artist",
                    albumName = "Target Album",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Winner\n[00:05.00] Line two"
                }
            });
            return JsonResponse(HttpStatusCode.OK, results);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Tie Song", "Tie Artist", 200.0);

        Assert.That(engine.CandidateCount, Is.EqualTo(2));
        Assert.That(engine.SelectedCandidateIndex, Is.EqualTo(0));
        // Closer duration (200.0 vs 200.5) wins the initial tie
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Winner"));

        Assert.That(engine.SelectNextCandidate(), Is.True);
        Assert.That(engine.SelectedCandidateIndex, Is.EqualTo(1));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Runner up"));
    }

    [Test]
    public async Task LoadTrackAsync_RejectsStubLrcAndLogsReason()
    {
        var logs = new List<string>();
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 60,
                    trackName = "Stub Song",
                    artistName = "Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "[00:00.00] Instrumental"
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = new LyricsEngine(
            "YtmSyncedLyrics.Tests/1.0",
            msg => logs.Add(msg),
            null,
            handler,
            interRequestDelayMs: 0);

        await engine.LoadTrackAsync("Stub Song", "Artist", 200.0);

        Assert.That(engine.GetWindowAt(5.0).Current, Is.EqualTo("No synced lyrics found"));
        Assert.That(logs.Any(l => l.Contains("reason=stub_lrc", StringComparison.Ordinal)), Is.True);
    }

    [TestCase("Bohemian Rhapsody - Remastered 2011")]
    [TestCase("Song Name - 2011 Remaster")]
    [TestCase("Song Name - Radio Edit")]
    [TestCase("Song Name - Deluxe Edition")]
    [TestCase("Song Name - Live at Wembley")]
    [TestCase("Song Name - Bonus Track")]
    [TestCase("Song Name - Instrumental")]
    [TestCase("Song Name - 2011")]
    public void TrySplitArtistTitle_RejectsEditionAndVersionSuffixes(string raw)
    {
        bool ok = LyricMatcher.TrySplitArtistTitle(raw, out _, out _, out _);
        Assert.That(ok, Is.False);
    }

    [Test]
    public void TrySplitArtistTitle_StillSplitsLegitimateSingleWordTitle()
    {
        bool ok = LyricMatcher.TrySplitArtistTitle("Taylor Swift - Clean", out string artist, out string title, out bool isSpaced);
        Assert.That(ok, Is.True);
        Assert.That(artist, Is.EqualTo("Taylor Swift"));
        Assert.That(title, Is.EqualTo("Clean"));
        Assert.That(isSpaced, Is.True);
    }

    [Test]
    public void ScoreCandidate_InstrumentalStrippingUsesWordBoundaries()
    {
        double against = LyricMatcher.ScoreCandidate(
            "Against the Wind (Instrumental)", "Bob Seger", null, 333,
            "Against the Wind", "Bob Seger", null, 333,
            hasSyncedLyrics: false, isInstrumental: true);

        double instinct = LyricMatcher.ScoreCandidate(
            "Instinct (Inst.)", "Sample Artist", null, 200,
            "Instinct", "Sample Artist", null, 200,
            hasSyncedLyrics: false, isInstrumental: true);

        Assert.That(against, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
        Assert.That(instinct, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
    }

    [Test]
    public void ProtectedBandNames_DoNotSplitAndRejectSoloFalsePositives()
    {
        string[] bands =
        [
            "Simon & Garfunkel",
            "Tyler, The Creator",
            "Florence + The Machine",
            "Earth, Wind & Fire"
        ];

        foreach (string band in bands)
        {
            Assert.That(LyricMatcher.HasCollabSeparator(band), Is.False, band);
            Assert.That(LyricMatcher.ExtractArtistCandidates(band), Is.Empty, band);
        }

        Assert.That(double.IsNegativeInfinity(LyricMatcher.ScoreCandidate(
            "Song", "Simon & Garfunkel", null, 200, "Song", "Simon", null, 200, true, false)), Is.True);
        Assert.That(double.IsNegativeInfinity(LyricMatcher.ScoreCandidate(
            "Song", "Tyler, The Creator", null, 200, "Song", "Tyler", null, 200, true, false)), Is.True);
        Assert.That(double.IsNegativeInfinity(LyricMatcher.ScoreCandidate(
            "Song", "Florence + The Machine", null, 200, "Song", "Florence", null, 200, true, false)), Is.True);
        Assert.That(double.IsNegativeInfinity(LyricMatcher.ScoreCandidate(
            "Song", "Earth, Wind & Fire", null, 200, "Song", "Earth", null, 200, true, false)), Is.True);

        var multi = LyricMatcher.ExtractArtistCandidates("Beit Habubot & אמיר אטיאס");
        Assert.That(multi.Count, Is.EqualTo(2));

        var protectedCollab = LyricMatcher.ExtractArtistCandidates("Florence + The Machine, Kid Cudi");
        Assert.That(protectedCollab.Count, Is.EqualTo(2));
        Assert.That(protectedCollab[0].Artist, Is.EqualTo("Florence + The Machine"));
    }

    [Test]
    public void ScoreBroadCandidate_RequiresTightDurationOrAlbumForLooseArtistSplit()
    {
        double tightNoAlbum = LyricMatcher.ScoreBroadCandidate(
            "איפה היית", "Beit Habubot & אמיר אטיאס", null, 200.0,
            "איפה היית", "Beit Habubot", null, 202.0,
            hasSyncedLyrics: true, isInstrumental: false);

        double looseNoAlbum = LyricMatcher.ScoreBroadCandidate(
            "איפה היית", "Beit Habubot & אמיר אטיאס", null, 200.0,
            "איפה היית", "Beit Habubot", null, 204.5,
            hasSyncedLyrics: true, isInstrumental: false);

        double looseWithAlbum = LyricMatcher.ScoreBroadCandidate(
            "איפה היית", "Beit Habubot & אמיר אטיאס", "רני", 200.0,
            "איפה היית", "Beit Habubot", "רני", 204.5,
            hasSyncedLyrics: true, isInstrumental: false);

        Assert.That(tightNoAlbum, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
        Assert.That(double.IsNegativeInfinity(looseNoAlbum), Is.True);
        Assert.That(looseWithAlbum, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
    }

    [Test]
    public async Task LoadTrackAsync_MultiArtistMissSkipsAlbumEnrichmentRetry()
    {
        using var handler = new StubHttpHandler(_ => JsonResponse(HttpStatusCode.OK, "[]"));
        using var engine = CreateFastEngine(handler);

        await engine.LoadTrackAsync("Multi Track", "Artist A & Artist B", 200.0);
        int callsAfterFirst = handler.RequestedUrls.Count;

        Assert.That(engine.IsTrackCached("Multi Track", "Artist A & Artist B", 200.0, "Late Album"), Is.True);
        await engine.LoadTrackAsync("Multi Track", "Artist A & Artist B", 200.0, "Late Album");
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(callsAfterFirst));
    }

    [Test]
    public async Task LoadTrackAsync_TransientErrorOverridesLowConfidenceInstrumental()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
            {
                string json = JsonSerializer.Serialize(new
                {
                    id = 70,
                    trackName = "Maybe Track",
                    artistName = "Artist",
                    albumName = "Other",
                    duration = 207.0,
                    instrumental = true,
                    syncedLyrics = ""
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            throw new HttpRequestException("Simulated transient timeout");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Maybe Track (Instrumental)", "Artist", 200.0, "Album");

        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Lyrics unavailable — retrying..."));
    }

    [Test]
    public async Task LoadTrackAsync_CacheBucketAnchorDoesNotDriftAcrossUpdates()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 80,
                    trackName = "Anchor Song",
                    artistName = "Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Anchor Song", "Artist", 200.0);
        Assert.That(engine.IsTrackCached("Anchor Song", "Artist", 202.0), Is.True);

        await engine.LoadTrackAsync("Anchor Song", "Artist", 202.0);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.IsTrackCached("Anchor Song", "Artist", 204.0), Is.False);
    }

    private static LyricsEngine CreateFastEngine(HttpMessageHandler handler)
        => new("YtmSyncedLyrics.Tests/1.0", null, null, handler, interRequestDelayMs: 0);

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(responder(request));
        }
    }
}