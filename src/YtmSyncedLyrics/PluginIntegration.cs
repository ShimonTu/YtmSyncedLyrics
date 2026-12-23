using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Variables;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Model.Surfaces;
using Serilog;
using YtmSyncedLyrics.Services;
using YtmSyncedLyrics.Widgets;

namespace YtmSyncedLyrics;

public sealed class PluginIntegration : IPluginIntegration, IWidgetTypeProvider, IUiProvider, IDisposable
{
    private const long VarWarningIntervalMs = 60_000;
    private const double OffsetStepSeconds = 0.25;

    private readonly ILogger _logger;
    private readonly object _sessionsLock = new();
    private readonly object _loopLock = new();
    private readonly object _publishStateLock = new();
    private readonly object _offsetLock = new();
    private readonly List<LyricsTileSession> _activeTileSessions = [];
    private readonly SemaphoreSlim _hostCallLock = new(1, 1);
    private readonly SemaphoreSlim _serviceLock = new(1, 1);
    private readonly Dictionary<string, Guid> _outputVarIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastPublishedValues = new(StringComparer.Ordinal);

    private IIntegrationContext? _context;
    private YtmDesktopClient? _ytmClient;
    private LyricsEngine? _lyricsEngine;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private LyricWindow _lastWindow = new(string.Empty, "Connecting to YTMDesktop...", string.Empty);
    private LyricWindow? _pendingPublishWindow;
    private bool _pendingOffsetPublish;
    private bool _publishRunning;
    private bool _pendingResetVars;
    private int _activePort = PluginSettingsHelper.DefaultPort;
    private double _runtimeOffsetSeconds;
    private long _lastHostCallTick;
    private long _lastVarWarnTick;
    private bool _hasTrackWindow;
    private int _disposed;

    public PluginIntegration(ILogger logger)
    {
        _logger = logger.ForContext<PluginIntegration>();
        Actions =
        [
            new OffsetActionDefinition(
                id: "ytm-offset-decrease",
                name: "Lyrics Offset -0.25s",
                description: "Shift synced lyrics 0.25 seconds later across active tiles.",
                execute: () => AdjustRuntimeOffset(-OffsetStepSeconds)),
            new OffsetActionDefinition(
                id: "ytm-offset-increase",
                name: "Lyrics Offset +0.25s",
                description: "Shift synced lyrics 0.25 seconds earlier across active tiles.",
                execute: () => AdjustRuntimeOffset(OffsetStepSeconds)),
            new OffsetActionDefinition(
                id: "ytm-offset-reset",
                name: "Lyrics Offset Reset",
                description: "Reset runtime synced lyrics offset to 0.00s.",
                execute: ResetRuntimeOffset)
        ];
    }

    public IReadOnlyList<IActionDefinition> Actions { get; }

    public string ProviderName => "YTM Synced Lyrics";

    public double RuntimeOffsetSeconds
    {
        get
        {
            lock (_offsetLock)
            {
                return _runtimeOffsetSeconds;
            }
        }
    }

    public IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
    [
        new UiSurfaceDeclaration
        {
            Kind = UiSurfaceKinds.Widget,
            SessionMode = UiSessionModes.Shared
        },
        new UiSurfaceDeclaration
        {
            Kind = UiSurfaceKinds.Preview,
            SessionMode = UiSessionModes.Shared
        },
        new UiSurfaceDeclaration
        {
            Kind = UiSurfaceKinds.Config,
            SessionMode = UiSessionModes.Exclusive
        }
    ];

    public IReadOnlyList<UiPageDeclaration> Pages { get; } = [];

    public void AdjustRuntimeOffset(double deltaSeconds = OffsetStepSeconds)
    {
        if (!double.IsFinite(deltaSeconds))
            return;

        double updated;
        lock (_offsetLock)
        {
            updated = PluginSettingsHelper.NormalizeOffsetSeconds(_runtimeOffsetSeconds + deltaSeconds);
            _runtimeOffsetSeconds = updated;
        }

        _logger.Information("Adjusted lyrics sync offset to {Offset}.", FormatOffset(updated));
        RefreshActiveSessionsNow();
    }

