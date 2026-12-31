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
    public void LrcQualityValidator_StripsEnhancedWordTimestampsAndPreservesInterludes()
    {
        string enhancedLrc =
            "[00:01.00]\n" +
            "[00:05.00] <00:05.00>Hel<00:05.20>lo <00:05.50>world\n" +
            "[00:10.00]\n" +
            "[00:12.00]\n" +
            "[00:30.00] <00:30.00>Second <00:30.40>line";

        var (lines, reason) = LrcQualityValidator.ParseAndValidate(enhancedLrc, 180);
        Assert.That(reason, Is.Null);
        Assert.That(lines.Count, Is.EqualTo(3));
        Assert.That(lines[0], Is.EqualTo(new LyricLine(5.0, "Hello world")));
        Assert.That(lines[1], Is.EqualTo(new LyricLine(10.0, string.Empty)));
        Assert.That(lines[2], Is.EqualTo(new LyricLine(30.0, "Second line")));
    }

    [Test]
    public async Task GetWindowAt_ClearsCurrentDuringBlankInterludeWhileKeepingPrevAndNext()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 85,
                    trackName = "Interlude Song",
                    artistName = "Artist",
                    duration = 180.0,
                    instrumental = false,
                    syncedLyrics = "[00:05.00] First line\n[00:10.00]\n[00:40.00] After solo"
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Interlude Song", "Artist", 180.0);

        var duringFirst = engine.GetWindowAt(7.0);
        Assert.That(duringFirst.Current, Is.EqualTo("First line"));
        Assert.That(duringFirst.Next, Is.EqualTo("After solo"));

        var duringInterlude = engine.GetWindowAt(20.0);
        Assert.That(duringInterlude.Previous, Is.EqualTo("First line"));
        Assert.That(duringInterlude.Current, Is.EqualTo(string.Empty));
        Assert.That(duringInterlude.Next, Is.EqualTo("After solo"));

        var afterSolo = engine.GetWindowAt(42.0);
        Assert.That(afterSolo.Previous, Is.EqualTo("First line"));
        Assert.That(afterSolo.Current, Is.EqualTo("After solo"));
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
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Lyrics rate-limited - retrying..."));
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
        Assert.That(engine.GetWindowAt(5.0).Current, Is.EqualTo("Lyrics rate-limited - retrying..."));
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

        string[] patternBands =
        [
            "Tom Petty & The Heartbreakers",
            "Bruce Springsteen & The E Street Band",
            "Prince & The Revolution",
            "Joan Jett & The Blackhearts"
        ];

        foreach (string band in patternBands)
        {
            Assert.That(LyricMatcher.HasCollabSeparator(band), Is.False, band);
            Assert.That(LyricMatcher.ExtractArtistCandidates(band), Is.Empty, band);
        }

        // Real collaborations featuring "The <Artist>" still split cleanly
        var realTheCollab = LyricMatcher.ExtractArtistCandidates("Metro Boomin & The Weeknd");
        Assert.That(realTheCollab.Count, Is.EqualTo(2));
        Assert.That(realTheCollab[0].Artist, Is.EqualTo("Metro Boomin"));
        Assert.That(realTheCollab[1].Artist, Is.EqualTo("The Weeknd"));

        // Backing band inside a strict comma collaboration stays intact as one artist
        var backingBandCollab = LyricMatcher.ExtractArtistCandidates("Tom Petty & The Heartbreakers, Stevie Nicks");
        Assert.That(backingBandCollab.Count, Is.EqualTo(2));
        Assert.That(backingBandCollab[0].Artist, Is.EqualTo("Tom Petty & The Heartbreakers"));
        Assert.That(backingBandCollab[1].Artist, Is.EqualTo("Stevie Nicks"));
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

        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Lyrics unavailable - retrying..."));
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

    [Test]
    public async Task LoadTrackAsync_RetriesOnceWhenMissingDurationArrivesAfterMiss()
    {
        bool durationArrived = false;
        using var handler = new StubHttpHandler(req =>
        {
            if (durationArrived &&
                req.RequestUri!.AbsolutePath == "/api/search" &&
                req.RequestUri.Query.Contains("q=", StringComparison.Ordinal))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 81,
                        trackName = "Late Duration Song",
                        artistName = "Artist",
                        duration = 200.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Found with duration\n[00:05.00] Line two"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Late Duration Song", "Artist", durationSeconds: null);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("No synced lyrics found"));
        Assert.That(engine.IsTrackCached("Late Duration Song", "Artist", 200.0), Is.False);

        durationArrived = true;
        await engine.LoadTrackAsync("Late Duration Song", "Artist", 200.0);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Found with duration"));
        Assert.That(engine.IsTrackCached("Late Duration Song", "Artist", 200.0), Is.True);
        Assert.That(engine.IsTrackCached("Late Duration Song", "Artist", durationSeconds: null), Is.True);
    }

    [Test]
    public async Task LoadTrackAsync_LateDurationAfterFoundUsesCacheWithoutDuplicateCall()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 82,
                    trackName = "Early Found Song",
                    artistName = "Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Early Found Song", "Artist", durationSeconds: null);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));

        // Compatible duration arriving late reuses the Found bucket instead of hitting LRCLIB again
        Assert.That(engine.IsTrackCached("Early Found Song", "Artist", 201.0), Is.True);
        await engine.LoadTrackAsync("Early Found Song", "Artist", 201.0);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));

        // A drastically different edition duration does not reuse the incompatible bucket
        Assert.That(engine.IsTrackCached("Early Found Song", "Artist", 360.0), Is.False);
    }

    [Test]
    public async Task LoadTrackAsync_TransientNullDurationWobbleReusesCachedBucket()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 83,
                    trackName = "Wobble Song",
                    artistName = "Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Wobble Song", "Artist", 200.0);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));

        Assert.That(engine.IsTrackCached("Wobble Song", "Artist", durationSeconds: null), Is.True);
        await engine.LoadTrackAsync("Wobble Song", "Artist", durationSeconds: null);
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task LoadTrackAsync_EvictsOldestEntriesPastMaxCacheEntries()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            string title = Uri.UnescapeDataString(query.Split("track_name=")[1].Split('&')[0]);
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = Math.Abs(title.GetHashCode(StringComparison.Ordinal)),
                    trackName = title,
                    artistName = "Cache Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = TwoLineSyncedLrc
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        int total = LyricsEngine.MaxCacheEntries + 5;
        for (int i = 0; i < total; i++)
        {
            await engine.LoadTrackAsync($"Track Number {i}", "Cache Artist", 200.0);
        }

        Assert.That(engine.IsTrackCached("Track Number 0", "Cache Artist", 200.0), Is.False);
        Assert.That(engine.IsTrackCached($"Track Number {total - 1}", "Cache Artist", 200.0), Is.True);
    }

    [Test]
    public async Task LoadTrackAsync_UsesSearchSplitReversedWhenPrimarySplitReturnsEmpty()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (req.RequestUri.AbsolutePath == "/api/search" &&
                query.Contains("track_name=Magic%20Moments", StringComparison.OrdinalIgnoreCase) &&
                query.Contains("artist_name=Perry%20Como", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 84,
                        trackName = "Magic Moments",
                        artistName = "Perry Como",
                        duration = 199.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Reversed split hit\n[00:05.00] Line two"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Magic Moments - Perry Como", "RandomUploader", 199.0);

        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Reversed split hit"));
        Assert.That(handler.RequestedUrls.Any(u =>
            u.Contains("track_name=Magic Moments", StringComparison.OrdinalIgnoreCase) &&
            u.Contains("artist_name=Perry Como", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [Test]
    public async Task LoadTrackAsync_FallsBackToPlainLyricsAndSupportsManualScrolling()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 86,
                    trackName = "Plain Only Song",
                    artistName = "Plain Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "",
                    plainLyrics = "Line one\n\nLine two\nLine three"
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Plain Only Song", "Plain Artist", 200.0);

        Assert.That(engine.ActiveStatusKey, Is.EqualTo("plain"));
        var (isPlain, current, total, isAuto, isUnverified) = engine.GetPlainLyricsState(50.0);
        Assert.That(isPlain, Is.True);
        Assert.That(current, Is.EqualTo(1));
        Assert.That(total, Is.EqualTo(3));
        Assert.That(isAuto, Is.True);
        Assert.That(isUnverified, Is.False);
        Assert.That(engine.GetWindowAt(50.0), Is.EqualTo(new LyricWindow(string.Empty, "Line one", "Line two")));

        Assert.That(engine.ScrollPlainLyrics(-1), Is.False);
        Assert.That(engine.ScrollPlainLyrics(1), Is.True);
        Assert.That(engine.GetWindowAt(50.0), Is.EqualTo(new LyricWindow("Line one", "Line two", "Line three")));

        Assert.That(engine.ScrollPlainLyrics(1), Is.True);
        Assert.That(engine.GetWindowAt(50.0), Is.EqualTo(new LyricWindow("Line two", "Line three", string.Empty)));
        Assert.That(engine.ScrollPlainLyrics(1), Is.False);
    }

    [Test]
    public void CleanAndScore_HandlesWithCollaboratorSoundtrackSubtitlesAndAlbumWrappers()
    {
        Assert.That(LyricMatcher.StripFeaturing("luther (with SZA)"), Is.EqualTo("luther"));
        Assert.That(LyricMatcher.StripFeaturing("With or Without You"), Is.EqualTo("With or Without You"));
        var featured = LyricMatcher.ExtractFeaturedArtistsFromTitle("luther (with SZA)");
        Assert.That(featured.Count, Is.EqualTo(1));
        Assert.That(featured[0], Is.EqualTo("SZA"));
        Assert.That(LyricMatcher.StripSubtitleBrackets("Enemy (from the series Arcane League of Legends)"), Is.EqualTo("Enemy"));
        Assert.That(LyricMatcher.StripSubtitleBrackets("Song Name (Live)"), Is.EqualTo("Song Name (Live)"));
        Assert.That(LyricMatcher.CleanAlbumForQuery("DECIDE - Single"), Is.EqualTo("DECIDE"));
        Assert.That(LyricMatcher.CleanAlbumForQuery("Album Name (Deluxe Edition)"), Is.EqualTo("Album Name"));

        double withScore = LyricMatcher.ScoreCandidate(
            "luther (with SZA)", "Kendrick Lamar", null, 178.0,
            "luther", "Kendrick Lamar", null, 178.0,
            hasSyncedLyrics: true, isInstrumental: false);
        Assert.That(withScore, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));

        double ostScore = LyricMatcher.ScoreCandidate(
            "Enemy (from the series Arcane)", "Imagine Dragons", null, 173.0,
            "Enemy", "Imagine Dragons", null, 173.0,
            hasSyncedLyrics: true, isInstrumental: false);
        Assert.That(ostScore, Is.GreaterThanOrEqualTo(LyricMatcher.MinAcceptedScore));
    }

    [Test]
    public async Task LoadTrackAsync_DualSingerInTitleMatchesSingleCreditedSecondaryArtist()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("artist_name=SZA", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 201,
                        trackName = "All The Stars",
                        artistName = "SZA",
                        duration = 232.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Love lets you know\n[00:05.00] Second line"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("All The Stars (with SZA)", "Kendrick Lamar", 232.0);

        Assert.That(engine.ActiveStatusKey, Is.EqualTo("synced"));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Love lets you know"));
    }

    [Test]
    public async Task LoadTrackAsync_SplitTitleHitsOnFirstCallWithoutWastingUploaderQuery()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("track_name=End%20of%20Beginning", StringComparison.OrdinalIgnoreCase) &&
                query.Contains("artist_name=Djo", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 202,
                        trackName = "End of Beginning",
                        artistName = "Djo",
                        duration = 159.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Just one more tear\n[00:05.00] Second line"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Djo - End of Beginning", "Warner Records", 159.0);

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Just one more tear"));
    }

    [Test]
    public async Task LoadTrackAsync_QualityGatedEarlyStopEscalatesBorderlineExactGet()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
            {
                string borderline = JsonSerializer.Serialize(new
                {
                    id = 203,
                    trackName = "Exact Track",
                    artistName = "Exact Artist",
                    albumName = "Target Album",
                    duration = 208.0, // 8s off -> score < 95, should escalate
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Drifted line\n[00:05.00] Line two"
                });
                return JsonResponse(HttpStatusCode.OK, borderline);
            }

            string better = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 204,
                    trackName = "Exact Track",
                    artistName = "Exact Artist",
                    albumName = "Target Album",
                    duration = 200.0, // exact duration -> beats borderline hit
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Tight synced line\n[00:05.00] Line two"
                }
            });
            return JsonResponse(HttpStatusCode.OK, better);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Exact Track", "Exact Artist", 200.0, "Target Album");

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(2));
        Assert.That(engine.CandidateCount, Is.EqualTo(2));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Tight synced line"));
    }

    [Test]
    public async Task LoadTrackAsync_SameArtistCoverGetsCoverOwnSyncedLyrics()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("track_name=Blank%20Space", StringComparison.OrdinalIgnoreCase) &&
                query.Contains("artist_name=Boyce%20Avenue", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 205,
                        trackName = "Blank Space",
                        artistName = "Boyce Avenue",
                        duration = 225.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Boyce Avenue synced line\n[00:05.00] Second line"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Blank Space (Cover)", "Boyce Avenue", 225.0);

        Assert.That(engine.ActiveStatusKey, Is.EqualTo("synced"));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Boyce Avenue synced line"));
    }

    [Test]
    public async Task LoadTrackAsync_LabeledYouTubeCoverFallsBackToOriginalPlainLyrics()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("artist_name=Taylor%20Swift", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 206,
                        trackName = "Blank Space",
                        artistName = "Taylor Swift",
                        duration = 231.0,
                        instrumental = false,
                        syncedLyrics = "[00:05.00] Nice to meet you\n[00:10.00] Where you been"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Blank Space (Taylor Swift Cover)", "RandomYouTuber", 215.0);

        Assert.That(engine.ActiveStatusKey, Is.EqualTo("plain"));
        var (isPlain, _, total, isAuto, isUnverified) = engine.GetPlainLyricsState(50.0);
        Assert.That(isPlain, Is.True);
        Assert.That(total, Is.EqualTo(2));
        Assert.That(isAuto, Is.True);
        Assert.That(isUnverified, Is.False);
        Assert.That(engine.GetWindowAt(50.0).Current, Is.EqualTo("Nice to meet you"));
    }

    [Test]
    public async Task LoadTrackAsync_UnlabeledCoverFallsBackOnlyForDistinctiveTitles()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("Bohemian%20Rhapsody", StringComparison.OrdinalIgnoreCase) &&
                !query.Contains("artist_name=", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 207,
                        trackName = "Bohemian Rhapsody",
                        artistName = "Queen",
                        duration = 354.0,
                        instrumental = false,
                        syncedLyrics = "[00:02.00] Is this the real life\n[00:06.00] Is this just fantasy"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            if (query.Contains("Stay", StringComparison.OrdinalIgnoreCase) &&
                !query.Contains("artist_name=", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 208,
                        trackName = "Stay",
                        artistName = "The Kid LAROI",
                        duration = 141.0,
                        instrumental = false,
                        syncedLyrics = "[00:02.00] I do the same thing\n[00:06.00] I told you that I never would"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        using var engine = CreateFastEngine(handler);

        // Distinctive 2-word title gets unverified plain cover fallback
        await engine.LoadTrackAsync("Bohemian Rhapsody", "JaneDoeMusic", 340.0);
        Assert.That(engine.ActiveStatusKey, Is.EqualTo("plain"));
        var (isPlain, _, _, isAuto, isUnverified) = engine.GetPlainLyricsState(60.0);
        Assert.That(isPlain, Is.True);
        Assert.That(isAuto, Is.True);
        Assert.That(isUnverified, Is.True);

        // Generic single-word title is NOT matched title-only
        await engine.LoadTrackAsync("Stay", "JaneDoeMusic", 141.0);
        Assert.That(engine.ActiveStatusKey, Is.EqualTo("not_found"));
    }

    [Test]
    public async Task GetWindowAt_AutoScrollsPlainLyricsAndHonorsManualBiasAndReset()
    {
        using var handler = new StubHttpHandler(_ =>
        {
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 209,
                    trackName = "Paced Plain Song",
                    artistName = "Paced Artist",
                    duration = 100.0,
                    instrumental = false,
                    syncedLyrics = "",
                    plainLyrics = "First line here\nSecond line here\n\nThird line after break\nFourth final line"
                }
            });
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using var engine = CreateFastEngine(handler);
        await engine.LoadTrackAsync("Paced Plain Song", "Paced Artist", 100.0);

        // During intro (< 6s) shows intro cue with first line preview
        Assert.That(engine.GetWindowAt(2.0), Is.EqualTo(new LyricWindow(string.Empty, "♪ ...", "First line here")));

        // Automatically advances across the song duration
        Assert.That(engine.GetWindowAt(10.0).Current, Is.EqualTo("First line here"));
        Assert.That(engine.GetWindowAt(85.0).Current, Is.EqualTo("Fourth final line"));

        // Manual nudge shifts forward/backward relative to estimated position and resets cleanly
        Assert.That(engine.GetWindowAt(10.0).Current, Is.EqualTo("First line here"));
        Assert.That(engine.ScrollPlainLyrics(1), Is.True);
        Assert.That(engine.GetWindowAt(10.0).Current, Is.EqualTo("Second line here"));

        engine.ResetPlainLineBias();
        Assert.That(engine.GetWindowAt(10.0).Current, Is.EqualTo("First line here"));

        // Disabling auto-scroll falls back to manual index
        Assert.That(engine.GetWindowAt(85.0, autoScrollPlain: false).Current, Is.EqualTo("Second line here"));

        // Disabling plain lyrics fallback hides plain text and reports no synced lyrics
        Assert.That(engine.GetWindowAt(10.0, autoScrollPlain: true, showPlainLyrics: false).Current, Is.EqualTo("No synced lyrics found"));
    }

    [Test]
    public async Task LoadTrackAsync_UsesLocalLrcOverrideWithoutCallingLrclib()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ytm-lrc-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(tempDir, "Local Song.lrc"),
                "[00:01.00] Title fallback line\n[00:05.00] Line two");
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(tempDir, "Local Artist - Local Song.lrc"),
                "[00:01.00] Artist pair preferred\n[00:05.00] Line two");

            using var handler = new StubHttpHandler(_ => throw new InvalidOperationException("LRCLIB should not be called"));
            using var engine = new LyricsEngine(
                "YtmSyncedLyrics.Tests/1.0",
                null,
                null,
                handler,
                interRequestDelayMs: 0,
                localLyricsDirectory: tempDir);

            await engine.LoadTrackAsync("Local Song", "Local Artist", 180.0);

            Assert.That(handler.RequestedUrls, Is.Empty);
            Assert.That(engine.ActiveStatusKey, Is.EqualTo("synced"));
            Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Artist pair preferred"));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task LoadTrackAsync_PicksUpNewlyDroppedLocalLrcWithoutRestart()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ytm-lrc-live-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            using var handler = new StubHttpHandler(_ => JsonResponse(HttpStatusCode.OK, "[]"));
            using var engine = new LyricsEngine(
                "YtmSyncedLyrics.Tests/1.0",
                null,
                null,
                handler,
                interRequestDelayMs: 0,
                localLyricsDirectory: tempDir);

            await engine.LoadTrackAsync("Rare Track", "Rare Artist", 180.0);
            Assert.That(engine.ActiveStatusKey, Is.EqualTo("not_found"));
            Assert.That(engine.IsTrackCached("Rare Track", "Rare Artist", 180.0), Is.True);
            int callsBeforeDrop = handler.RequestedUrls.Count;

            // Drop a new local .lrc file and bump directory timestamp so change is deterministic
            string lrcPath = System.IO.Path.Combine(tempDir, "Rare Artist - Rare Track.lrc");
            System.IO.File.WriteAllText(lrcPath, "[00:01.00] Newly dropped local line\n[00:05.00] Line two");
            System.IO.Directory.SetLastWriteTimeUtc(tempDir, DateTime.UtcNow.AddSeconds(2));

            Assert.That(engine.IsTrackCached("Rare Track", "Rare Artist", 180.0), Is.False);
            await engine.LoadTrackAsync("Rare Track", "Rare Artist", 180.0);

            Assert.That(handler.RequestedUrls.Count, Is.EqualTo(callsBeforeDrop));
            Assert.That(engine.ActiveStatusKey, Is.EqualTo("synced"));
            Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Newly dropped local line"));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task LoadTrackAsync_LocalLrcMatchesTitleFirstOrderCoverTagAndMinorTypo()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ytm-lrc-fuzzy-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(tempDir, "Beauty and a beast our last night.lrc"),
                "[00:01.00] Show you off tonight\n[00:05.00] Second line");

            using var handler = new StubHttpHandler(_ => throw new InvalidOperationException("LRCLIB should not be called"));
            using var engine = new LyricsEngine(
                "YtmSyncedLyrics.Tests/1.0",
                null,
                null,
                handler,
                interRequestDelayMs: 0,
                localLyricsDirectory: tempDir);

            await engine.LoadTrackAsync("Beauty And A Beat (Cover)", "Our Last Night", 210.0);

            Assert.That(handler.RequestedUrls, Is.Empty);
            Assert.That(engine.ActiveStatusKey, Is.EqualTo("synced"));
            Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Show you off tonight"));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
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