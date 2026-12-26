using System.Collections.Generic;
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
    public void Registers_three_offset_actions()
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        using var plugin = new PluginIntegration(logger);

        Assert.That(plugin.Actions.Count, Is.EqualTo(3));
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

        Assert.That(inc.Succeeded, Is.True);
        Assert.That(dec.Succeeded, Is.True);
        Assert.That(reset.Succeeded, Is.True);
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
        foreach (var key in Strings.LocalizationCatalog.KeysOf("en"))
        {
            Assert.That(Strings.LocalizationCatalog.TryGetTemplate("en", key, out var text), Is.True);
            Assert.That(text, Is.Not.Empty);
        }
    }
}