    public void ResetRuntimeOffset()
    {
        lock (_offsetLock)
        {
            _runtimeOffsetSeconds = 0.0;
        }

        _logger.Information("Reset lyrics sync offset to 0.00s.");
        RefreshActiveSessionsNow();
    }

    public Task InitializeAsync(IIntegrationContext context)
    {
        _context = context;
        lock (_publishStateLock)
        {
            _pendingResetVars = true;
            _pendingPublishWindow = null;
            _pendingOffsetPublish = false;
        }

        int port;
        lock (_loopLock)
        {
            port = _activePort;
        }

        StartServices(context.Http.UserAgent, port);
        _logger.Information("YTM Synced Lyrics initialized (direct YTMDesktop Companion API on 127.0.0.1:{Port}).", port);
        return Task.CompletedTask;
    }

    public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken)
    {
        await context.RegisterWidgetTypeAsync(LyricsWidgetInfo.Descriptor, cancellationToken);
        _logger.Information("Registered widget type {WidgetTypeId}.", LyricsWidgetInfo.WidgetTypeId);
    }

    public IReadOnlyList<WidgetTypeDescriptor> GetWidgetTypes() => [LyricsWidgetInfo.Descriptor];

    public async Task<IUiSession?> CreateSessionAsync(UiSessionRequest request, CancellationToken cancellationToken)
    {
        if (LyricsWidgetInfo.MatchesSurface(request.Surface, UiSurfaceKinds.Config))
        {
            IUiSession configSession = new LyricsConfigSession(request.Surface);
            return configSession;
        }

        bool isWidget = LyricsWidgetInfo.MatchesSurface(request.Surface, UiSurfaceKinds.Widget);
        bool isPreview = LyricsWidgetInfo.MatchesSurface(request.Surface, UiSurfaceKinds.Preview);

        if (isWidget || isPreview)
        {
            LyricWindow initialWindow;
            int currentPort;
            lock (_loopLock)
            {
                initialWindow = _lastWindow;
                currentPort = _activePort;
            }

            var tileSession = new LyricsTileSession(
                request.Surface,
                initialWindow,
                initialRuntimeOffset: RuntimeOffsetSeconds,
                onDisposed: removed =>
                {
                    lock (_sessionsLock)
                    {
                        _activeTileSessions.Remove(removed);
                    }
                });

            lock (_sessionsLock)
            {
                _activeTileSessions.Add(tileSession);
            }

            if (isWidget && !tileSession.IsSample)
            {
                await EnsurePortAsync(_context?.Http.UserAgent, tileSession.Port, cancellationToken);
            }
            else
            {
                StartServices(_context?.Http.UserAgent, currentPort);
            }

            _logger.Information(
                "Opened {Kind} tile session (port={Port}, offset={Offset}s, size={FontSize}%/{SecondaryFontSize}%, colors={ActiveColor}/{InactiveColor}).",
                isPreview ? "PREVIEW" : "WIDGET",
                tileSession.Port,
                tileSession.OffsetSeconds,
                tileSession.FontSize,
                tileSession.SecondaryFontSize,
                tileSession.ActiveColor,
                tileSession.InactiveColor);

            return tileSession;
        }

        throw new NotSupportedException($"Unsupported UI surface kind '{request.Surface.Kind}'.");
    }

    public async Task ShutdownAsync()
    {
        lock (_publishStateLock)
        {
            _pendingPublishWindow = null;
            _pendingOffsetPublish = false;
        }

        await StopServicesAsync();

        List<LyricsTileSession> toClose;
        lock (_sessionsLock)
        {
            toClose = [.. _activeTileSessions];
            _activeTileSessions.Clear();
        }

        foreach (var session in toClose)
        {
            await session.DisposeAsync();
        }

        _context = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_publishStateLock)
        {
            _pendingPublishWindow = null;
            _pendingOffsetPublish = false;
        }

        CancellationTokenSource? cts;
        YtmDesktopClient? client;
        LyricsEngine? engine;

        lock (_loopLock)
        {
            cts = _loopCts;
            client = _ytmClient;
            engine = _lyricsEngine;
            _loopCts = null;
            _loopTask = null;
            _ytmClient = null;
            _lyricsEngine = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        client?.Dispose();
        engine?.Dispose();
        _hostCallLock.Dispose();
        _serviceLock.Dispose();
    }

    private YtmDesktopClient CreateYtmClient(int port)
    {
        YtmDesktopClient? created = null;
        created = new YtmDesktopClient(
            port,
            msg => _logger.Information("{Message}", msg),
            (ex, msg) =>
            {
                if (ex != null)
                    _logger.Warning(ex, "{Message}", msg);
                else
                    _logger.Warning("{Message}", msg);
            });
        created.StatusUpdated += (status, forceShow) =>
        {
            var statusWindow = new LyricWindow(string.Empty, status, string.Empty);
            bool shouldBroadcast;
            lock (_loopLock)
            {
                shouldBroadcast = ReferenceEquals(_ytmClient, created) && (forceShow || !_hasTrackWindow);
                if (shouldBroadcast)
                {
                    if (forceShow)
                        _hasTrackWindow = false;

                    _lastWindow = statusWindow;
                }
            }

            if (shouldBroadcast)
            {
                UpdateAllSessions(statusWindow);
            }
        };
        return created;
    }

    private async Task EnsurePortAsync(string? userAgent, int desiredPort, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        int port = PluginSettingsHelper.NormalizePort(desiredPort);

        bool acquired = false;
        try
        {
            await _serviceLock.WaitAsync(ct);
            acquired = true;

            if (Volatile.Read(ref _disposed) != 0) return;

            YtmDesktopClient? oldClient = null;
            LyricWindow? connectingWindow = null;
            bool needsStart = false;

            lock (_loopLock)
            {
                if (_loopTask == null || _loopTask.IsCompleted)
                {
                    _activePort = port;
                    needsStart = true;
                }
                else if (_activePort != port || _ytmClient == null)
                {
                    oldClient = _ytmClient;
                    _activePort = port;
                    _hasTrackWindow = false;
                    connectingWindow = new LyricWindow(string.Empty, $"Connecting to YTMDesktop (port {port})...", string.Empty);
                    _lastWindow = connectingWindow;
                    _ytmClient = CreateYtmClient(port);
                    _ytmClient.Start();
                }
            }

            if (needsStart)
            {
                StartServices(userAgent, port);
            }
            else if (connectingWindow != null)
            {
                _logger.Information("Switched YTMDesktop Companion API port to 127.0.0.1:{Port}.", port);

                LyricWindow? windowToPush;
                lock (_loopLock)
                {
                    windowToPush = _lastWindow == connectingWindow ? connectingWindow : null;
                }

                if (windowToPush != null)
                {
                    UpdateAllSessions(windowToPush);
                }

                if (oldClient != null)
                {
                    await oldClient.DisposeAsync();
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Shutting down
        }
        finally
        {
            if (acquired)
            {
                try { _serviceLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void StartServices(string? userAgent, int port)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        lock (_loopLock)
        {
            if (_loopTask != null && !_loopTask.IsCompleted)
                return;

            _activePort = PluginSettingsHelper.NormalizePort(port);

            _lyricsEngine?.Dispose();
            _lyricsEngine = new LyricsEngine(
                userAgent,
                msg => _logger.Information("{Message}", msg),
                (ex, msg) => _logger.Warning(ex, "{Message}", msg));

            _ytmClient?.Dispose();
            _ytmClient = CreateYtmClient(_activePort);
            _ytmClient.Start();

            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var ct = _loopCts.Token;
            _loopTask = Task.Run(() => SyncLoopAsync(ct));
        }
    }

    private async Task StopServicesAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        YtmDesktopClient? client;
        LyricsEngine? engine;

        lock (_loopLock)
        {
            cts = _loopCts;
            task = _loopTask;
            client = _ytmClient;
            engine = _lyricsEngine;
            _loopCts = null;
            _loopTask = null;
            _ytmClient = null;
            _lyricsEngine = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (task != null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignored */ }
        }

        if (client != null)
            await client.DisposeAsync();

        engine?.Dispose();
        cts?.Dispose();
    }

    private void RefreshActiveSessionsNow()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        double runtimeOffset = RuntimeOffsetSeconds;
        YtmDesktopClient? client;
        LyricsEngine? engine;
        LyricWindow fallbackWindow;
        bool hasTrackWindow;

        lock (_loopLock)
        {
            client = _ytmClient;
            engine = _lyricsEngine;
            fallbackWindow = _lastWindow;
            hasTrackWindow = _hasTrackWindow;
        }

        List<LyricsTileSession> sessions;
        lock (_sessionsLock)
        {
            sessions = [.. _activeTileSessions];
        }

        var state = client?.GetCurrentState();
        if (client == null || engine == null || state == null || string.IsNullOrWhiteSpace(state.Title))
        {
            foreach (var session in sessions)
            {
                double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
                session.UpdateWindow(fallbackWindow, totalOffset);
            }

            if (hasTrackWindow)
                EnqueuePublishLyrics(fallbackWindow);
            else
                EnqueueOffsetPublish();

            return;
        }

        var baseWindow = engine.GetWindowAt(Math.Max(0, state.ProgressSeconds + runtimeOffset));
        lock (_loopLock)
        {
            if (!ReferenceEquals(_ytmClient, client) || !ReferenceEquals(_lyricsEngine, engine))
                return;

            _hasTrackWindow = true;
            _lastWindow = baseWindow;
        }

        EnqueuePublishLyrics(baseWindow);

        foreach (var session in sessions)
        {
            double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
            var window = Math.Abs(session.OffsetSeconds) < 0.001
                ? baseWindow
                : engine.GetWindowAt(Math.Max(0, state.ProgressSeconds + totalOffset));
            session.UpdateWindow(window, totalOffset);
        }
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    YtmDesktopClient? client;
                    LyricsEngine? engine;
                    lock (_loopLock)
                    {
                        client = _ytmClient;
                        engine = _lyricsEngine;
                    }

                    if (client == null || engine == null)
                        continue;

                    var state = client.GetCurrentState();
                    if (state == null || string.IsNullOrWhiteSpace(state.Title))
                        continue;

                    await engine.LoadTrackAsync(state.Title, state.Artist, state.DurationSeconds, state.Album, ct);

                    // Re-read playback position after awaiting LRCLIB so timing is current
                    var freshState = client.GetCurrentState();
                    if (freshState == null ||
                        !string.Equals(freshState.Title, state.Title, StringComparison.Ordinal) ||
                        !string.Equals(freshState.Artist, state.Artist, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    double runtimeOffset = RuntimeOffsetSeconds;
                    var baseWindow = engine.GetWindowAt(Math.Max(0, freshState.ProgressSeconds + runtimeOffset));
                    bool windowChanged;
                    lock (_loopLock)
                    {
                        if (ct.IsCancellationRequested)
                            break;

                        if (!ReferenceEquals(_ytmClient, client) || !ReferenceEquals(_lyricsEngine, engine))
                            continue;

                        windowChanged = !_hasTrackWindow || baseWindow != _lastWindow;
                        if (windowChanged)
                        {
                            _hasTrackWindow = true;
                            _lastWindow = baseWindow;
                        }
                    }

                    if (windowChanged)
                    {
                        _logger.Information("Lyrics => [{Prev}] | [{Curr}] | [{Next}]",
                            baseWindow.Previous, baseWindow.Current, baseWindow.Next);
                        EnqueuePublishLyrics(baseWindow);
                    }

                    List<LyricsTileSession> sessions;
                    lock (_sessionsLock)
                    {
                        sessions = [.. _activeTileSessions];
                    }

                    foreach (var session in sessions)
                    {
                        double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
                        var window = Math.Abs(session.OffsetSeconds) < 0.001
                            ? baseWindow
                            : engine.GetWindowAt(Math.Max(0, freshState.ProgressSeconds + totalOffset));
                        session.UpdateWindow(window, totalOffset);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Error in lyrics sync loop.");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    private void UpdateAllSessions(LyricWindow window)
    {
        double runtimeOffset = RuntimeOffsetSeconds;
        List<LyricsTileSession> sessions;
        lock (_sessionsLock)
        {
            sessions = [.. _activeTileSessions];
        }

        foreach (var session in sessions)
        {
            double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
            session.UpdateWindow(window, totalOffset);
        }
    }

    private void EnqueuePublishLyrics(LyricWindow window)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool startWorker = false;
        lock (_publishStateLock)
        {
            _pendingPublishWindow = window;
            if (!_publishRunning)
            {
                _publishRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(DrainPublishQueueAsync);
        }
    }

    private void EnqueueOffsetPublish()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool startWorker = false;
        lock (_publishStateLock)
        {
            _pendingOffsetPublish = true;
            if (!_publishRunning)
            {
                _publishRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(DrainPublishQueueAsync);
        }
    }

    private async Task DrainPublishQueueAsync()
    {
        while (true)
        {
            LyricWindow? next;
            bool publishOffsetOnly;
            lock (_publishStateLock)
            {
                next = _pendingPublishWindow;
                publishOffsetOnly = _pendingOffsetPublish;
                _pendingPublishWindow = null;
                _pendingOffsetPublish = false;
                if ((next == null && !publishOffsetOnly) || Volatile.Read(ref _disposed) != 0)
                {
                    _publishRunning = false;
                    return;
                }
            }

            CancellationToken ct;
            bool active;
            lock (_loopLock)
            {
                active = _loopCts != null && !_loopCts.IsCancellationRequested;
                ct = _loopCts?.Token ?? CancellationToken.None;
            }

            if (!active)
            {
                lock (_publishStateLock)
                {
                    _pendingPublishWindow = null;
                    _pendingOffsetPublish = false;
                    _publishRunning = false;
                    return;
                }
            }

            if (next != null)
            {
                await PublishLyricsAsync(next, ct);
            }
            else if (publishOffsetOnly)
            {
                var context = _context;
                if (context != null && Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
                {
                    await SetOutputVariableIfChangedAsync(
                        context.Variables,
                        "ytm_lyric_offset",
                        FormatOffset(RuntimeOffsetSeconds),
                        ct);
                }
            }
        }
    }

    private async Task PublishLyricsAsync(LyricWindow window, CancellationToken ct)
    {
        var context = _context;
        if (context == null || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_prev", window.Previous, ct);
        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_current", window.Current, ct);
        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_next", window.Next, ct);
        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_offset", FormatOffset(RuntimeOffsetSeconds), ct);
    }

    private static string FormatOffset(double seconds)
    {
        double clamped = PluginSettingsHelper.NormalizeOffsetSeconds(seconds);
        if (Math.Abs(clamped) < 0.005)
            clamped = 0.0;
        return $"{clamped:+0.00;-0.00;0.00}s";
    }

    private async Task SetOutputVariableIfChangedAsync(IVariableApi variables, string name, string value, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await _hostCallLock.WaitAsync(ct);
            acquired = true;

            bool shouldReset;
            lock (_publishStateLock)
            {
                shouldReset = _pendingResetVars;
                _pendingResetVars = false;
            }

            if (shouldReset)
            {
                _outputVarIds.Clear();
                _lastPublishedValues.Clear();
            }

            if (_lastPublishedValues.TryGetValue(name, out var prev) && prev == value)
                return;

            long last = Interlocked.Read(ref _lastHostCallTick);
            if (last > 0)
            {
                long elapsed = Environment.TickCount64 - last;
                if (elapsed < 400)
                    await Task.Delay((int)(400 - elapsed), ct);
            }

            if (!_outputVarIds.TryGetValue(name, out var id))
            {
                var created = await variables.CreateAsync(name, VariableType.Text, value, null, null!);
                id = created.Id;
                _outputVarIds[name] = id;
            }
            else
            {
                await variables.SetValueAsync(id, value);
            }

            _lastPublishedValues[name] = value;
            Interlocked.Exchange(ref _lastHostCallTick, Environment.TickCount64);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (ObjectDisposedException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - _lastVarWarnTick >= VarWarningIntervalMs)
            {
                _lastVarWarnTick = now;
                _logger.Warning(ex, "Failed to publish variable {VariableName}.", name);
            }
        }
        finally
        {
            if (acquired)
            {
                try { _hostCallLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }
}