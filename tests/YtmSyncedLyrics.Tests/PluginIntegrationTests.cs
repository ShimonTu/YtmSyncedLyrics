using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MacroDeck.Plugin.Testing;
using NUnit.Framework;
using Serilog;
using YtmSyncedLyrics.Services;

namespace YtmSyncedLyrics.Tests;

/// <summary>
/// Behaviour tests for offset controls, clamping, and harness wiring.
/// </summary>
[TestFixture]
public sealed class PluginIntegrationTests
{
    private static PluginTestHarness CreateHarness() =>
        PluginTestHarness.Create(builder => builder
            .UseLocalization(Strings.LocalizationCatalog)
            .RegisterIntegration<PluginIntegration>());

    [Test]
    public void Registers_expected_deck_actions()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        Assert.That(plugin.Actions.Count, Is.EqualTo(6));
    }

    [Test]
    public void AdjustRuntimeOffset_StepsAndClampsWithinSupportedRange()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.0));

        plugin.AdjustRuntimeOffset(0.25);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.25));

        plugin.AdjustRuntimeOffset(-0.50);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(-0.25));

        plugin.AdjustRuntimeOffset(100.0);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(PluginSettingsHelper.MaxOffsetSeconds));

        plugin.AdjustRuntimeOffset(-100.0);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(PluginSettingsHelper.MinOffsetSeconds));
    }

    [Test]
    public void AdjustRuntimeOffset_IgnoresNonFiniteValues()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        plugin.AdjustRuntimeOffset(0.50);
        plugin.AdjustRuntimeOffset(double.NaN);
        plugin.AdjustRuntimeOffset(double.PositiveInfinity);
        plugin.AdjustRuntimeOffset(double.NegativeInfinity);

        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.50));
    }

    [Test]
    public void ResetRuntimeOffset_ReturnsToZero()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        plugin.AdjustRuntimeOffset(-1.75);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(-1.75));

        plugin.ResetRuntimeOffset();
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.0));
    }

    [TestCase(null, 0.0)]
    [TestCase(double.NaN, 0.0)]
    [TestCase(double.PositiveInfinity, 0.0)]
    [TestCase(-25.0, -15.0)]
    [TestCase(25.0, 15.0)]
    [TestCase(1.25, 1.25)]
    public void NormalizeOffsetSeconds_ClampsAndHandlesInvalidValues(double? input, double expected)
    {
        Assert.That(PluginSettingsHelper.NormalizeOffsetSeconds(input), Is.EqualTo(expected));
    }

    [Test]
    public async Task Offset_action_executors_mutate_and_reset_runtime_offset()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        var actionsById = new Dictionary<string, MacroDeck.Sdk.Actions.IActionDefinition>();
        foreach (var action in plugin.Actions)
            actionsById[action.Id] = action;

        var incTask = actionsById["ytm-offset-increase"].CreateExecutor().ExecuteAsync(null!);
        Assert.That(incTask, Is.SameAs(MacroDeck.Sdk.Actions.ActionResult.SucceededTask));
        await incTask;
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.25));

        var decTask = actionsById["ytm-offset-decrease"].CreateExecutor().ExecuteAsync(null!);
        Assert.That(decTask, Is.SameAs(MacroDeck.Sdk.Actions.ActionResult.SucceededTask));
        await decTask;
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.0));

        await actionsById["ytm-offset-decrease"].CreateExecutor().ExecuteAsync(null!);
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(-0.25));

        var resetTask = actionsById["ytm-offset-reset"].CreateExecutor().ExecuteAsync(null!);
        Assert.That(resetTask, Is.SameAs(MacroDeck.Sdk.Actions.ActionResult.SucceededTask));
        await resetTask;
        Assert.That(plugin.RuntimeOffsetSeconds, Is.EqualTo(0.0));
    }

    [Test]
    public async Task Offset_actions_succeed_through_test_harness()
    {
        await using var harness = CreateHarness();
        await harness.InitializeIntegrationsAsync();

        var inc = await harness.Actions.ExecuteAsync(
            "ytm-offset-increase",
            new Dictionary<string, object?>());
        var dec = await harness.Actions.ExecuteAsync(
            "ytm-offset-decrease",
            new Dictionary<string, object?>());
        var reset = await harness.Actions.ExecuteAsync(
            "ytm-offset-reset",
            new Dictionary<string, object?>());
        var nextMatch = await harness.Actions.ExecuteAsync(
            "ytm-lyrics-next-match",
            new Dictionary<string, object?>());
        var scrollUp = await harness.Actions.ExecuteAsync(
            "ytm-lyrics-scroll-up",
            new Dictionary<string, object?>());
        var scrollDown = await harness.Actions.ExecuteAsync(
            "ytm-lyrics-scroll-down",
            new Dictionary<string, object?>());

        Assert.That(inc.Succeeded, Is.True);
        Assert.That(dec.Succeeded, Is.True);
        Assert.That(reset.Succeeded, Is.True);
        Assert.That(nextMatch.Succeeded, Is.True);
        Assert.That(scrollUp.Succeeded, Is.True);
        Assert.That(scrollDown.Succeeded, Is.True);
    }

    [Test]
    public async Task Unknown_action_fails_through_test_harness()
    {
        await using var harness = CreateHarness();
        await harness.InitializeIntegrationsAsync();

        var outcome = await harness.Actions.ExecuteAsync(
            "does-not-exist",
            new Dictionary<string, object?>());

        Assert.That(outcome.Succeeded, Is.False);
    }
}

