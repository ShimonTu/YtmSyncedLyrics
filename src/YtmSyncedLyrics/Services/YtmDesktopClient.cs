using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;

public sealed record YtmPlaybackState(
    string VideoId,
    string Title,
    string Artist,
    double ProgressSeconds,
    bool IsPlaying,
    double? DurationSeconds = null,
    string? Album = null
);

public sealed class YtmDesktopClient : IAsyncDisposable, IDisposable
{
    private const string RealtimeNamespace = "/api/v1/realtime";
    private const string AppId = "macrodeckytmlyrics";
    private const string AppName = "Macro Deck YTM Synced Lyrics";
    private const int MaxWsMessageBytes = 1024 * 1024;
    private const int MaxHttpResponseBytes = 1024 * 1024;
    private const double MaxProgressExtrapolationSeconds = 15.0;
    private const long ConnectionWarningIntervalMs = 60_000;

    private static readonly string AppVersion = PluginSettingsHelper.ResolveAppVersion();

    private readonly HttpClient _http;
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception?, string>? _logWarn;
    private readonly string? _tokenPath;
    private readonly object _stateLock = new();
    private readonly object _lifeLock = new();
    private readonly object _tokenLock = new();

    private CancellationTokenSource? _cts;
    private Task? _runnerTask;
    private YtmPlaybackState? _latestState;
    private string? _sessionToken;
    private double _lastProgressSeconds;
    private long _lastProgressTick;
    private int _consecutiveFailures;
    private long _lastConnWarnTick;
    private string _lastConnWarnMessage = string.Empty;
    private string _lastReportedStatus = string.Empty;
    private bool _lastReportedForce;
    private int _disposed;

    public int Port { get; }
    private string BaseHttpUrl => PluginSettingsHelper.BuildYtmBaseUrl(Port);
    private string RealtimeWsUrl => PluginSettingsHelper.BuildYtmRealtimeWsUrl(Port);

    public event Action<string, bool>? StatusUpdated;

    public YtmDesktopClient(
        Action<string>? logInfo = null,
        Action<Exception?, string>? logWarn = null)
        : this(PluginSettingsHelper.DefaultPort, logInfo, logWarn)
    {
    }

    public YtmDesktopClient(
        int port,
        Action<string>? logInfo,
        Action<Exception?, string>? logWarn,
        string? dataDirectory = null,
        HttpClient? httpClient = null)
    {
        Port = PluginSettingsHelper.NormalizePort(port);
        _logInfo = logInfo;
        _logWarn = logWarn;

        if (httpClient != null)
        {
            _http = httpClient;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(10)
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(45) // YTMDesktop auth prompt allows up to 30s
            };
        }

