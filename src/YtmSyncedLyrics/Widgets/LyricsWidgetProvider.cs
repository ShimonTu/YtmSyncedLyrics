using System;
using System.Collections.Generic;
using System.Text.Json;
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
}

public static class LyricsWidgetInfo
{
    public const string WidgetTypeId = "ytm-synced-lyrics-tile";

    private const string DefaultDataJson = """{"offsetSeconds":0}""";

    private const string SchemaJson =
        """
        {
          "type": "object",
          "properties": {
            "offsetSeconds": { "type": "number" }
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
        Description: LocalizedText.FromLiteral("Connects directly to YouTube Music Desktop App (port 9863) and shows synced lyrics from LRCLIB."),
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
    private readonly object _sync = new();
    private readonly UiState<string> _prev = new(string.Empty);
    private readonly UiState<string> _curr = new("Connecting to YTMDesktop...");
    private readonly UiState<string> _next = new(string.Empty);
    private readonly UiView _view;
    private readonly Action<LyricsTileSession>? _onDisposed;
    private bool _disposed;

    public double OffsetSeconds { get; }

    public event EventHandler? Changed;
    public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

    public LyricsTileSession(
        UiSurface surface,
        LyricWindow? initialWindow,
        Action<LyricsTileSession>? onDisposed = null)
    {
        _onDisposed = onDisposed;

        bool isSample = UiWidgetSurface.IsSampleRequested(surface);
        var config = LyricsWidgetInfo.ParseConfig(surface);
        OffsetSeconds = config.OffsetSeconds;

        if (isSample)
        {
            _prev.Value = "Previous lyric line";
            _curr.Value = "Current synced lyric";
            _next.Value = "Next lyric line";
        }
        else if (initialWindow != null)
        {
            _prev.Value = initialWindow.Previous;
            _curr.Value = string.IsNullOrWhiteSpace(initialWindow.Current) ? "♪" : initialWindow.Current;
            _next.Value = initialWindow.Next;
        }

        var root = new UiStack
        {
            Key = "root",
            Direction = UiComponentDirections.Vertical,
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Gap = UiSize.FromBasis(0.04),
            Padding = UiWidgetSafeArea.For(surface),
            Children =
            [
                new UiTextRun
                {
                    Key = "prev",
                    Text = UiText.From(() => _prev.Value),
                    Size = UiSize.FromBasis(0.08),
                    Role = UiComponentTextRoles.Muted,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1,
                    Wrap = false
                },
                new UiTextRun
                {
                    Key = "curr",
                    Text = UiText.From(() => _curr.Value),
                    Size = UiSize.FromBasis(0.13),
                    Weight = UiComponentTextWeights.Bold,
                    Color = "#FF4E45",
                    Align = UiComponentAlignments.Center,
                    MaxLines = 2,
                    Wrap = true
                },
                new UiTextRun
                {
                    Key = "next",
                    Text = UiText.From(() => _next.Value),
                    Size = UiSize.FromBasis(0.08),
                    Role = UiComponentTextRoles.Muted,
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

    public void UpdateWindow(LyricWindow window)
    {
        lock (_sync)
        {
            if (_disposed) return;

            using (_view.Batch())
            {
                _prev.Value = window.Previous;
                _curr.Value = string.IsNullOrWhiteSpace(window.Current) ? "♪" : window.Current;
                _next.Value = window.Next;
            }
        }
    }

    private void OnViewChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Changed?.Invoke(this, e);
    }

    private void OnViewHandlerFaulted(object? sender, UiHandlerFaultEventArgs e)
    {
        if (_disposed) return;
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
        lock (_sync)
        {
            _view.Dispatch(uiEvent);
        }
    }

    public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin) => Dispatch(uiEvent);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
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
    private bool _disposed;

    public event EventHandler? Changed;
    public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

    public LyricsConfigSession(UiSurface surface)
    {
        var config = LyricsWidgetInfo.ParseConfig(surface);
        var offsetSec = new UiState<double>(config.OffsetSeconds);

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
                                Key = "offsetSeconds",
                                Label = "Sync Offset (seconds)",
                                Description = "Shift lyrics earlier (negative) or later (positive). Track & time come directly from YTMDesktop on port 9863.",
                                Min = -15.0,
                                Max = 15.0,
                                Step = 0.25,
                                Binding = Bind.To(offsetSec)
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
        if (_disposed) return;
        Changed?.Invoke(this, e);
    }

    private void OnViewHandlerFaulted(object? sender, UiHandlerFaultEventArgs e)
    {
        if (_disposed) return;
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
        lock (_sync)
        {
            _view.Dispatch(uiEvent);
        }
    }

    public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin) => Dispatch(uiEvent);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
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