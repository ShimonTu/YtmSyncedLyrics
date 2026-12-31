using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using MacroDeck.Ui.Model.Surfaces;
using NUnit.Framework;
using YtmSyncedLyrics.Services;
using YtmSyncedLyrics.Widgets;

namespace YtmSyncedLyrics.Tests;

[TestFixture]
public sealed class YtmDesktopClientTests
{
    [Test]
    public void UpdateStateFromJson_ParsesMetadataAndClampsProgressToDuration()
    {
        using var client = new YtmDesktopClient(9863, null, null, dataDirectory: null);
        using var doc = JsonDocument.Parse(
            """
            {
              "video": {
                "id": "abc123",
                "title": "Test Title",
                "author": "Test Artist",
                "album": "Test Album",
                "durationSeconds": 100.0
              },
              "player": {
                "videoProgress": 150.0,
                "trackState": 1
              }
            }
            """);

        client.UpdateStateFromJson(doc.RootElement);
        var state = client.GetCurrentState();

        Assert.That(state, Is.Not.Null);
        Assert.That(state!.VideoId, Is.EqualTo("abc123"));
        Assert.That(state.Title, Is.EqualTo("Test Title"));
        Assert.That(state.Artist, Is.EqualTo("Test Artist"));
        Assert.That(state.Album, Is.EqualTo("Test Album"));
        Assert.That(state.IsPlaying, Is.True);
        Assert.That(state.DurationSeconds, Is.EqualTo(100.0));
        Assert.That(state.ProgressSeconds, Is.EqualTo(100.0));
    }

    [Test]
    public void ParseEngineIoTimeout_ComputesAndClampsHeartbeatWindow()
    {
        var fallback = TimeSpan.FromSeconds(60);

        Assert.That(
            YtmDesktopClient.ParseEngineIoTimeout("0{\"pingInterval\":25000,\"pingTimeout\":20000}", fallback),
            Is.EqualTo(TimeSpan.FromSeconds(55)));

        Assert.That(
            YtmDesktopClient.ParseEngineIoTimeout("0{\"pingInterval\":1000,\"pingTimeout\":1000}", fallback),
            Is.EqualTo(TimeSpan.FromSeconds(15)));

        Assert.That(
            YtmDesktopClient.ParseEngineIoTimeout("0{\"pingInterval\":200000,\"pingTimeout\":50000}", fallback),
            Is.EqualTo(TimeSpan.FromSeconds(120)));

        Assert.That(
            YtmDesktopClient.ParseEngineIoTimeout("0not-json", fallback),
            Is.EqualTo(fallback));
    }

    [Test]
    public void IsNamespacePacket_MatchesExactOrDelimitedNamespaceOnly()
    {
        Assert.That(YtmDesktopClient.IsNamespacePacket("40/api/v1/realtime", "40"), Is.True);
        Assert.That(YtmDesktopClient.IsNamespacePacket("40/api/v1/realtime,{\"sid\":\"1\"}", "40"), Is.True);
        Assert.That(YtmDesktopClient.IsNamespacePacket("44/api/v1/realtime,{\"message\":\"denied\"}", "44"), Is.True);
        Assert.That(YtmDesktopClient.IsNamespacePacket("40/api/v1/realtime2", "40"), Is.False);
        Assert.That(YtmDesktopClient.IsNamespacePacket("42/api/v1/realtime,[]", "40"), Is.False);
    }

    [Test]
    public void ResolveRestThrottleDelay_HonorsRetryAfterAndRateLimitResetHeaders()
    {
        using var deltaResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        deltaResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(25));
        Assert.That(YtmDesktopClient.ResolveRestThrottleDelay(deltaResp), Is.EqualTo(TimeSpan.FromSeconds(25)));

        using var resetResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resetResp.Headers.TryAddWithoutValidation("x-ratelimit-reset", "18");
        Assert.That(YtmDesktopClient.ResolveRestThrottleDelay(resetResp), Is.EqualTo(TimeSpan.FromSeconds(18)));

        using var fallbackResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.That(YtmDesktopClient.ResolveRestThrottleDelay(fallbackResp), Is.EqualTo(TimeSpan.FromSeconds(10)));
    }
}

[TestFixture]
public sealed class LyricsWidgetProviderTests
{
    [Test]
    public void ParseConfig_ReadsJsonObjectStringAndFallsBackOnInvalidJson()
    {
        using var objDoc = JsonDocument.Parse(
            """{"offsetSeconds":1.5,"port":9999,"fontSize":15,"secondaryFontSize":9,"activeColor":"#112233","inactiveColor":"#445566"}""");
        var objSurface = new UiSurface
        {
            Kind = UiSurfaceKinds.Widget,
            SessionMode = UiSessionModes.Shared,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["data"] = objDoc.RootElement.Clone()
            }
        };