/// <summary>
/// Guards localization catalog registration and key resolution.
/// </summary>
[TestFixture]
public sealed class LocalizationTests
{
    [Test]
    public void The_catalog_is_scoped_to_the_plugin_id()
    {
        Assert.That(Strings.LocalizationCatalog.Scope, Is.EqualTo("plugin:io.github.shimontu.ytm-synced-lyrics"));
    }

    [Test]
    public void English_is_the_default_culture()
    {
        Assert.That(Strings.LocalizationCatalog.DefaultCulture, Is.EqualTo("en"));
        Assert.That(Strings.LocalizationCatalog.Cultures, Does.Contain("en"));
    }

    [Test]
    public void Every_key_the_default_culture_declares_resolves_to_text()
    {
        var keys = Strings.LocalizationCatalog.KeysOf("en");
        Assert.That(keys, Does.Contain("Actions.OffsetDecrease.Name"));
        Assert.That(keys, Does.Contain("Actions.OffsetIncrease.Name"));
        Assert.That(keys, Does.Contain("Actions.OffsetReset.Name"));
        Assert.That(keys, Does.Contain("Widgets.LyricsTile.Name"));
        Assert.That(keys, Does.Not.Contain("Actions.LogMessage.Name"));

        foreach (var key in keys)
        {
            Assert.That(Strings.LocalizationCatalog.TryGetTemplate("en", key, out var text), Is.True);
            Assert.That(text, Is.Not.Empty);
        }
    }
}

[TestFixture]
public sealed class TrackLoadCoordinatorTests
{
    [Test]
    public async Task ObserveState_RetriesAndRecoversAfterUnexpectedExceptionCooldown()
    {
        int attempts = 0;
        using var handler = new ThrowingThenOkHandler(() =>
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
                throw new InvalidOperationException("Simulated unexpected load failure");

            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 900,
                    trackName = "Recovery Song",
                    artistName = "Recovery Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Recovered line\n[00:05.00] Second line"
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler, interRequestDelayMs: 0);
        var errorTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new PluginIntegration.TrackLoadCoordinator(
            debounceMs: 0,
            onShowLoading: static () => { },
            onTrackReady: () => readyTcs.TrySetResult(true),
            onUnexpectedError: ex => errorTcs.TrySetResult(ex),
            unexpectedErrorCooldownMs: 120);

        var state = new YtmPlaybackState("vid-1", "Recovery Song", "Recovery Artist", 2.0, true, 200.0);

        coordinator.ObserveState(state, engine, CancellationToken.None);

        var caught = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(caught, Is.TypeOf<InvalidOperationException>());
        Assert.That(coordinator.IsTrackReady(state, engine), Is.False);

        // Immediately observing during cooldown must not retry yet
        coordinator.ObserveState(state, engine, CancellationToken.None);
        Assert.That(Volatile.Read(ref attempts), Is.EqualTo(1));

        // After cooldown elapses, observing again must retry and recover
        await Task.Delay(180);
        coordinator.ObserveState(state, engine, CancellationToken.None);

        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(Volatile.Read(ref attempts), Is.EqualTo(2));
        Assert.That(coordinator.IsTrackReady(state, engine), Is.True);
        Assert.That(engine.GetWindowAt(2.0).Current, Is.EqualTo("Recovered line"));
    }

