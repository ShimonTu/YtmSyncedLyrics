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
    private const int TrackSwitchDebounceMs = 350;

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
    private readonly TrackLoadCoordinator _coordinator;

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
        _coordinator = new TrackLoadCoordinator(
            debounceMs: TrackSwitchDebounceMs,
            onShowLoading: ShowLoadingWindow,
            onTrackReady: RefreshActiveSessionsNow,
            onUnexpectedError: ex => _logger.Warning(ex, "Unexpected error while loading lyrics."));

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

        _coordinator.Dispose();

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
                    {
                        _hasTrackWindow = false;
                        _coordinator.CancelAndReset();
                    }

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
                _coordinator.CancelAndReset();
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

            _coordinator.CancelAndReset();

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

        await _coordinator.StopAsync();

        if (task != null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignored */ }
        }

        if (client != null)
            await client.DisposeAsync();

        engine?.Dispose();
        cts?.Dispose();
    }

    private void ShowLoadingWindow()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var loadingWindow = new LyricWindow(string.Empty, "Loading lyrics...", string.Empty);
        lock (_loopLock)
        {
            _hasTrackWindow = true;
            _lastWindow = loadingWindow;
        }

        UpdateAllSessions(loadingWindow);
        EnqueuePublishLyrics(loadingWindow);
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
        if (client == null ||
            engine == null ||
            state == null ||
            string.IsNullOrWhiteSpace(state.Title) ||
            !_coordinator.IsTrackReady(state, engine))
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
        bool windowChanged;
        lock (_loopLock)
        {
            if (!ReferenceEquals(_ytmClient, client) || !ReferenceEquals(_lyricsEngine, engine))
                return;

            windowChanged = !_hasTrackWindow || baseWindow != _lastWindow;
            _hasTrackWindow = true;
            _lastWindow = baseWindow;
        }

        if (windowChanged)
        {
            _logger.Information("Lyrics => [{Prev}] | [{Curr}] | [{Next}]",
                baseWindow.Previous, baseWindow.Current, baseWindow.Next);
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

                    // Non-blocking: schedules debounced/cancellable LRCLIB load on background task if needed
                    _coordinator.ObserveState(state, engine, ct);

                    if (!_coordinator.IsTrackReady(state, engine))
                        continue;

                    double runtimeOffset = RuntimeOffsetSeconds;
                    var baseWindow = engine.GetWindowAt(Math.Max(0, state.ProgressSeconds + runtimeOffset));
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
                            : engine.GetWindowAt(Math.Max(0, state.ProgressSeconds + totalOffset));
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

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_current", window.Current, ct);
        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_prev", window.Previous, ct);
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

    private sealed class TrackLoadCoordinator(
        int debounceMs,
        Action onShowLoading,
        Action onTrackReady,
        Action<Exception> onUnexpectedError) : IDisposable
    {
        private const long UnexpectedErrorCooldownMs = 15_000;

        private readonly object _lock = new();
        private readonly SemaphoreSlim _engineLoadLock = new(1, 1);

        private CancellationTokenSource? _activeCts;
        private Task? _activeTask;
        private LyricsEngine? _activeEngine;
        private string _activeTrackId = string.Empty;
        private double? _activeDuration;
        private bool _hadAlbum;
        private bool _hadDuration;
        private long _generation;
        private long _loadedGeneration = -1;
        private bool _isLoading;
        private bool _lastAttemptWasRateLimited;
        private long _nextFallbackRetryTick;
        private int _inFlightCount;
        private bool _disposed;

        public void ObserveState(YtmPlaybackState state, LyricsEngine engine, CancellationToken shutdownCt)
        {
            string trackId = BuildTrackIdentity(state);
            if (trackId.Length == 0)
                return;

            double? duration = state.DurationSeconds is > 1.0 && double.IsFinite(state.DurationSeconds.Value)
                ? state.DurationSeconds
                : null;
            bool hasAlbum = !string.IsNullOrWhiteSpace(state.Album);
            bool hasDuration = duration.HasValue;

            // Inspect engine state outside _lock to keep lock ordering flat
            bool isCached = engine.IsTrackCached(state.Title, state.Artist, duration, state.Album);
            bool isRateLimited = engine.IsRateLimited(out _);

            bool shouldStartLoad = false;
            bool isNewTrack = false;
            bool skipDebounce = false;
            long generation = 0;
            double? effectiveDuration = duration;
            CancellationTokenSource? oldCts = null;
            CancellationTokenSource? newCts = null;

            lock (_lock)
            {
                if (_disposed)
                    return;

                bool sameEngine = ReferenceEquals(_activeEngine, engine);
                bool sameTrack = sameEngine &&
                                 string.Equals(_activeTrackId, trackId, StringComparison.Ordinal) &&
                                 AreDurationsCompatible(_activeDuration, duration);

                if (!sameTrack)
                {
                    isNewTrack = true;
                    shouldStartLoad = true;
                    skipDebounce = isCached || isRateLimited;
                    oldCts = _activeCts;
                    _activeCts = newCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                    _activeEngine = engine;
                    _activeTrackId = trackId;
                    _activeDuration = duration;
                    _hadAlbum = hasAlbum;
                    _hadDuration = hasDuration;
                    _generation++;
                    generation = _generation;
                    _loadedGeneration = -1;
                    _isLoading = true;
                    _lastAttemptWasRateLimited = false;
                    _nextFallbackRetryTick = 0;
                    _inFlightCount++;
                }
                else
                {
                    bool metadataEnriched = (!_hadAlbum && hasAlbum) || (!_hadDuration && hasDuration);
                    bool metadataRegressed = (_hadDuration && !hasDuration) || (_hadAlbum && !hasAlbum);
                    _hadAlbum |= hasAlbum;
                    _hadDuration |= hasDuration;
                    _activeDuration ??= duration;
                    effectiveDuration = duration ?? _activeDuration;

                    bool ready = _loadedGeneration == _generation;
                    bool cooldownCleared = _lastAttemptWasRateLimited && !isRateLimited;
                    bool errorRetryDue = Environment.TickCount64 >= _nextFallbackRetryTick;

                    bool shouldRetry = !_isLoading && ready && !isCached && !metadataRegressed && errorRetryDue &&
                                       (metadataEnriched || cooldownCleared || (!_lastAttemptWasRateLimited && !isRateLimited));

                    if (shouldRetry)
                    {
                        shouldStartLoad = true;
                        skipDebounce = isCached || isRateLimited || metadataEnriched;
                        oldCts = _activeCts;
                        _activeCts = newCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                        _generation++;
                        generation = _generation;
                        _isLoading = true;
                        _lastAttemptWasRateLimited = false;
                        _nextFallbackRetryTick = 0;
                        _inFlightCount++;
                    }
                }
            }

            if (!shouldStartLoad || newCts == null)
                return;

            CancelQuietly(oldCts);

            if (isNewTrack && !isCached && !isRateLimited)
                onShowLoading();

            int delayMs = skipDebounce ? 0 : Math.Max(0, debounceMs);
            var snapshot = new YtmPlaybackState(
                state.VideoId,
                state.Title,
                state.Artist,
                state.ProgressSeconds,
                state.IsPlaying,
                effectiveDuration,
                state.Album);

            CancellationTokenSource ctsForTask = newCts;
            Task loadTask;
            try
            {
                loadTask = Task.Run(
                    () => RunLoadAsync(engine, snapshot, generation, delayMs, ctsForTask.Token),
                    shutdownCt);
            }
            catch (ObjectDisposedException)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_activeCts, ctsForTask))
                        _activeCts = null;
                    if (_generation == generation)
                        _isLoading = false;
                }

                CancelQuietly(ctsForTask);
                ctsForTask.Dispose();
                ReleaseInFlight();
                return;
            }

            _ = loadTask.ContinueWith(
                _ =>
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_activeCts, ctsForTask))
                            _activeCts = null;
                        if (_generation == generation)
                            _isLoading = false;
                    }

                    ctsForTask.Dispose();
                    ReleaseInFlight();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            lock (_lock)
            {
                if (_generation == generation && !_disposed)
                    _activeTask = loadTask;
            }
        }

        public bool IsTrackReady(YtmPlaybackState state, LyricsEngine engine)
        {
            string trackId = BuildTrackIdentity(state);
            double? duration = state.DurationSeconds is > 1.0 && double.IsFinite(state.DurationSeconds.Value)
                ? state.DurationSeconds
                : null;

            lock (_lock)
            {
                return ReferenceEquals(_activeEngine, engine) &&
                       _loadedGeneration == _generation &&
                       string.Equals(_activeTrackId, trackId, StringComparison.Ordinal) &&
                       AreDurationsCompatible(_activeDuration, duration);
            }
        }

        public void CancelAndReset()
        {
            CancellationTokenSource? cts;
            lock (_lock)
            {
                cts = _activeCts;
                _activeCts = null;
                _activeEngine = null;
                _activeTrackId = string.Empty;
                _activeDuration = null;
                _hadAlbum = false;
                _hadDuration = false;
                _generation++;
                _loadedGeneration = -1;
                _isLoading = false;
                _lastAttemptWasRateLimited = false;
                _nextFallbackRetryTick = 0;
            }

            CancelQuietly(cts);
        }

        public async Task StopAsync()
        {
            Task? task;
            lock (_lock)
            {
                task = _activeTask;
                _activeTask = null;
            }

            CancelAndReset();

            if (task != null)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignored */ }
            }
        }

        public void Dispose()
        {
            CancellationTokenSource? cts;
            bool shouldDisposeLock;
            lock (_lock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                cts = _activeCts;
                _activeCts = null;
                _activeTask = null;
                _activeEngine = null;
                _activeTrackId = string.Empty;
                _activeDuration = null;
                _hadAlbum = false;
                _hadDuration = false;
                _generation++;
                _loadedGeneration = -1;
                _isLoading = false;
                _lastAttemptWasRateLimited = false;
                _nextFallbackRetryTick = 0;
                shouldDisposeLock = _inFlightCount == 0;
            }

            CancelQuietly(cts);

            if (shouldDisposeLock)
                _engineLoadLock.Dispose();
        }

        private void ReleaseInFlight()
        {
            bool shouldDisposeLock;
            lock (_lock)
            {
                _inFlightCount--;
                shouldDisposeLock = _disposed && _inFlightCount == 0;
            }

            if (shouldDisposeLock)
                _engineLoadLock.Dispose();
        }

        private async Task RunLoadAsync(
            LyricsEngine engine,
            YtmPlaybackState state,
            long generation,
            int delayMs,
            CancellationToken ct)
        {
            bool acquired = false;
            bool becameReady = false;

            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct);

                await _engineLoadLock.WaitAsync(ct);
                acquired = true;

                lock (_lock)
                {
                    if (_generation != generation)
                        return;
                }

                await engine.LoadTrackAsync(state.Title, state.Artist, state.DurationSeconds, state.Album, ct);

                bool rateLimitedAfter = engine.IsRateLimited(out _);
                lock (_lock)
                {
                    if (_generation == generation)
                    {
                        _loadedGeneration = generation;
                        _isLoading = false;
                        _lastAttemptWasRateLimited = rateLimitedAfter;
                        becameReady = true;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Superseded by track change, port switch, or shutdown
            }
            catch (Exception ex)
            {
                onUnexpectedError(ex);
                lock (_lock)
                {
                    if (_generation == generation)
                    {
                        _isLoading = false;
                        _nextFallbackRetryTick = Environment.TickCount64 + UnexpectedErrorCooldownMs;
                    }
                }
            }
            finally
            {
                if (acquired)
                    _engineLoadLock.Release();

                lock (_lock)
                {
                    if (_generation == generation)
                        _isLoading = false;
                }
            }

            if (becameReady)
                onTrackReady();
        }

        private static string BuildTrackIdentity(YtmPlaybackState state)
        {
            string normTitle = LyricMatcher.Normalize(state.Title);
            if (normTitle.Length == 0)
                return string.Empty;

            string normArtist = LyricMatcher.Normalize(state.Artist);
            string videoId = (state.VideoId ?? string.Empty).Trim();
            return $"{videoId}|{normArtist}|{normTitle}";
        }

        private static bool AreDurationsCompatible(double? a, double? b)
            => !a.HasValue || !b.HasValue || Math.Abs(a.Value - b.Value) <= LyricsEngine.DurationCacheToleranceSeconds;

        private static void CancelQuietly(CancellationTokenSource? cts)
        {
            if (cts == null)
                return;

            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            // Disposal happens in loadTask.ContinueWith after RunLoadAsync has unwound
        }
    }
}