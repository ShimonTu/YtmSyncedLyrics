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
    public bool CompactMode { get; set; }
    public bool ShowOffsetBadge { get; set; } = true;
    public bool ShowPlainLyrics { get; set; }
    public bool AutoScrollPlainLyrics { get; set; } = true;
}

public static class LyricsWidgetInfo
{
    public const string WidgetTypeId = "ytm-synced-lyrics-tile";

    private const string DefaultDataJson =
        """{"offsetSeconds":0,"port":9863,"fontSize":13,"secondaryFontSize":8,"activeColor":"#FF4E45","inactiveColor":"#71717A","compactMode":false,"showOffsetBadge":true,"showPlainLyrics":false,"autoScrollPlainLyrics":true}""";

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
            "inactiveColor": { "type": "string" },
            "compactMode": { "type": "boolean" },
            "showOffsetBadge": { "type": "boolean" },
            "showPlainLyrics": { "type": "boolean" },
            "autoScrollPlainLyrics": { "type": "boolean" }
          }
        }
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static WidgetTypeDescriptor Descriptor { get; } = new(
        Id: WidgetTypeId,
        Name: Strings.Widgets.LyricsTile.Name(),
        Description: Strings.Widgets.LyricsTile.Description(),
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
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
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
        catch (Exception ex) when (ex is JsonException or NotSupportedException or FormatException)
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

public abstract class LyricsUiSessionBase : IUiSession, IDisposable, IAsyncDisposable
{
    private UiView? _view;
    private int _disposed;

    protected object Sync { get; } = new();

    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    protected UiView View => _view ?? throw new InvalidOperationException("UI view has not been initialized.");

    public event EventHandler? Changed;
    public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

    protected void InitializeView(UiSurface surface, UiElement root)
    {
        var view = new UiView(surface, root);
        view.Changed += OnViewChanged;
        view.HandlerFaulted += OnViewHandlerFaulted;
        _view = view;
    }

    private void OnViewChanged(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        Changed?.Invoke(this, e);
    }

    private void OnViewHandlerFaulted(object? sender, UiHandlerFaultEventArgs e)
    {
        if (IsDisposed) return;
        var message = e.ToString() ?? "UI handler faulted.";
        Faulted?.Invoke(this, new UiSessionFaultedEventArgs(message, new InvalidOperationException(message)));
    }

    public UiTree BuildTree()
    {
        lock (Sync)
        {
            return View.Tree;
        }
    }

    public IReadOnlyList<UiPatch> DrainPatches()
    {
        lock (Sync)
        {
            return View.DrainPatches();
        }
    }

    public void Dispatch(UiEvent uiEvent)
    {
        if (uiEvent is null)
            return;

        lock (Sync)
        {
            View.Dispatch(uiEvent);
        }
    }

    public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin) => Dispatch(uiEvent);

    protected virtual void OnDisposed()
    {
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (Sync)
        {
            if (_view != null)
            {
                _view.Changed -= OnViewChanged;
                _view.HandlerFaulted -= OnViewHandlerFaulted;
                _view.Dispose();
            }
        }

        OnDisposed();
        GC.SuppressFinalize(this);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

public sealed class LyricsTileSession : LyricsUiSessionBase
{
    private const string OffsetBadgeColor = "#52525B";

    private readonly UiState<string> _prev = new(string.Empty);
    private readonly UiState<string> _curr = new("Connecting to YTMDesktop...");
    private readonly UiState<string> _next = new(string.Empty);
    private readonly UiState<string> _offsetLabel = new("0.00s");
    private readonly Action<LyricsTileSession>? _onDisposed;

    private LyricWindow? _lastRendered;
    private string _lastOffsetLabel = "0.00s";

    public bool IsSample { get; }
    public double OffsetSeconds { get; }
    public int Port { get; }
    public double FontSize { get; }
    public double SecondaryFontSize { get; }
    public string ActiveColor { get; }
    public string InactiveColor { get; }
    public bool CompactMode { get; }
    public bool ShowOffsetBadge { get; }
    public bool ShowPlainLyrics { get; }
    public bool AutoScrollPlainLyrics { get; }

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
        CompactMode = config.CompactMode;
        ShowOffsetBadge = config.ShowOffsetBadge;
        ShowPlainLyrics = config.ShowPlainLyrics;
        AutoScrollPlainLyrics = config.AutoScrollPlainLyrics;

        double startOffset = PluginSettingsHelper.NormalizeOffsetSeconds(OffsetSeconds + initialRuntimeOffset);
        _lastOffsetLabel = PluginSettingsHelper.FormatOffset(startOffset);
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

        var children = new List<UiElement>(4);
        if (!CompactMode)
        {
            children.Add(new UiTextRun
            {
                Key = "prev",
                Text = UiText.From(() => _prev.Value),
                Size = sideSize,
                Color = InactiveColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1,
                Wrap = false
            });
        }

        children.Add(new UiTextRun
        {
            Key = "curr",
            Text = UiText.From(() => _curr.Value),
            Size = activeSize,
            Weight = UiComponentTextWeights.Bold,
            Color = ActiveColor,
            Align = UiComponentAlignments.Center,
            MaxLines = CompactMode ? 3 : 2,
            Wrap = true
        });

        if (!CompactMode)
        {
            children.Add(new UiTextRun
            {
                Key = "next",
                Text = UiText.From(() => _next.Value),
                Size = sideSize,
                Color = InactiveColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1,
                Wrap = false
            });
        }

        if (ShowOffsetBadge)
        {
            children.Add(new UiTextRun
            {
                Key = "offset-badge",
                Text = UiText.From(() => _offsetLabel.Value),
                Size = badgeSize,
                Color = OffsetBadgeColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1,
                Wrap = false
            });
        }

        var root = new UiStack
        {
            Key = "root",
            Direction = UiComponentDirections.Vertical,
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Gap = UiSize.FromBasis(0.03),
            Padding = UiWidgetSafeArea.For(surface),
            Children = children
        };

        InitializeView(surface, root);
    }

    public void UpdateWindow(LyricWindow window, double? totalOffsetSeconds = null, string? badgeSuffix = null)
    {
        string curr = string.IsNullOrWhiteSpace(window.Current) ? "♪" : window.Current;
        var normalized = CompactMode
            ? new LyricWindow(string.Empty, curr, string.Empty)
            : new LyricWindow(window.Previous, curr, window.Next);
        string? newLabel = null;
        if (ShowOffsetBadge)
        {
            if (totalOffsetSeconds.HasValue)
            {
                string offsetPart = PluginSettingsHelper.FormatOffset(totalOffsetSeconds.Value);
                newLabel = string.IsNullOrWhiteSpace(badgeSuffix)
                    ? offsetPart
                    : $"{offsetPart} · {badgeSuffix}";
            }
            else if (!string.IsNullOrWhiteSpace(badgeSuffix))
            {
                newLabel = badgeSuffix;
            }
        }

        lock (Sync)
        {
            if (IsDisposed || IsSample)
                return;

            bool windowChanged = _lastRendered != normalized;
            bool labelChanged = newLabel != null && !string.Equals(_lastOffsetLabel, newLabel, StringComparison.Ordinal);
            if (!windowChanged && !labelChanged)
                return;

            using (View.Batch())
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

    protected override void OnDisposed() => _onDisposed?.Invoke(this);
}

public sealed class LyricsConfigSession : LyricsUiSessionBase
{
    public LyricsConfigSession(UiSurface surface)
    {
        var config = LyricsWidgetInfo.ParseConfig(surface);
        var offsetSec = new UiState<double>(PluginSettingsHelper.NormalizeOffsetSeconds(config.OffsetSeconds));
        var port = new UiState<double>(PluginSettingsHelper.NormalizePort(config.Port));
        var fontSize = new UiState<double>(PluginSettingsHelper.NormalizeFontSize(config.FontSize));
        var secondaryFontSize = new UiState<double>(PluginSettingsHelper.NormalizeSecondaryFontSize(config.SecondaryFontSize));
        var activeColor = new UiState<string>(PluginSettingsHelper.NormalizeHexColor(config.ActiveColor, PluginSettingsHelper.DefaultActiveColor));
        var inactiveColor = new UiState<string>(PluginSettingsHelper.NormalizeHexColor(config.InactiveColor, PluginSettingsHelper.DefaultInactiveColor));
        var compactMode = new UiState<bool>(config.CompactMode);
        var showOffsetBadge = new UiState<bool>(config.ShowOffsetBadge);
        var showPlainLyrics = new UiState<bool>(config.ShowPlainLyrics);
        var autoScrollPlainLyrics = new UiState<bool>(config.AutoScrollPlainLyrics);
        string? localLyricsFolder = LocalLrcProvider.EnsureDirectoryExists();

        var stackChildren = new List<UiElement>
        {
            new UiNumberInput
            {
                Key = "port",
                Label = Strings.Widgets.LyricsTile.Config.Port.Label(),
                Description = Strings.Widgets.LyricsTile.Config.Port.Description(),
                Min = PluginSettingsHelper.MinPort,
                Max = PluginSettingsHelper.MaxPort,
                Step = 1.0,
                Binding = Bind.To(port)
            },
            new UiNumberInput
            {
                Key = "offsetSeconds",
                Label = Strings.Widgets.LyricsTile.Config.OffsetSeconds.Label(),
                Description = Strings.Widgets.LyricsTile.Config.OffsetSeconds.Description(),
                Min = PluginSettingsHelper.MinOffsetSeconds,
                Max = PluginSettingsHelper.MaxOffsetSeconds,
                Step = 0.25,
                Binding = Bind.To(offsetSec)
            },
            new UiNumberInput
            {
                Key = "fontSize",
                Label = Strings.Widgets.LyricsTile.Config.FontSize.Label(),
                Description = Strings.Widgets.LyricsTile.Config.FontSize.Description(),
                Min = PluginSettingsHelper.MinFontSize,
                Max = PluginSettingsHelper.MaxFontSize,
                Step = 1.0,
                Binding = Bind.To(fontSize)
            },
            new UiNumberInput
            {
                Key = "secondaryFontSize",
                Label = Strings.Widgets.LyricsTile.Config.SecondaryFontSize.Label(),
                Description = Strings.Widgets.LyricsTile.Config.SecondaryFontSize.Description(),
                Min = PluginSettingsHelper.MinSecondaryFontSize,
                Max = PluginSettingsHelper.MaxSecondaryFontSize,
                Step = 1.0,
                Binding = Bind.To(secondaryFontSize)
            },
            new UiColorInput
            {
                Key = "activeColor",
                Label = Strings.Widgets.LyricsTile.Config.ActiveColor.Label(),
                Description = Strings.Widgets.LyricsTile.Config.ActiveColor.Description(),
                Binding = Bind.To(activeColor)
            },
            new UiColorInput
            {
                Key = "inactiveColor",
                Label = Strings.Widgets.LyricsTile.Config.InactiveColor.Label(),
                Description = Strings.Widgets.LyricsTile.Config.InactiveColor.Description(),
                Binding = Bind.To(inactiveColor)
            },
            new UiBooleanInput
            {
                Key = "compactMode",
                Label = Strings.Widgets.LyricsTile.Config.CompactMode.Label(),
                Description = Strings.Widgets.LyricsTile.Config.CompactMode.Description(),
                Binding = Bind.To(compactMode)
            },
            new UiBooleanInput
            {
                Key = "showOffsetBadge",
                Label = Strings.Widgets.LyricsTile.Config.ShowOffsetBadge.Label(),
                Description = Strings.Widgets.LyricsTile.Config.ShowOffsetBadge.Description(),
                Binding = Bind.To(showOffsetBadge)
            },
            new UiBooleanInput
            {
                Key = "showPlainLyrics",
                Label = Strings.Widgets.LyricsTile.Config.ShowPlainLyrics.Label(),
                Description = Strings.Widgets.LyricsTile.Config.ShowPlainLyrics.Description(),
                Binding = Bind.To(showPlainLyrics)
            },
            new UiBooleanInput
            {
                Key = "autoScrollPlainLyrics",
                Label = Strings.Widgets.LyricsTile.Config.AutoScrollPlainLyrics.Label(),
                Description = Strings.Widgets.LyricsTile.Config.AutoScrollPlainLyrics.Description(),
                Binding = Bind.To(autoScrollPlainLyrics)
            }
        };

        if (!string.IsNullOrWhiteSpace(localLyricsFolder))
        {
            stackChildren.Add(new UiCopyValue
            {
                Key = "localLyricsFolder",
                Label = Strings.Widgets.LyricsTile.Config.LocalLyricsFolder.Label(),
                Value = localLyricsFolder
            });
        }
        else
        {
            stackChildren.Add(new UiInstruction
            {
                Key = "localLyricsFolderHint",
                Text = Strings.Widgets.LyricsTile.Config.LocalLyricsFolder.Unavailable()
            });
        }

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
                        Children = stackChildren
                    }
                ]
            }
        };

        InitializeView(surface, root);
    }
}