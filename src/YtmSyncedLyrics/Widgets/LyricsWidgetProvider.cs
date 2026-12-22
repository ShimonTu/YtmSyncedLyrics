using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MacroDeck.Localization;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Events;
using MacroDeck.Ui.Model.Nodes;
using MacroDeck.Ui.Model.Patches;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;
using YtmSyncedLyrics.Services;

namespace YtmSyncedLyrics.Widgets;

public sealed class LyricsWidgetConfig
{
    public double OffsetSeconds { get; set; }
    public double Port { get; set; } = PluginSettingsHelper.DefaultPort;
    public double FontSize { get; set; } = PluginSettingsHelper.DefaultFontSize;
    public double SecondaryFontSize { get; set; } = PluginSettingsHelper.DefaultSecondaryFontSize;
    public string ActiveColor { get; set; } = PluginSettingsHelper.DefaultActiveColor;
    public string InactiveColor { get; set; } = PluginSettingsHelper.DefaultInactiveColor;
}

public static class LyricsWidgetInfo
{
    public const string WidgetTypeId = "ytm-synced-lyrics-tile";

    private const string DefaultDataJson =
        """{"offsetSeconds":0,"port":9863,"fontSize":13,"secondaryFontSize":8,"activeColor":"#FF4E45","inactiveColor":"#71717A"}""";