        _tokenPath = ResolveTokenPath(dataDirectory, _logWarn);
        if (_tokenPath == null)
        {
            _logWarn?.Invoke(null, $"{PluginSettingsHelper.PluginDataDirEnvVar} is not set or invalid; YTMDesktop pairing token will be kept in memory for this session only.");
        }
    }

    private static string? ResolveTokenPath(string? dataDirectory, Action<Exception?, string>? logWarn)
    {
        string? root = PluginSettingsHelper.ResolvePluginDataDirectory(dataDirectory, logWarn);
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, "token.txt");
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        lock (_lifeLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_runnerTask != null && !_runnerTask.IsCompleted)
                return;

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _runnerTask = Task.Run(() => RunLoopAsync(token));
        }
    }

    public YtmPlaybackState? GetCurrentState()
    {
        lock (_stateLock)
        {
            if (_latestState == null)
                return null;

            double progress = _lastProgressSeconds;
            if (_latestState.IsPlaying && _lastProgressTick > 0)
            {
                double elapsed = (Environment.TickCount64 - _lastProgressTick) / 1000.0;
                if (elapsed > 0 && double.IsFinite(elapsed))
                    progress += Math.Min(elapsed, MaxProgressExtrapolationSeconds);
            }

            if (_latestState.DurationSeconds is > 0 && double.IsFinite(_latestState.DurationSeconds.Value))
                progress = Math.Min(progress, _latestState.DurationSeconds.Value);

            return _latestState with { ProgressSeconds = Math.Max(0, progress) };
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                string? token = await LoadOrRequestTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(token))
                {
                    await DelaySafeAsync(TimeSpan.FromSeconds(10), ct);
                    continue;
                }

                var wsResult = await RunSocketIoSessionAsync(token, ct);
                if (wsResult == SessionOutcome.AuthRejected)
                {
                    HandleAuthRejected();
                    await DelaySafeAsync(TimeSpan.FromSeconds(3), ct);
                    continue;
                }

                if (wsResult == SessionOutcome.ConnectedThenClosed)
                {
                    ResetFailureTracking();
                }

                // Fallback REST polling (spaced >= 6s to respect YTMDesktop's REST rate limit)
                var restResult = await RunRestFallbackBurstAsync(token, ct);
                if (restResult == SessionOutcome.AuthRejected)
                {
                    HandleAuthRejected();
                    await DelaySafeAsync(TimeSpan.FromSeconds(3), ct);
                    continue;
                }

                if (restResult == SessionOutcome.Succeeded)
                {
                    ResetFailureTracking();
                }
                else if (wsResult != SessionOutcome.ConnectedThenClosed)
                {
                    HandleConnectionFailure(null, $"Cannot reach YTMDesktop (port {Port})");
                    await DelayWithBackoffAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                HandleConnectionFailure(ex, $"Cannot reach YTMDesktop (port {Port})");
                await DelayWithBackoffAsync(ct);
            }
        }
    }

    private void HandleAuthRejected()
    {
        ClearLatestState();
        ClearSavedToken();
        ResetFailureTracking();
        ReportStatus("YTMDesktop token rejected - re-pairing...", forceShow: true);
    }

    private void HandleConnectionFailure(Exception? ex, string statusText)
    {
        long now = Environment.TickCount64;
        string errorKey = ex?.Message ?? statusText;
        bool shouldLog = _consecutiveFailures == 0 ||
                         !string.Equals(errorKey, _lastConnWarnMessage, StringComparison.Ordinal) ||
                         now - _lastConnWarnTick >= ConnectionWarningIntervalMs;

        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 10);

        if (shouldLog)
        {
            _lastConnWarnTick = now;
            _lastConnWarnMessage = errorKey;
            if (ex != null)
                _logWarn?.Invoke(ex, $"YTMDesktop connection error on 127.0.0.1:{Port} (attempt {_consecutiveFailures}).");
            else
                _logWarn?.Invoke(null, $"Cannot reach YTMDesktop on 127.0.0.1:{Port} (attempt {_consecutiveFailures}).");
        }

        // Clear stale lyric state only when unreachable (not during transient WS-only drops)
        ClearLatestState();
        ReportStatus(statusText, forceShow: true);
    }

    private void ResetFailureTracking()
    {
        _consecutiveFailures = 0;
        _lastConnWarnMessage = string.Empty;
        _lastConnWarnTick = 0;
    }

    private Task DelayWithBackoffAsync(CancellationToken ct)
    {
        int shift = Math.Min(Math.Max(0, _consecutiveFailures - 1), 3);
        int baseSeconds = Math.Min(30, 5 * (1 << shift)); // 5s -> 10s -> 20s -> 30s
        int jitterMs = Random.Shared.Next(0, 1000);
        return DelaySafeAsync(TimeSpan.FromMilliseconds((baseSeconds * 1000) + jitterMs), ct);
    }

    private static async Task DelaySafeAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            // Caller checks ct on next loop iteration
        }
    }

    private async Task<string?> LoadOrRequestTokenAsync(CancellationToken ct)
    {
        string? cached = ReadCachedToken();
        if (!string.IsNullOrWhiteSpace(cached))
            return cached;

        ReportStatus($"Requesting YTMDesktop pairing (port {Port})...", forceShow: true);
        _logInfo?.Invoke($"No saved YTMDesktop token found; requesting pairing code on port {Port}...");

        string codeJson = JsonSerializer.Serialize(new
        {
            appId = AppId,
            appName = AppName,
            appVersion = AppVersion
        });

        using var codeContent = new StringContent(codeJson, Encoding.UTF8, "application/json");
        using var codeResp = await _http.PostAsync($"{BaseHttpUrl}/api/v1/auth/requestcode", codeContent, ct);

        if (codeResp.StatusCode == HttpStatusCode.Forbidden)
        {
            ClearLatestState();
            ReportStatus("Enable Companion Auth in YTMDesktop Settings", forceShow: true);
            _logWarn?.Invoke(null, "YTMDesktop returned 403 on /auth/requestcode. Enable Companion Server authorization in YTMDesktop Settings -> Integrations.");
            return null;
        }

        if (!codeResp.IsSuccessStatusCode)
        {
            string body = await PluginSettingsHelper.ReadBoundedStringAsync(codeResp.Content, MaxHttpResponseBytes, ct);
            ClearLatestState();
            ReportStatus($"YTMDesktop pairing failed ({(int)codeResp.StatusCode})", forceShow: true);
            _logWarn?.Invoke(null, $"POST /api/v1/auth/requestcode failed: {(int)codeResp.StatusCode} {body}");
            return null;
        }

        string codeBody = await PluginSettingsHelper.ReadBoundedStringAsync(codeResp.Content, MaxHttpResponseBytes, ct);
        string code;
        try
        {
            using var codeDoc = JsonDocument.Parse(codeBody);
            if (!codeDoc.RootElement.TryGetProperty("code", out var codeProp) ||
                codeProp.ValueKind != JsonValueKind.String)
            {
                _logWarn?.Invoke(null, $"Unexpected /auth/requestcode response: {codeBody}");
                return null;
            }

            code = codeProp.GetString() ?? string.Empty;
        }
        catch (JsonException ex)
        {
            _logWarn?.Invoke(ex, "Invalid JSON received from /api/v1/auth/requestcode.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(code))
            return null;

        ReportStatus($"Click Allow in YTMDesktop (code: {code})", forceShow: true);
        _logInfo?.Invoke($"Pairing code received ({code}). Waiting for you to click Allow in YouTube Music Desktop App...");

        string reqJson = JsonSerializer.Serialize(new
        {
            appId = AppId,
            code
        });

        using var reqContent = new StringContent(reqJson, Encoding.UTF8, "application/json");
        using var reqResp = await _http.PostAsync($"{BaseHttpUrl}/api/v1/auth/request", reqContent, ct);

        if (!reqResp.IsSuccessStatusCode)
        {
            string errBody = await PluginSettingsHelper.ReadBoundedStringAsync(reqResp.Content, MaxHttpResponseBytes, ct);
            ClearLatestState();
            ReportStatus("YTMDesktop pairing denied or timed out", forceShow: true);
            _logWarn?.Invoke(null, $"POST /api/v1/auth/request failed: {(int)reqResp.StatusCode} {errBody}");
            return null;
        }

        string tokenBody = await PluginSettingsHelper.ReadBoundedStringAsync(reqResp.Content, MaxHttpResponseBytes, ct);
        string token;
        try
        {
            using var tokenDoc = JsonDocument.Parse(tokenBody);
            if (!tokenDoc.RootElement.TryGetProperty("token", out var tokenProp) ||
                tokenProp.ValueKind != JsonValueKind.String)
            {
                _logWarn?.Invoke(null, "Unexpected /auth/request response (missing token field).");
                return null;
            }

            token = tokenProp.GetString() ?? string.Empty;
        }
        catch (JsonException ex)
        {
            _logWarn?.Invoke(ex, "Invalid JSON received from /api/v1/auth/request.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(token))
            return null;

        SaveToken(token);
        ResetFailureTracking();
        return token;
    }

    private string? ReadCachedToken()
    {
        lock (_tokenLock)
        {
            if (!string.IsNullOrWhiteSpace(_sessionToken))
                return _sessionToken;

            if (_tokenPath == null)
                return null;

            try
            {
                if (!File.Exists(_tokenPath))
                    return null;

                string existing = File.ReadAllText(_tokenPath).Trim();
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    _sessionToken = existing;
                    return existing;
                }
            }
            catch (Exception ex)
            {
                _logWarn?.Invoke(ex, "Failed to read YTMDesktop pairing token from the Macro Deck plugin data directory.");
            }

            return null;
        }
    }

    private void SaveToken(string token)
    {
        lock (_tokenLock)
        {
            _sessionToken = token;

            if (_tokenPath == null)
            {
                _logInfo?.Invoke("YTMDesktop paired! Token cached in memory for this session.");
                return;
            }

            string? tempPath = null;
            try
            {
                string? dir = Path.GetDirectoryName(_tokenPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                tempPath = Path.Combine(dir ?? ".", $".token.{Guid.NewGuid():N}.tmp");
                File.WriteAllText(tempPath, token, new UTF8Encoding(false));

                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch
                    {
                        // Filesystem may not support POSIX permissions
                    }
                }

                File.Move(tempPath, _tokenPath, overwrite: true);
                tempPath = null;
                _logInfo?.Invoke("YTMDesktop paired! Token saved to the Macro Deck plugin data directory.");
            }
            catch (Exception ex)
            {
                _logWarn?.Invoke(ex, "Failed to persist YTMDesktop pairing token to the Macro Deck plugin data directory; keeping token in memory for this session.");
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { /* ignored */ }
                }
            }
        }
    }

    private async Task<SessionOutcome> RunSocketIoSessionAsync(string token, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                _logInfo?.Invoke($"Connecting to YTMDesktop Socket.IO at {RealtimeWsUrl}...");
                await ws.ConnectAsync(new Uri(RealtimeWsUrl), connectCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_consecutiveFailures == 0)
                    _logWarn?.Invoke(ex, "Socket.IO WebSocket connect failed; falling back to REST /api/v1/state.");
                return SessionOutcome.Failed;
            }
        }

        bool namespaceConnected = false;
        var receiveTimeout = TimeSpan.FromSeconds(60);
        var buffer = new byte[8192];

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            string? message;
            using (var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                recvCts.CancelAfter(receiveTimeout);
                try
                {
                    message = await ReceiveTextMessageAsync(ws, buffer, recvCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    _logWarn?.Invoke(null, "YTMDesktop Socket.IO timed out waiting for heartbeat; reconnecting.");
                    break;
                }
                catch (Exception ex) when (ex is WebSocketException or IOException)
                {
                    _logWarn?.Invoke(ex, "YTMDesktop Socket.IO connection dropped.");
                    break;
                }
            }

            if (message == null || message == "1")
                break;

            if (message == "2")
            {
                if (!await TrySendTextAsync(ws, "3", ct))
                    break;
                continue;
            }

            if (message.StartsWith('0'))
            {
                receiveTimeout = ParseEngineIoTimeout(message, receiveTimeout);
                string authPayload = JsonSerializer.Serialize(new { token });
                if (!await TrySendTextAsync(ws, $"40{RealtimeNamespace},{authPayload}", ct))
                    break;
                continue;
            }

            if (IsNamespacePacket(message, "40"))
            {
                namespaceConnected = true;
                ResetFailureTracking();
                _logInfo?.Invoke("Connected to YTMDesktop realtime Socket.IO!");
                ReportStatus("Connected - play a song", forceShow: GetCurrentState() == null);
                continue;
            }

            if (IsNamespacePacket(message, "44"))
            {
                _logWarn?.Invoke(null, "YTMDesktop realtime auth rejected; clearing saved token.");
                return SessionOutcome.AuthRejected;
            }

            if (IsNamespacePacket(message, "41"))
            {
                _logInfo?.Invoke("YTMDesktop closed the realtime namespace; reconnecting.");
                break;
            }

            string eventPrefix = $"42{RealtimeNamespace},";
            if (message.StartsWith(eventPrefix, StringComparison.Ordinal))
            {
                string jsonArray = message[eventPrefix.Length..];
                HandleEventArray(jsonArray);
            }
        }

        if (!namespaceConnected && _consecutiveFailures == 0)
            _logWarn?.Invoke(null, "Socket.IO closed before entering /api/v1/realtime; trying REST fallback.");

        return namespaceConnected ? SessionOutcome.ConnectedThenClosed : SessionOutcome.Failed;
    }

    internal static bool IsNamespacePacket(string message, string code)
    {
        string prefix = code + RealtimeNamespace;
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        return message.Length == prefix.Length || message[prefix.Length] is ',' or '?';
    }

    internal static TimeSpan ParseEngineIoTimeout(string openPacket, TimeSpan fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(openPacket[1..]);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("pingInterval", out var pi) && pi.TryGetInt64(out long piMs) &&
                doc.RootElement.TryGetProperty("pingTimeout", out var pt) && pt.TryGetInt64(out long ptMs))
            {
                long totalMs = Math.Clamp(piMs + ptMs + 10_000, 15_000, 120_000);
                return TimeSpan.FromMilliseconds(totalMs);
            }
        }
        catch (JsonException)
        {
            // Keep fallback timeout
        }

        return fallback;
    }

    private async Task<SessionOutcome> RunRestFallbackBurstAsync(string token, CancellationToken ct)
    {
        bool anySuccess = false;

        for (int attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseHttpUrl}/api/v1/state");
                request.Headers.TryAddWithoutValidation("Authorization", token);

                using var resp = await _http.SendAsync(request, ct);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return SessionOutcome.AuthRejected;

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await DelaySafeAsync(ResolveRestThrottleDelay(resp), ct);
                    continue;
                }

                if (resp.IsSuccessStatusCode)
                {
                    string json = await PluginSettingsHelper.ReadBoundedStringAsync(resp.Content, MaxHttpResponseBytes, ct);
                    using var doc = JsonDocument.Parse(json);
                    UpdateStateFromJson(doc.RootElement);
                    anySuccess = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
            {
                if (!anySuccess)
                    return SessionOutcome.Failed;
            }

            if (attempt < 2)
                await DelaySafeAsync(TimeSpan.FromSeconds(6), ct);
        }

        return anySuccess ? SessionOutcome.Succeeded : SessionOutcome.Failed;
    }

    private void HandleEventArray(string jsonArray)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonArray);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2)
                return;

            string? eventName = doc.RootElement[0].GetString();
            if (string.Equals(eventName, "state-update", StringComparison.Ordinal))
            {
                UpdateStateFromJson(doc.RootElement[1]);
            }
        }
        catch (Exception ex)
        {
            _logWarn?.Invoke(ex, "Failed to parse YTMDesktop Socket.IO event.");
        }
    }

    internal void UpdateStateFromJson(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object)
            return;

        string videoId = string.Empty;
        string title = string.Empty;
        string author = string.Empty;
        string album = string.Empty;
        double? durationSeconds = null;

        if (state.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object)
        {
            if (video.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                videoId = idProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                title = titleProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("author", out var authorProp) && authorProp.ValueKind == JsonValueKind.String)
                author = authorProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("album", out var albumProp) && albumProp.ValueKind == JsonValueKind.String)
                album = albumProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("durationSeconds", out var durProp) &&
                durProp.ValueKind == JsonValueKind.Number &&
                durProp.TryGetDouble(out double parsedDur) &&
                double.IsFinite(parsedDur) &&
                parsedDur > 0)
            {
                durationSeconds = parsedDur;
            }
        }

        double progress = 0;
        bool isPlaying = false;

        if (state.TryGetProperty("player", out var player) && player.ValueKind == JsonValueKind.Object)
        {
            if (player.TryGetProperty("videoProgress", out var progProp) &&
                progProp.ValueKind == JsonValueKind.Number &&
                progProp.TryGetDouble(out double parsedProg) &&
                double.IsFinite(parsedProg))
            {
                progress = Math.Max(0, parsedProg);
            }

            if (player.TryGetProperty("trackState", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.Number &&
                tsProp.TryGetInt32(out int trackState))
            {
                isPlaying = trackState == 1;
            }
        }

        string? normalizedAlbum = string.IsNullOrWhiteSpace(album) ? null : album.Trim();
        bool trackChanged;
        lock (_stateLock)
        {
            trackChanged = _latestState == null ||
                           !string.Equals(_latestState.VideoId, videoId, StringComparison.Ordinal) ||
                           !string.Equals(_latestState.Title, title, StringComparison.Ordinal) ||
                           !string.Equals(_latestState.Artist, author, StringComparison.Ordinal);

            _latestState = new YtmPlaybackState(videoId, title, author, progress, isPlaying, durationSeconds, normalizedAlbum);
            _lastProgressSeconds = progress;
            _lastProgressTick = Environment.TickCount64;
        }

        if (trackChanged && !string.IsNullOrWhiteSpace(title))
        {
            string albumSuffix = normalizedAlbum == null ? string.Empty : $", album='{normalizedAlbum}'";
            _logInfo?.Invoke($"Now playing: '{title}' by '{author}'{albumSuffix} ({progress:0.0}s, playing={isPlaying})");
        }
    }

    private void ClearLatestState()
    {
        lock (_stateLock)
        {
            _latestState = null;
            _lastProgressSeconds = 0;
            _lastProgressTick = 0;
        }
    }

    private void ClearSavedToken()
    {
        lock (_tokenLock)
        {
            _sessionToken = null;

            if (_tokenPath == null)
                return;

            try
            {
                if (File.Exists(_tokenPath))
                    File.Delete(_tokenPath);
            }
            catch (Exception ex)
            {
                _logWarn?.Invoke(ex, "Failed to delete rejected YTMDesktop pairing token.");
            }
        }
    }

    private void ReportStatus(string status, bool forceShow = false)
    {
        lock (_stateLock)
        {
            if (string.Equals(_lastReportedStatus, status, StringComparison.Ordinal) && _lastReportedForce == forceShow)
                return;

            _lastReportedStatus = status;
            _lastReportedForce = forceShow;
        }

        StatusUpdated?.Invoke(status, forceShow);
    }

    private static async Task<string?> ReceiveTextMessageAsync(
        ClientWebSocket ws,
        byte[] buffer,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            if (result.Count > 0)
            {
                if (ms.Length + result.Count > MaxWsMessageBytes)
                    throw new IOException("WebSocket message exceeded maximum allowed size.");

                ms.Write(buffer, 0, result.Count);
            }

            if (result.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private async Task<bool> TrySendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        try
        {
            await SendTextAsync(ws, text, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logWarn?.Invoke(null, "YTMDesktop Socket.IO send timed out; reconnecting.");
            return false;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            _logWarn?.Invoke(ex, "YTMDesktop Socket.IO send failed; reconnecting.");
            return false;
        }
    }

    private static async Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sendCts.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCts.Token);
    }

    internal static TimeSpan ResolveRestThrottleDelay(HttpResponseMessage resp)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
            return TimeSpan.FromMilliseconds(Math.Clamp(delta.TotalMilliseconds, 5_000, 60_000));

        if (retryAfter?.Date is DateTimeOffset date)
        {
            double ms = (date - DateTimeOffset.UtcNow).TotalMilliseconds;
            return TimeSpan.FromMilliseconds(Math.Clamp(ms, 5_000, 60_000));
        }

        if (resp.Headers.TryGetValues("x-ratelimit-reset", out var resetValues))
        {
            foreach (string raw in resetValues)
            {
                if (double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value) &&
                    double.IsFinite(value))
                {
                    double seconds = value > 1_000_000_000 ? value - DateTimeOffset.UtcNow.ToUnixTimeSeconds() : value;
                    return TimeSpan.FromMilliseconds(Math.Clamp(seconds * 1000.0, 5_000, 60_000));
                }
            }
        }

        return TimeSpan.FromSeconds(10);
    }

    public async ValueTask DisposeAsync()
    {
        if (!TryBeginDispose(out var cts, out var task))
            return;

        bool taskFinished = true;
        if (task != null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                taskFinished = task.IsCompleted;
            }
        }

        FinishDispose(cts, task, taskFinished);
    }

    public void Dispose()
    {
        if (!TryBeginDispose(out var cts, out var task))
            return;

        FinishDispose(cts, task, taskFinished: task == null || task.IsCompleted);
    }

    private bool TryBeginDispose(out CancellationTokenSource? cts, out Task? task)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            cts = null;
            task = null;
            return false;
        }

        lock (_lifeLock)
        {
            cts = _cts;
            task = _runnerTask;
            _cts = null;
            _runnerTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        return true;
    }

    private void FinishDispose(CancellationTokenSource? cts, Task? task, bool taskFinished)
    {
        if (taskFinished || task == null)
        {
            cts?.Dispose();
            _http.Dispose();
        }
        else
        {
            _ = task.ContinueWith(_ =>
            {
                cts?.Dispose();
                _http.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private enum SessionOutcome
    {
        Failed,
        ConnectedThenClosed,
        Succeeded,
        AuthRejected
    }
}