        var parsed = LyricsWidgetInfo.ParseConfig(objSurface);
        Assert.That(parsed.OffsetSeconds, Is.EqualTo(1.5));
        Assert.That(parsed.Port, Is.EqualTo(9999));
        Assert.That(parsed.FontSize, Is.EqualTo(15));
        Assert.That(parsed.SecondaryFontSize, Is.EqualTo(9));
        Assert.That(parsed.ActiveColor, Is.EqualTo("#112233"));
        Assert.That(parsed.InactiveColor, Is.EqualTo("#445566"));

        using var badDoc = JsonDocument.Parse("\"{not valid json\"");
        var badSurface = new UiSurface
        {
            Kind = UiSurfaceKinds.Widget,
            SessionMode = UiSessionModes.Shared,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["widgetData"] = badDoc.RootElement.Clone()
            }
        };

        var fallback = LyricsWidgetInfo.ParseConfig(badSurface);
        Assert.That(fallback.Port, Is.EqualTo(PluginSettingsHelper.DefaultPort));
        Assert.That(fallback.OffsetSeconds, Is.EqualTo(PluginSettingsHelper.DefaultOffsetSeconds));
    }

    [Test]
    public void LyricsTileSession_UpdateWindowDeduplicatesAndTriggersChangedOnlyOnDelta()
    {
        using var wtDoc = JsonDocument.Parse($"\"{LyricsWidgetInfo.WidgetTypeId}\"");
        var surface = new UiSurface
        {
            Kind = UiSurfaceKinds.Widget,
            SessionMode = UiSessionModes.Shared,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["widgetType"] = wtDoc.RootElement.Clone()
            }
        };

        var initial = new LyricWindow("Prev", "Curr", "Next");
        using var session = new LyricsTileSession(surface, initial, initialRuntimeOffset: 0.0);

        int changeCount = 0;
        session.Changed += (_, _) => changeCount++;

        session.UpdateWindow(new LyricWindow("Prev", "Curr", "Next"), totalOffsetSeconds: 0.0);
        Assert.That(changeCount, Is.EqualTo(0));

        session.UpdateWindow(new LyricWindow("Curr", "Next", "After"), totalOffsetSeconds: 0.0);
        Assert.That(changeCount, Is.EqualTo(1));

        session.UpdateWindow(new LyricWindow("Curr", "Next", "After"), totalOffsetSeconds: 0.5);
        Assert.That(changeCount, Is.EqualTo(2));

        session.UpdateWindow(new LyricWindow("Curr", "Next", "After"), totalOffsetSeconds: 0.5, badgeSuffix: "2/3");
        Assert.That(changeCount, Is.EqualTo(3));
    }

    [Test]
    public void LyricsTileSession_CompactModeAndHiddenBadgeOmitOptionalNodes()
    {
        using var wtDoc = JsonDocument.Parse($"\"{LyricsWidgetInfo.WidgetTypeId}\"");
        using var dataDoc = JsonDocument.Parse("""{"compactMode":true,"showOffsetBadge":false}""");
        var surface = new UiSurface
        {
            Kind = UiSurfaceKinds.Widget,
            SessionMode = UiSessionModes.Shared,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["widgetType"] = wtDoc.RootElement.Clone(),
                ["data"] = dataDoc.RootElement.Clone()
            }
        };

        using var session = new LyricsTileSession(surface, new LyricWindow("Prev", "Curr", "Next"));
        Assert.That(session.CompactMode, Is.True);
        Assert.That(session.ShowOffsetBadge, Is.False);
        Assert.That(session.ShowPlainLyrics, Is.False);
        Assert.That(session.AutoScrollPlainLyrics, Is.True);

        int changeCount = 0;
        session.Changed += (_, _) => changeCount++;

        // Changing only prev/next or offset must not trigger a patch in compact/no-badge mode
        session.UpdateWindow(new LyricWindow("Other Prev", "Curr", "Other Next"), totalOffsetSeconds: 1.0, badgeSuffix: "2/3");
        Assert.That(changeCount, Is.EqualTo(0));

        session.UpdateWindow(new LyricWindow("Other Prev", "New Curr", "Other Next"), totalOffsetSeconds: 1.0);
        Assert.That(changeCount, Is.EqualTo(1));
    }
}