    [Test]
    public async Task ObserveState_DebouncesRapidTrackSwitchAndCancelsSupersededLoad()
    {
        var requestedUrls = new List<string>();
        using var handler = new RecordingHandler(req =>
        {
            lock (requestedUrls)
                requestedUrls.Add(req.RequestUri?.ToString() ?? string.Empty);

            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 901,
                    trackName = "Final Track",
                    artistName = "Artist B",
                    duration = 210.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Final lyric\n[00:05.00] Second line"
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler, interRequestDelayMs: 0);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new PluginIntegration.TrackLoadCoordinator(
            debounceMs: 120,
            onShowLoading: static () => { },
            onTrackReady: () => readyTcs.TrySetResult(true),
            onUnexpectedError: ex => readyTcs.TrySetException(ex));

        var skippedTrack = new YtmPlaybackState("vid-skip", "Skipped Track", "Artist A", 1.0, true, 180.0);
        var finalTrack = new YtmPlaybackState("vid-final", "Final Track", "Artist B", 2.0, true, 210.0);

        coordinator.ObserveState(skippedTrack, engine, CancellationToken.None);
        await Task.Delay(30);
        coordinator.ObserveState(finalTrack, engine, CancellationToken.None);

        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(coordinator.IsTrackReady(finalTrack, engine), Is.True);
        Assert.That(requestedUrls.Count, Is.EqualTo(1));
        Assert.That(requestedUrls[0], Does.Contain("Final Track"));
        Assert.That(requestedUrls[0], Does.Not.Contain("Skipped"));
    }

    [Test]
    public async Task ObserveState_DurationWobble200ToNullDoesNotReload()
    {
        int requests = 0;
        using var handler = new ThrowingThenOkHandler(() =>
        {
            Interlocked.Increment(ref requests);
            string json = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = 902,
                    trackName = "Steady Song",
                    artistName = "Steady Artist",
                    duration = 200.0,
                    instrumental = false,
                    syncedLyrics = "[00:01.00] Steady lyric\n[00:05.00] Second line"
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var engine = new LyricsEngine("YtmSyncedLyrics.Tests/1.0", null, null, handler, interRequestDelayMs: 0);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new PluginIntegration.TrackLoadCoordinator(
            debounceMs: 0,
            onShowLoading: static () => { },
            onTrackReady: () => readyTcs.TrySetResult(true),
            onUnexpectedError: ex => readyTcs.TrySetException(ex));

        var withDuration = new YtmPlaybackState("vid-wobble", "Steady Song", "Steady Artist", 2.0, true, 200.0);
        var withoutDuration = new YtmPlaybackState("vid-wobble", "Steady Song", "Steady Artist", 3.0, true, null);

        coordinator.ObserveState(withDuration, engine, CancellationToken.None);
        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.ObserveState(withoutDuration, engine, CancellationToken.None);
        coordinator.ObserveState(withDuration, engine, CancellationToken.None);
        await Task.Delay(50);

        Assert.That(Volatile.Read(ref requests), Is.EqualTo(1));
        Assert.That(coordinator.IsTrackReady(withoutDuration, engine), Is.True);
        Assert.That(coordinator.IsTrackReady(withDuration, engine), Is.True);
    }

    private sealed class ThrowingThenOkHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder());
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}

[TestFixture]
public sealed class PluginSettingsHelperTests
{
    [TestCase(null, 9863)]
    [TestCase(0, 9863)]
    [TestCase(70000, 9863)]
    [TestCase(8080, 8080)]
    public void NormalizePort_IntHandlesBounds(int? raw, int expected)
    {
        Assert.That(PluginSettingsHelper.NormalizePort(raw), Is.EqualTo(expected));
    }

    [TestCase("9863", 9863)]
    [TestCase(" 12345 ", 12345)]
    [TestCase("not-a-port", 9863)]
    [TestCase("-1", 9863)]
    public void ParsePort_ParsesOrFallsBack(string? raw, int expected)
    {
        Assert.That(PluginSettingsHelper.ParsePort(raw), Is.EqualTo(expected));
    }

    [TestCase(null, 13.0)]
    [TestCase(double.NaN, 13.0)]
    [TestCase(2.0, 6.0)]
    [TestCase(50.0, 30.0)]
    [TestCase(16.0, 16.0)]
    public void NormalizeFontSize_ClampsWithinBounds(double? raw, double expected)
    {
        Assert.That(PluginSettingsHelper.NormalizeFontSize(raw), Is.EqualTo(expected));
    }

    [TestCase(null, 8.0)]
    [TestCase(1.0, 4.0)]
    [TestCase(40.0, 24.0)]
    [TestCase(10.0, 10.0)]
    public void NormalizeSecondaryFontSize_ClampsWithinBounds(double? raw, double expected)
    {
        Assert.That(PluginSettingsHelper.NormalizeSecondaryFontSize(raw), Is.EqualTo(expected));
    }

    [TestCase("#abc", "#ABC")]
    [TestCase("ff4e45", "#FF4E45")]
    [TestCase("#11223344", "#11223344")]
    [TestCase("invalid", "#FF4E45")]
    [TestCase("", "#FF4E45")]
    public void NormalizeHexColor_NormalizesValidHexOrFallsBack(string raw, string expected)
    {
        Assert.That(PluginSettingsHelper.NormalizeHexColor(raw, "#FF4E45"), Is.EqualTo(expected));
    }

    [Test]
    public async Task ReadBoundedStringAsync_ReadsValidPayloadAndRejectsOversizedPayload()
    {
        using var smallContent = new StringContent("hello world", Encoding.UTF8, "text/plain");
        string result = await PluginSettingsHelper.ReadBoundedStringAsync(smallContent, 64, CancellationToken.None);
        Assert.That(result, Is.EqualTo("hello world"));

        using var largeContent = new StringContent(new string('a', 128), Encoding.UTF8, "text/plain");
        Assert.ThrowsAsync<System.IO.IOException>(async () =>
            await PluginSettingsHelper.ReadBoundedStringAsync(largeContent, 64, CancellationToken.None));
    }
}

[TestFixture]
public sealed class TrackOffsetStoreTests
{
    [Test]
    public void PersistsRestoresAndDeletesPerTrackOffsetsAcrossInstances()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ytm-offsets-{Guid.NewGuid():N}");
        try
        {
            var store = new TrackOffsetStore(tempDir);
            store.SetOffset("Bohemian Rhapsody", "Queen", 1.25);
            Assert.That(store.TryGetOffset("Bohemian Rhapsody", "Queen", out double loaded), Is.True);
            Assert.That(loaded, Is.EqualTo(1.25));

            var reloaded = new TrackOffsetStore(tempDir);
            Assert.That(reloaded.TryGetOffset("Bohemian Rhapsody", "Queen", out double persisted), Is.True);
            Assert.That(persisted, Is.EqualTo(1.25));

            reloaded.RemoveOffset("Bohemian Rhapsody", "Queen");
            var afterDelete = new TrackOffsetStore(tempDir);
            Assert.That(afterDelete.TryGetOffset("Bohemian Rhapsody", "Queen", out _), Is.False);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public void SettingZeroRemovesEntryAndPrunesAboveMaxEntries()
    {
        var store = new TrackOffsetStore(dataDirectory: null);
        store.SetOffset("Track A", "Artist", 0.75);
        Assert.That(store.Count, Is.EqualTo(1));

        store.SetOffset("Track A", "Artist", 0.0);
        Assert.That(store.Count, Is.EqualTo(0));

        for (int i = 0; i < TrackOffsetStore.MaxEntries + 10; i++)
            store.SetOffset($"Song {i}", "Artist", 0.5);

        Assert.That(store.Count, Is.EqualTo(TrackOffsetStore.MaxEntries));
    }
}