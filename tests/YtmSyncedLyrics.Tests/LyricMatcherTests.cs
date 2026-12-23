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
    [TestCase("End of Beginning (Official Video)", "End of Beginning")]
    [TestCase("Song Name [Official Music Video] [4K]", "Song Name")]
    [TestCase("Song Name (2011 Remaster)", "Song Name")]
    [TestCase("Song Name (Live - 2011 Remaster)", "Song Name (Live - 2011 Remaster)")]
    [TestCase("Song Name (Official Live Video)", "Song Name (Official Live Video)")]
    [TestCase("Song Name - Official Audio", "Song Name")]
    [TestCase("Video Games", "Video Games")]
    public void CleanTitleForQuery_PreservesVersionIdentity(string raw, string expected)
    {
        Assert.That(LyricMatcher.CleanTitleForQuery(raw), Is.EqualTo(expected));
    }

    [TestCase("Perry Como-Magic Moments", "Perry Como", "Magic Moments", false)]
    [TestCase("Djo - End of Beginning", "Djo", "End of Beginning", true)]
    public void TrySplitArtistTitle_SplitsUgcUploads(string raw, string expectedArtist, string expectedTitle, bool expectedSpaced)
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
    public void ScoreCandidate_RejectsCoverLiveRemixAndTributeMismatches()
    {
        double remixVsStudio = LyricMatcher.ScoreCandidate(
            "Another Brick in the Wall (Remix)", "Pink Floyd", null, 200,
            "Another Brick in the Wall", "Pink Floyd", null, 200,
            hasSyncedLyrics: true, isInstrumental: false);

        double liveVsStudio = LyricMatcher.ScoreCandidate(
            "Hotel California (Live)", "Eagles", null, 390,
            "Hotel California", "Eagles", null, 390,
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
    public void ScoreBroadCandidate_RecoversUnhyphenatedEmbeddedArtistOnlyWithTightDuration()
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

        Assert.That(validUpload, Is.GreaterThanOrEqualTo(LyricMatcher.MinBroadAcceptedScore));
        Assert.That(double.IsNegativeInfinity(driftedDuration), Is.True);
        Assert.That(double.IsNegativeInfinity(labeledCover), Is.True);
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
                    trackName = "End of Beginning",
                    artistName = "Djo",
                    albumName = "DECIDE",
                    duration = 159.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] First line"
                });
                return JsonResponse(HttpStatusCode.OK, json);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler);
        await engine.LoadTrackAsync("End of Beginning", "Djo", 159.2, "DECIDE");

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(handler.RequestedUrls[0], Does.Contain("/api/get?"));
        Assert.That(handler.RequestedUrls[0], Does.Contain("album_name=DECIDE"));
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
                    trackName = "Test Song",
                    artistName = "Test Artist",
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
                        trackName = "Test Song",
                        artistName = "Wrong Artist",
                        duration = 200.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Wrong lyrics"
                    },
                    new
                    {
                        trackName = "Test Song",
                        artistName = "Test Artist",
                        duration = 201.0,
                        instrumental = false,
                        syncedLyrics = "[00:01.00] Correct lyrics"
                    }
                });
                return JsonResponse(HttpStatusCode.OK, results);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler);
        await engine.LoadTrackAsync("Test Song", "Test Artist", 200.0);

        Assert.That(handler.RequestedUrls[1], Does.Contain("/api/search?track_name="));
        Assert.That(handler.RequestedUrls[1], Does.Not.Contain("q="));
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Correct lyrics"));
    }

    [Test]
    public async Task LoadTrackAsync_UsesBroadFallbackAfterStrictMissesAndRejectsBadCover()
    {
        using var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            if (query.Contains("q=", StringComparison.Ordinal))
            {
                // Return a cover, a live cut, and the true match on the broad title query
                if (!query.Contains("yeaaassh", StringComparison.OrdinalIgnoreCase))
                {
                    string results = JsonSerializer.Serialize(new[]
                    {
                        new
                        {
                            trackName = "Magic Moments",
                            artistName = "Random Cover Singer",
                            duration = 199.5,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Cover lyrics"
                        },
                        new
                        {
                            trackName = "Magic Moments (Live)",
                            artistName = "Perry Como",
                            duration = 199.5,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Live lyrics"
                        },
                        new
                        {
                            trackName = "Magic Moments",
                            artistName = "Perry Como",
                            duration = 199.0,
                            instrumental = false,
                            syncedLyrics = "[00:01.00] Real Perry Como lyrics"
                        }
                    });
                    return JsonResponse(HttpStatusCode.OK, results);
                }

                return JsonResponse(HttpStatusCode.OK, "[]");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler);
        await engine.LoadTrackAsync("Perry Como Magic Moments", "yeaaassh", 199.5);

        Assert.That(handler.RequestedUrls.Any(u => u.Contains("/api/search?q=", StringComparison.Ordinal)), Is.True);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Real Perry Como lyrics"));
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

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler);
        await engine.LoadTrackAsync("Some Song", "Some Artist", 180.0);

        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));
        Assert.That(engine.GetWindowAt(5.0).Current, Is.EqualTo("Lyrics unavailable — retrying..."));
    }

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