    private const string SchemaJson =
        """
        {
          "type": "object",
          "properties": {
            "offsetSeconds": { "type": "number", "minimum": -15, "maximum": 15 },
            "port": { "type": "number", "minimum": 1, "maximum": 65535 },
            "fontSize": { "type": "number", "minimum": 6, "maximum": 30 },
            "secondaryFontSize": { "type": "number", "minimum": 4, "maximum": 24 },
            "activeColor": { "type": "string" },
            "inactiveColor": { "type": "string" }
          }
        }
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static WidgetTypeDescriptor Descriptor { get; } = new(
        Id: WidgetTypeId,
        Name: LocalizedText.FromLiteral("YTM Synced Lyrics"),
        Description: LocalizedText.FromLiteral("Connects directly to YouTube Music Desktop App (configurable port, default 9863) and shows synced lyrics from LRCLIB."),
        DefaultData: DefaultDataJson,
        DataSchema: SchemaJson,
        HasConfiguration: true,
        Metadata: new Dictionary<string, string>()
    );

    public static LyricsWidgetConfig ParseConfig(UiSurface surface)
    {
        try
        {
            var data = UiWidgetSurface.Data(surface);
            if (TryDeserializeConfig(data, out var parsed))
                return parsed;
        }
        catch
        {
            // Fall through to attribute lookup
        }

        if (surface.Attributes.TryGetValue(UiWidgetSurfaceAttributes.Data, out var rawData) &&
            TryDeserializeConfig(rawData, out var fromData))
        {
            return fromData;
        }

        if (surface.Attributes.TryGetValue("widgetData", out var rawWidgetData) &&
            TryDeserializeConfig(rawWidgetData, out var fromWidgetData))
        {
            return fromWidgetData;
        }

        return new LyricsWidgetConfig();
    }

    private static bool TryDeserializeConfig(JsonElement element, out LyricsWidgetConfig config)
    {
        try
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var obj = element.Deserialize<LyricsWidgetConfig>(JsonOptions);
                if (obj != null)
                {
                    config = obj;
                    return true;
                }
            }
            else if (element.ValueKind == JsonValueKind.String)
            {
                var json = element.GetString();
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var obj = JsonSerializer.Deserialize<LyricsWidgetConfig>(json, JsonOptions);
                    if (obj != null)
                    {
                        config = obj;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed JSON and fall back
        }

        config = new LyricsWidgetConfig();
        return false;
    }

    public static bool MatchesSurface(UiSurface surface, string expectedKind)
    {
        if (expectedKind == UiSurfaceKinds.Widget && UiWidgetSurface.IsFor(surface, WidgetTypeId))
            return true;

        if (expectedKind == UiSurfaceKinds.Config && UiWidgetSurface.IsConfigurationFor(surface, WidgetTypeId))
            return true;

        return surface.Kind == expectedKind &&
               surface.Attributes.TryGetValue(UiWidgetSurfaceAttributes.WidgetType, out var raw) &&
               raw.ValueKind == JsonValueKind.String &&
               raw.GetString() is string wt &&
               (string.Equals(wt, WidgetTypeId, StringComparison.OrdinalIgnoreCase) ||
                wt.EndsWith("." + WidgetTypeId, StringComparison.OrdinalIgnoreCase) ||
                wt.EndsWith(":" + WidgetTypeId, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class LyricsTileSession : IUiSession, IDisposable, IAsyncDisposable
{
    private const string OffsetBadgeColor = "#52525B";

    private readonly object _sync = new();
    private readonly UiState<string> _prev = new(string.Empty);
    private readonly UiState<string> _curr = new("Connecting to YTMDesktop...");
    private readonly UiState<string> _next = new(string.Empty);
    private readonly UiState<string> _offsetLabel = new("0.00s");
    private readonly UiView _view;
    private readonly Action<LyricsTileSession>? _onDisposed;

    private LyricWindow? _lastRendered;
    private string _lastOffsetLabel = "0.00s";
    private int _disposed;

    public bool IsSample { get; }
    public double OffsetSeconds { get; }
    public int Port { get; }
    public double FontSize { get; }
    public double SecondaryFontSize { get; }
    public string ActiveColor { get; }
    public string InactiveColor { get; }

    public event EventHandler? Changed;
    public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

    public LyricsTileSession(
        UiSurface surface,
        LyricWindow? initialWindow,
        Action<LyricsTileSession>? onDisposed = null)
        : this(surface, initialWindow, initialRuntimeOffset: 0.0, onDisposed: onDisposed)
    {
    }

    public LyricsTileSession(
        UiSurface surface,
        LyricWindow? initialWindow,
        double initialRuntimeOffset,
        Action<LyricsTileSession>? onDisposed = null)
    {
        _onDisposed = onDisposed;

        IsSample = UiWidgetSurface.IsSampleRequested(surface);
        var config = LyricsWidgetInfo.ParseConfig(surface);
        OffsetSeconds = PluginSettingsHelper.NormalizeOffsetSeconds(config.OffsetSeconds);
        Port = PluginSettingsHelper.NormalizePort(config.Port);
        FontSize = PluginSettingsHelper.NormalizeFontSize(config.FontSize);
        SecondaryFontSize = PluginSettingsHelper.NormalizeSecondaryFontSize(config.SecondaryFontSize);
        ActiveColor = PluginSettingsHelper.NormalizeHexColor(config.ActiveColor, PluginSettingsHelper.DefaultActiveColor);
        InactiveColor = PluginSettingsHelper.NormalizeHexColor(config.InactiveColor, PluginSettingsHelper.DefaultInactiveColor);

        double startOffset = PluginSettingsHelper.NormalizeOffsetSeconds(OffsetSeconds + initialRuntimeOffset);
        _lastOffsetLabel = FormatOffset(startOffset);
        _offsetLabel.Value = _lastOffsetLabel;

        if (IsSample)
        {
            _prev.Value = "Previous lyric line";
            _curr.Value = "Current synced lyric";
            _next.Value = "Next lyric line";
            _lastRendered = new LyricWindow(_prev.Value, _curr.Value, _next.Value);
        }
        else if (initialWindow != null)
        {
            string curr = string.IsNullOrWhiteSpace(initialWindow.Current) ? "♪" : initialWindow.Current;
            _prev.Value = initialWindow.Previous;
            _curr.Value = curr;
            _next.Value = initialWindow.Next;
            _lastRendered = new LyricWindow(initialWindow.Previous, curr, initialWindow.Next);
        }

        var sideSize = UiSize.FromBasis(PluginSettingsHelper.ToBasis(SecondaryFontSize));
        var activeSize = UiSize.FromBasis(PluginSettingsHelper.ToBasis(FontSize));
        var badgeSize = UiSize.FromBasis(Math.Clamp(PluginSettingsHelper.ToBasis(SecondaryFontSize) * 0.45, 0.025, 0.048));

        var root = new UiStack
        {
            Key = "root",
            Direction = UiComponentDirections.Vertical,
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Gap = UiSize.FromBasis(0.03),
            Padding = UiWidgetSafeArea.For(surface),
            Children =
            [
                new UiTextRun
                {
                    Key = "prev",
                    Text = UiText.From(() => _prev.Value),
                    Size = sideSize,
                    Color = InactiveColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1,
                    Wrap = false
                },
                new UiTextRun
                {
                    Key = "curr",
                    Text = UiText.From(() => _curr.Value),
                    Size = activeSize,
                    Weight = UiComponentTextWeights.Bold,
                    Color = ActiveColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 2,
                    Wrap = true
                },
                new UiTextRun
                {
                    Key = "next",
                    Text = UiText.From(() => _next.Value),
                    Size = sideSize,
                    Color = InactiveColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1,
                    Wrap = false
                },
                new UiTextRun
                {
                    Key = "offset-badge",
                    Text = UiText.From(() => _offsetLabel.Value),
                    Size = badgeSize,
                    Color = OffsetBadgeColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1,
                    Wrap = false
                }
            ]
        };

        _view = new UiView(surface, root);
        _view.Changed += OnViewChanged;
        _view.HandlerFaulted += OnViewHandlerFaulted;
    }

    public void UpdateWindow(LyricWindow window, double? totalOffsetSeconds = null)
    {
        string curr = string.IsNullOrWhiteSpace(window.Current) ? "♪" : window.Current;
        var normalized = new LyricWindow(window.Previous, curr, window.Next);
        string? newLabel = totalOffsetSeconds.HasValue
            ? FormatOffset(totalOffsetSeconds.Value)
            : null;

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 || IsSample)
                return;

            bool windowChanged = _lastRendered != normalized;
            bool labelChanged = newLabel != null && !string.Equals(_lastOffsetLabel, newLabel, StringComparison.Ordinal);
            if (!windowChanged && !labelChanged)
                return;

            using (_view.Batch())
            {
                if (windowChanged)
                {
                    _lastRendered = normalized;
                    _prev.Value = normalized.Previous;
                    _curr.Value = normalized.Current;
                    _next.Value = normalized.Next;
                }

                if (labelChanged && newLabel != null)
                {
                    _lastOffsetLabel = newLabel;
                    _offsetLabel.Value = newLabel;
                }
            }
        }
    }

    private static string FormatOffset(double seconds)
    {
        double clamped = PluginSettingsHelper.NormalizeOffsetSeconds(seconds);
        if (Math.Abs(clamped) < 0.005)
            clamped = 0.0;
        return $"{clamped:+0.00;-0.00;0.00}s";
    }

    private void OnViewChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Changed?.Invoke(this, e);
    }

    private void OnViewHandlerFaulted(object? sender, UiHandlerFaultEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var message = e.ToString() ?? "UI handler faulted.";
        Faulted?.Invoke(this, new UiSessionFaultedEventArgs(message, new InvalidOperationException(message)));
    }

    public UiTree BuildTree()
    {
        lock (_sync)
        {
            return _view.Tree;
        }
    }

    public IReadOnlyList<UiPatch> DrainPatches()
    {
        lock (_sync)
        {
            return _view.DrainPatches();
        }
    }

    public void Dispatch(UiEvent uiEvent)
    {
        if (uiEvent is null)
            return;

        lock (_sync)
        {
            _view.Dispatch(uiEvent);
        }
    }

    public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin) => Dispatch(uiEvent);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            _view.Changed -= OnViewChanged;
            _view.HandlerFaulted -= OnViewHandlerFaulted;
            _view.Dispose();
        }

        _onDisposed?.Invoke(this);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class LyricsConfigSession : IUiSession, IDisposable, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly UiView _view;
    private int _disposed;

    public event EventHandler? Changed;
    public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

    public LyricsConfigSession(UiSurface surface)
    {
        var config = LyricsWidgetInfo.ParseConfig(surface);
        var offsetSec = new UiState<double>(PluginSettingsHelper.NormalizeOffsetSeconds(config.OffsetSeconds));
        var port = new UiState<double>(PluginSettingsHelper.NormalizePort(config.Port));
        var fontSize = new UiState<double>(PluginSettingsHelper.NormalizeFontSize(config.FontSize));
        var secondaryFontSize = new UiState<double>(PluginSettingsHelper.NormalizeSecondaryFontSize(config.SecondaryFontSize));
        var activeColor = new UiState<string>(PluginSettingsHelper.NormalizeHexColor(config.ActiveColor, PluginSettingsHelper.DefaultActiveColor));
        var inactiveColor = new UiState<string>(PluginSettingsHelper.NormalizeHexColor(config.InactiveColor, PluginSettingsHelper.DefaultInactiveColor));

        var root = new UiWidgetConfiguration
        {
            Key = "config",
            Properties = new UiWidgetProperties
            {
                Key = "properties",
                Children =
                [
                    new UiConfigStack
                    {
                        Key = "stack",
                        Direction = UiComponentDirections.Vertical,
                        Gap = UiStackGaps.Medium,
                        Children =
                        [
                            new UiNumberInput
                            {
                                Key = "port",
                                Label = "YTMDesktop Port",
                                Description = "Local Companion Server port on 127.0.0.1 (default: 9863).",
                                Min = 1.0,
                                Max = 65535.0,
                                Step = 1.0,
                                Binding = Bind.To(port)
                            },
                            new UiNumberInput
                            {
                                Key = "offsetSeconds",
                                Label = "Sync Offset (seconds)",
                                Description = "Shift lyrics later (negative) or earlier (positive).",
                                Min = PluginSettingsHelper.MinOffsetSeconds,
                                Max = PluginSettingsHelper.MaxOffsetSeconds,
                                Step = 0.25,
                                Binding = Bind.To(offsetSec)
                            },
                            new UiNumberInput
                            {
                                Key = "fontSize",
                                Label = "Active Lyric Size (% of tile)",
                                Description = "Current line size relative to tile basis (default: 13).",
                                Min = 6.0,
                                Max = 30.0,
                                Step = 1.0,
                                Binding = Bind.To(fontSize)
                            },
                            new UiNumberInput
                            {
                                Key = "secondaryFontSize",
                                Label = "Previous / Next Line Size (% of tile)",
                                Description = "Side lines size relative to tile basis (default: 8).",
                                Min = 4.0,
                                Max = 24.0,
                                Step = 1.0,
                                Binding = Bind.To(secondaryFontSize)
                            },
                            new UiColorInput
                            {
                                Key = "activeColor",
                                Label = "Active Lyric Color (hex)",
                                Description = "Hex color for the current line (e.g. #FF4E45).",
                                Binding = Bind.To(activeColor)
                            },
                            new UiColorInput
                            {
                                Key = "inactiveColor",
                                Label = "Previous / Next Line Color (hex)",
                                Description = "Hex color for surrounding lines (e.g. #71717A).",
                                Binding = Bind.To(inactiveColor)
                            }
                        ]
                    }
                ]
            }
        };

        _view = new UiView(surface, root);
        _view.Changed += OnViewChanged;
        _view.HandlerFaulted += OnViewHandlerFaulted;
    }

    private void OnViewChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Changed?.Invoke(this, e);
    }

    private void OnViewHandlerFaulted(object? sender, UiHandlerFaultEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var message = e.ToString() ?? "UI handler faulted.";
        Faulted?.Invoke(this, new UiSessionFaultedEventArgs(message, new InvalidOperationException(message)));
    }

    public UiTree BuildTree()
    {
        lock (_sync)
        {
            return _view.Tree;
        }
    }

    public IReadOnlyList<UiPatch> DrainPatches()
    {
        lock (_sync)
        {
            return _view.DrainPatches();
        }
    }

    public void Dispatch(UiEvent uiEvent)
    {
        if (uiEvent is null)
            return;

        lock (_sync)
        {
            _view.Dispatch(uiEvent);
        }
    }

    public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin) => Dispatch(uiEvent);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            _view.Changed -= OnViewChanged;
            _view.HandlerFaulted -= OnViewHandlerFaulted;
            _view.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}