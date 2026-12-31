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
    private readonly IHttpClientFactory? _httpClientFactory;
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
    private readonly TrackOffsetStore _offsetStore;

    private IIntegrationContext? _context;
    private YtmDesktopClient? _ytmClient;
    private LyricsEngine? _lyricsEngine;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private Task? _publishTask;
    private LyricWindow _lastWindow = new(string.Empty, "Connecting to YTMDesktop...", string.Empty);
    private LyricWindow? _pendingPublishWindow;
    private bool _pendingOffsetPublish;
    private bool _publishRunning;
    private bool _pendingResetVars;
    private int _activePort = PluginSettingsHelper.DefaultPort;
    private double _runtimeOffsetSeconds;
    private string _currentOffsetTrackKey = string.Empty;
    private long _lastHostCallTick;
    private long _lastVarWarnTick;
    private bool _hasTrackWindow;
    private bool? _lastObservedIsPlaying;
    private int _disposed;

    public PluginIntegration(ILogger logger, IHttpClientFactory? httpClientFactory = null)
    {
        _logger = logger.ForContext<PluginIntegration>();
        _httpClientFactory = httpClientFactory;
        _offsetStore = new TrackOffsetStore(
            logWarn: (ex, msg) =>
            {
                if (ex != null)
                    _logger.Warning(ex, "{Message}", msg);
                else
                    _logger.Warning("{Message}", msg);
            });
        _coordinator = new TrackLoadCoordinator(
            debounceMs: TrackSwitchDebounceMs,
            onShowLoading: ShowLoadingWindow,
            onTrackReady: RefreshActiveSessionsNow,
            onUnexpectedError: ex => _logger.Warning(ex, "Unexpected error while loading lyrics."));

        Actions =
        [
            new OffsetActionDefinition(
                id: "ytm-offset-decrease",
                name: Strings.Actions.OffsetDecrease.Name(),
                description: Strings.Actions.OffsetDecrease.Description(),
                execute: () => AdjustRuntimeOffset(-OffsetStepSeconds)),
            new OffsetActionDefinition(
                id: "ytm-offset-increase",
                name: Strings.Actions.OffsetIncrease.Name(),
                description: Strings.Actions.OffsetIncrease.Description(),
                execute: () => AdjustRuntimeOffset(OffsetStepSeconds)),
            new OffsetActionDefinition(
                id: "ytm-offset-reset",
                name: Strings.Actions.OffsetReset.Name(),
                description: Strings.Actions.OffsetReset.Description(),
                execute: ResetRuntimeOffset),
            new OffsetActionDefinition(
                id: "ytm-lyrics-next-match",
                name: Strings.Actions.NextMatch.Name(),
                description: Strings.Actions.NextMatch.Description(),
                execute: () => SelectNextLyricMatch()),
            new OffsetActionDefinition(
                id: "ytm-lyrics-scroll-up",
                name: Strings.Actions.ScrollUp.Name(),
                description: Strings.Actions.ScrollUp.Description(),
                execute: () => ScrollPlainLyrics(-1)),
            new OffsetActionDefinition(
                id: "ytm-lyrics-scroll-down",
                name: Strings.Actions.ScrollDown.Name(),
                description: Strings.Actions.ScrollDown.Description(),
                execute: () => ScrollPlainLyrics(1))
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
        string trackKey;
        lock (_offsetLock)
        {
            updated = PluginSettingsHelper.NormalizeOffsetSeconds(_runtimeOffsetSeconds + deltaSeconds);
            _runtimeOffsetSeconds = updated;
            trackKey = _currentOffsetTrackKey;
        }

        if (trackKey.Length > 0)
            _offsetStore.SetOffsetByKey(trackKey, updated);

        _logger.Information("Adjusted lyrics sync offset to {Offset}.", PluginSettingsHelper.FormatOffset(updated));
        RefreshActiveSessionsNow();
    }

    public void ResetRuntimeOffset()
    {
        string trackKey;
        lock (_offsetLock)
        {
            _runtimeOffsetSeconds = 0.0;
            trackKey = _currentOffsetTrackKey;
        }

        if (trackKey.Length > 0)
            _offsetStore.RemoveOffsetByKey(trackKey);

        LyricsEngine? engine;
        lock (_loopLock)
        {
            engine = _lyricsEngine;
        }
        engine?.ResetPlainLineBias();

        _logger.Information("Reset lyrics sync offset to 0.00s.");
        RefreshActiveSessionsNow();
    }

    public bool SelectNextLyricMatch()
    {
        LyricsEngine? engine;
        lock (_loopLock)
        {
            engine = _lyricsEngine;
        }

        if (engine == null || !engine.SelectNextCandidate())
            return false;

        var (idx, count, active) = engine.GetActiveMatchInfo();
        if (active != null)
        {
            _logger.Information(
                "Switched lyric match to {MatchIndex}/{MatchCount}: '{Title}' by '{Artist}' (album='{Album}').",
                idx + 1,
                count,
                active.Title,
                active.Artist,
                active.Album);
        }

        RefreshActiveSessionsNow();
        return true;
    }

    public bool ScrollPlainLyrics(int delta)
    {
        LyricsEngine? engine;
        lock (_loopLock)
        {
            engine = _lyricsEngine;
        }

        if (engine == null || !engine.ScrollPlainLyrics(delta))
            return false;

        RefreshActiveSessionsNow();
        return true;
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
        LyricWindow currentWindow;
        lock (_loopLock)
        {
            port = _activePort;
            currentWindow = _lastWindow;
        }

        string? localLyricsDir = LocalLrcProvider.EnsureDirectoryExists(
            logWarn: (ex, msg) =>
            {
                if (ex != null)
                    _logger.Warning(ex, "{Message}", msg);
                else
                    _logger.Warning("{Message}", msg);
            });

        StartServices(context.Http.UserAgent, port);
        EnqueuePublishLyrics(currentWindow);
        _logger.Information("YTM Synced Lyrics initialized (direct YTMDesktop Companion API on 127.0.0.1:{Port}).", port);
        if (localLyricsDir != null)
            _logger.Information("Local .lrc override folder: {LocalLyricsDirectory}", localLyricsDir);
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

        Task? publishTask;
        lock (_publishStateLock)
        {
            _pendingPublishWindow = null;
            _pendingOffsetPublish = false;
            publishTask = _publishTask;
            _publishTask = null;
        }

        _coordinator.Dispose();

        CancellationTokenSource? cts;
        Task? loopTask;
        YtmDesktopClient? client;
        LyricsEngine? engine;

        lock (_loopLock)
        {
            cts = _loopCts;
            loopTask = _loopTask;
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

        client?.Dispose();
        engine?.Dispose();

        var pendingTasks = new List<Task>(2);
        if (loopTask != null && !loopTask.IsCompleted)
            pendingTasks.Add(loopTask);
        if (publishTask != null && !publishTask.IsCompleted)
            pendingTasks.Add(publishTask);

        if (pendingTasks.Count == 0)
        {
            cts?.Dispose();
            _hostCallLock.Dispose();
            _serviceLock.Dispose();
        }
        else
        {
            _ = Task.WhenAll(pendingTasks).ContinueWith(
                _ =>
                {
                    cts?.Dispose();
                    _hostCallLock.Dispose();
                    _serviceLock.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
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
            },
            httpClient: _httpClientFactory?.CreateClient(PluginSettingsHelper.YtmDesktopHttpClientName));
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
                EnqueuePublishLyrics(statusWindow);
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
                (ex, msg) => _logger.Warning(ex, "{Message}", msg),
                httpClient: _httpClientFactory?.CreateClient(PluginSettingsHelper.LrclibHttpClientName));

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

        Task? publishTask;
        lock (_publishStateLock)
        {
            _pendingPublishWindow = null;
            _pendingOffsetPublish = false;
            publishTask = _publishTask;
            _publishTask = null;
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

        if (publishTask != null)
        {
            try { await publishTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignored */ }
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

        bool anyShowsPlain = AnySessionShowsPlain(sessions);
        var baseWindow = engine.GetWindowAt(
            Math.Max(0, state.ProgressSeconds + runtimeOffset),
            autoScrollPlain: true,
            showPlainLyrics: anyShowsPlain);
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

        var (matchIdx, matchCount, _) = engine.GetActiveMatchInfo();
        foreach (var session in sessions)
        {
            double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
            double effectiveTime = Math.Max(0, state.ProgressSeconds + totalOffset);
            var (isPlain, plainCurrent, plainTotal, isAutoScroll, isUnverified) = session.ShowPlainLyrics
                ? engine.GetPlainLyricsState(effectiveTime, session.AutoScrollPlainLyrics)
                : (false, 0, 0, false, false);

            string? badgeSuffix = BuildBadgeSuffix(
                isPlain,
                plainCurrent,
                plainTotal,
                isAutoScroll,
                isUnverified,
                matchIdx,
                session.ShowPlainLyrics || !string.Equals(engine.ActiveStatusKey, "plain", StringComparison.Ordinal) ? matchCount : 0);
            var window = engine.GetWindowAt(effectiveTime, session.AutoScrollPlainLyrics, session.ShowPlainLyrics);
            session.UpdateWindow(window, isPlain ? null : totalOffset, badgeSuffix);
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
                    if (state == null)
                        continue;

                    if (string.IsNullOrWhiteSpace(state.Title))
                    {
                        bool clearedTrack = false;
                        var idleWindow = new LyricWindow(string.Empty, string.Empty, string.Empty);
                        lock (_loopLock)
                        {
                            if (_hasTrackWindow && ReferenceEquals(_ytmClient, client))
                            {
                                _hasTrackWindow = false;
                                _lastWindow = idleWindow;
                                clearedTrack = true;
                            }
                        }

                        if (clearedTrack)
                        {
                            _coordinator.CancelAndReset();
                            UpdateAllSessions(idleWindow);
                            EnqueuePublishLyrics(idleWindow);
                        }

                        continue;
                    }

                    // Restore saved per-track offset when playback transitions to a different track
                    ApplySavedOffsetForTrack(state);

                    if (_lastObservedIsPlaying != state.IsPlaying)
                    {
                        _lastObservedIsPlaying = state.IsPlaying;
                        EnqueueOffsetPublish();
                    }

                    // Non-blocking: schedules debounced/cancellable LRCLIB load on background task if needed
                    _coordinator.ObserveState(state, engine, ct);

                    if (!_coordinator.IsTrackReady(state, engine))
                        continue;

                    List<LyricsTileSession> sessions;
                    lock (_sessionsLock)
                    {
                        sessions = [.. _activeTileSessions];
                    }

                    bool anyShowsPlain = AnySessionShowsPlain(sessions);
                    double runtimeOffset = RuntimeOffsetSeconds;
                    var baseWindow = engine.GetWindowAt(
                        Math.Max(0, state.ProgressSeconds + runtimeOffset),
                        autoScrollPlain: true,
                        showPlainLyrics: anyShowsPlain);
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

                    var (matchIdx, matchCount, _) = engine.GetActiveMatchInfo();
                    foreach (var session in sessions)
                    {
                        double totalOffset = PluginSettingsHelper.NormalizeOffsetSeconds(session.OffsetSeconds + runtimeOffset);
                        double effectiveTime = Math.Max(0, state.ProgressSeconds + totalOffset);
                        var (isPlain, plainCurrent, plainTotal, isAutoScroll, isUnverified) = session.ShowPlainLyrics
                            ? engine.GetPlainLyricsState(effectiveTime, session.AutoScrollPlainLyrics)
                            : (false, 0, 0, false, false);

                        string? badgeSuffix = BuildBadgeSuffix(
                            isPlain,
                            plainCurrent,
                            plainTotal,
                            isAutoScroll,
                            isUnverified,
                            matchIdx,
                            session.ShowPlainLyrics || !string.Equals(engine.ActiveStatusKey, "plain", StringComparison.Ordinal) ? matchCount : 0);
                        var window = engine.GetWindowAt(effectiveTime, session.AutoScrollPlainLyrics, session.ShowPlainLyrics);
                        session.UpdateWindow(window, isPlain ? null : totalOffset, badgeSuffix);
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

    private static bool AnySessionShowsPlain(List<LyricsTileSession> sessions)
    {
        foreach (var session in sessions)
        {
            if (!session.IsSample && session.ShowPlainLyrics)
                return true;
        }

        return false;
    }

    private static string? BuildBadgeSuffix(
        bool isPlain,
        int plainCurrent,
        int plainTotal,
        bool isAutoScroll,
        bool isUnverified,
        int matchIdx,
        int matchCount)
    {
        if (isPlain)
        {
            string prefix = isUnverified ? "Plain?" : "Plain";
            string tilde = isAutoScroll ? "~" : string.Empty;
            string linePart = $"{prefix} {tilde}{plainCurrent}/{plainTotal}";
            return matchCount > 1 ? $"{linePart} · {matchIdx + 1}/{matchCount}" : linePart;
        }

        return matchCount > 1 ? $"{matchIdx + 1}/{matchCount}" : null;
    }

    private void ApplySavedOffsetForTrack(YtmPlaybackState state)
    {
        string nextKey = TrackOffsetStore.BuildTrackKey(state.Title, state.Artist);
        if (nextKey.Length == 0)
            return;

        bool changed = false;
        double appliedOffset = 0.0;
        lock (_offsetLock)
        {
            if (string.Equals(_currentOffsetTrackKey, nextKey, StringComparison.Ordinal))
                return;

            bool hadPreviousTrack = _currentOffsetTrackKey.Length > 0;
            _currentOffsetTrackKey = nextKey;

            if (_offsetStore.TryGetOffsetByKey(nextKey, out double savedOffset))
            {
                if (Math.Abs(_runtimeOffsetSeconds - savedOffset) >= 0.005)
                {
                    _runtimeOffsetSeconds = savedOffset;
                    appliedOffset = savedOffset;
                    changed = true;
                }
            }
            else if (hadPreviousTrack && Math.Abs(_runtimeOffsetSeconds) >= 0.005)
            {
                _runtimeOffsetSeconds = 0.0;
                appliedOffset = 0.0;
                changed = true;
            }
        }

        if (changed)
        {
            _logger.Information("Applied saved offset {Offset} for '{Title}'.", PluginSettingsHelper.FormatOffset(appliedOffset), state.Title);
            EnqueueOffsetPublish();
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

        lock (_publishStateLock)
        {
            _pendingPublishWindow = window;
            if (!_publishRunning)
            {
                _publishRunning = true;
                _publishTask = Task.Run(DrainPublishQueueAsync);
            }
        }
    }

    private void EnqueueOffsetPublish()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_publishStateLock)
        {
            _pendingOffsetPublish = true;
            if (!_publishRunning)
            {
                _publishRunning = true;
                _publishTask = Task.Run(DrainPublishQueueAsync);
            }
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
                await PublishAuxiliaryVariablesAsync(ct);
            }
        }
    }

    private async Task PublishLyricsAsync(LyricWindow window, CancellationToken ct)
    {
        var context = _context;
        if (context == null || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_current", window.Current, ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_prev", window.Previous, ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_next", window.Next, ct);
        if (HasNewerPendingWindow())
            return;

        await PublishAuxiliaryVariablesAsync(ct);
    }

    private async Task PublishAuxiliaryVariablesAsync(CancellationToken ct)
    {
        var context = _context;
        if (context == null || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_offset", PluginSettingsHelper.FormatOffset(RuntimeOffsetSeconds), ct);
        if (HasNewerPendingWindow())
            return;

        YtmDesktopClient? client;
        LyricsEngine? engine;
        bool hasTrackWindow;
        lock (_loopLock)
        {
            client = _ytmClient;
            engine = _lyricsEngine;
            hasTrackWindow = _hasTrackWindow;
        }

        var state = client?.GetCurrentState();
        string matchLabel = string.Empty;
        string statusKey = state == null ? "disconnected" : "idle";

        if (engine != null && state != null && !string.IsNullOrWhiteSpace(state.Title))
        {
            List<LyricsTileSession> activeSessions;
            lock (_sessionsLock)
            {
                activeSessions = [.. _activeTileSessions];
            }

            bool anyShowsPlain = AnySessionShowsPlain(activeSessions);
            string rawStatus = engine.ActiveStatusKey;
            bool plainSuppressed = string.Equals(rawStatus, "plain", StringComparison.Ordinal) && !anyShowsPlain;

            if (!plainSuppressed)
            {
                var (idx, count, _) = engine.GetActiveMatchInfo();
                if (count > 0)
                    matchLabel = $"{idx + 1}/{count}";
            }

            statusKey = !hasTrackWindow ? "loading" : plainSuppressed ? "not_found" : rawStatus;
        }

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_match", matchLabel, ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_track_title", state?.Title ?? string.Empty, ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_track_artist", state?.Artist ?? string.Empty, ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_is_playing", state?.IsPlaying == true ? "true" : "false", ct);
        if (HasNewerPendingWindow())
            return;

        await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyrics_status", statusKey, ct);
    }

    private bool HasNewerPendingWindow()
    {
        lock (_publishStateLock)
        {
            return _pendingPublishWindow != null;
        }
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

    internal sealed class TrackLoadCoordinator(
        int debounceMs,
        Action onShowLoading,
        Action onTrackReady,
        Action<Exception> onUnexpectedError,
        long unexpectedErrorCooldownMs = TrackLoadCoordinator.DefaultUnexpectedErrorCooldownMs) : IDisposable
    {
        private const long DefaultUnexpectedErrorCooldownMs = 15_000;

        private readonly long _unexpectedErrorCooldownMs = Math.Max(0, unexpectedErrorCooldownMs);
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
        private long _failedGeneration = -1;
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
                    _failedGeneration = -1;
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
                    bool failedAttempt = _failedGeneration == _generation;
                    bool cooldownCleared = _lastAttemptWasRateLimited && !isRateLimited;
                    bool errorRetryDue = Environment.TickCount64 >= _nextFallbackRetryTick;

                    bool shouldRetry = !_isLoading && errorRetryDue &&
                                       ((failedAttempt && !isRateLimited) ||
                                        (ready && !isCached && !metadataRegressed &&
                                         (metadataEnriched || cooldownCleared || (!_lastAttemptWasRateLimited && !isRateLimited))));

                    if (shouldRetry)
                    {
                        shouldStartLoad = true;
                        skipDebounce = isCached || isRateLimited || metadataEnriched || failedAttempt;
                        oldCts = _activeCts;
                        _activeCts = newCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                        _generation++;
                        generation = _generation;
                        _failedGeneration = -1;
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
                _failedGeneration = -1;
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
                _failedGeneration = -1;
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
                        _failedGeneration = -1;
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
                lock (_lock)
                {
                    if (_generation == generation)
                    {
                        _failedGeneration = generation;
                        _isLoading = false;
                        _nextFallbackRetryTick = Environment.TickCount64 + _unexpectedErrorCooldownMs;
                    }
                }

                onUnexpectedError(ex);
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