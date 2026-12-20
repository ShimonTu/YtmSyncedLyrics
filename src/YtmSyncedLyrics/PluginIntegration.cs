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
    private readonly ILogger _logger;
    private readonly object _sessionsLock = new();
    private readonly object _loopLock = new();
    private readonly List<LyricsTileSession> _activeTileSessions = [];
    private readonly SemaphoreSlim _outputVarLock = new(1, 1);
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
    private int _activePort = PluginSettingsHelper.DefaultPort;
    private long _lastHostCallTick;
    private bool _hasTrackWindow;
    private bool _disposed;

    public PluginIntegration(ILogger logger)
    {
        _logger = logger.ForContext<PluginIntegration>();
        Actions = [];
    }

    public IReadOnlyList<IActionDefinition> Actions { get; }

    public string ProviderName => "YTM Synced Lyrics";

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

    public Task InitializeAsync(IIntegrationContext context)
    {
        _context = context;
        _outputVarIds.Clear();
        _lastPublishedValues.Clear();

        StartServices(context.Http.UserAgent, _activePort);
        _logger.Information("YTM Synced Lyrics initialized (direct YTMDesktop Companion API on 127.0.0.1:{Port}).", _activePort);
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
            LyricsTileSession? tileSession = null;
            tileSession = new LyricsTileSession(
                request.Surface,
                _lastWindow,
                removed =>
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
                StartServices(_context?.Http.UserAgent, _activePort);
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
        if (_disposed) return;
        _disposed = true;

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
        _outputVarLock.Dispose();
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
        created.StatusChanged += status =>
        {
            bool isCurrent;
            lock (_loopLock)
            {
                isCurrent = ReferenceEquals(_ytmClient, created);
            }

            if (isCurrent && !_hasTrackWindow)
            {
                BroadcastToAllSessions(new LyricWindow(string.Empty, status, string.Empty));
            }
        };
        return created;
    }

    private async Task EnsurePortAsync(string? userAgent, int desiredPort, CancellationToken ct)
    {
        if (_disposed) return;
        int port = PluginSettingsHelper.NormalizePort(desiredPort);

        bool acquired = false;
        try
        {
            await _serviceLock.WaitAsync(ct);
            acquired = true;

            if (_disposed) return;

            YtmDesktopClient? oldClient = null;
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
                    _ytmClient = CreateYtmClient(port);
                    _ytmClient.Start();
                }
            }

            if (needsStart)
            {
                StartServices(userAgent, port);
            }
            else if (oldClient != null)
            {
                _logger.Information("Switched YTMDesktop Companion API port to 127.0.0.1:{Port}.", port);
                BroadcastToAllSessions(new LyricWindow(string.Empty, $"Connecting to YTMDesktop (port {port})...", string.Empty));
                await oldClient.DisposeAsync();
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
        if (_disposed) return;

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
            try { await task; } catch { /* ignored */ }
        }

        if (client != null)
            await client.DisposeAsync();

        engine?.Dispose();
        cts?.Dispose();
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));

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

                await engine.LoadTrackAsync(state.Title, state.Artist);

                var baseWindow = engine.GetWindowAt(state.ProgressSeconds);
                if (!_hasTrackWindow || baseWindow != _lastWindow)
                {
                    _hasTrackWindow = true;
                    _lastWindow = baseWindow;
                    _logger.Information("Lyrics => [{Prev}] | [{Curr}] | [{Next}]",
                        baseWindow.Previous, baseWindow.Current, baseWindow.Next);
                    _ = PublishLyricsAsync(baseWindow);
                }

                List<LyricsTileSession> sessions;
                lock (_sessionsLock)
                {
                    sessions = [.. _activeTileSessions];
                }

                foreach (var session in sessions)
                {
                    var window = Math.Abs(session.OffsetSeconds) < 0.001
                        ? baseWindow
                        : engine.GetWindowAt(Math.Max(0, state.ProgressSeconds + session.OffsetSeconds));
                    session.UpdateWindow(window);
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

    private void BroadcastToAllSessions(LyricWindow window)
    {
        _lastWindow = window;
        List<LyricsTileSession> sessions;
        lock (_sessionsLock)
        {
            sessions = [.. _activeTileSessions];
        }

        foreach (var session in sessions)
        {
            session.UpdateWindow(window);
        }
    }

    private async Task PublishLyricsAsync(LyricWindow window)
    {
        var context = _context;
        if (context == null || _disposed) return;

        bool acquired = false;
        try
        {
            await _outputVarLock.WaitAsync();
            acquired = true;

            await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_prev", window.Previous);
            await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_current", window.Current);
            await SetOutputVariableIfChangedAsync(context.Variables, "ytm_lyric_next", window.Next);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to publish ytm_lyric_* variables.");
        }
        finally
        {
            if (acquired)
            {
                try { _outputVarLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task SetOutputVariableIfChangedAsync(IVariableApi variables, string name, string value)
    {
        if (_lastPublishedValues.TryGetValue(name, out var prev) && prev == value)
            return;

        await _hostCallLock.WaitAsync();
        try
        {
            long last = Interlocked.Read(ref _lastHostCallTick);
            if (last > 0)
            {
                long elapsed = Environment.TickCount64 - last;
                if (elapsed < 400)
                    await Task.Delay((int)(400 - elapsed));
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
        finally
        {
            _hostCallLock.Release();
        }
    }
}