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
    bool IsPlaying
);

public sealed class YtmDesktopClient : IAsyncDisposable, IDisposable
{
    private const string RealtimeNamespace = "/api/v1/realtime";
    private const string AppId = "macrodeckytmlyrics";
    private const string AppName = "Macro Deck YTM Synced Lyrics";
    private const string AppVersion = "1.0.0";

    private readonly HttpClient _http;
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception?, string>? _logWarn;
    private readonly string _tokenPath;
    private readonly object _stateLock = new();
    private readonly object _lifeLock = new();

    private CancellationTokenSource? _cts;
    private Task? _runnerTask;
    private YtmPlaybackState? _latestState;
    private double _lastProgressSeconds;
    private long _lastProgressTick;
    private bool _disposed;

    public int Port { get; }
    private string BaseHttpUrl => PluginSettingsHelper.BuildYtmBaseUrl(Port);
    private string RealtimeWsUrl => PluginSettingsHelper.BuildYtmRealtimeWsUrl(Port);

    public event Action<string>? StatusChanged;

    public YtmDesktopClient(
        Action<string>? logInfo = null,
        Action<Exception?, string>? logWarn = null)
        : this(PluginSettingsHelper.DefaultPort, logInfo, logWarn)
    {
    }

    public YtmDesktopClient(
        int port,
        Action<string>? logInfo,
        Action<Exception?, string>? logWarn)
    {
        Port = PluginSettingsHelper.NormalizePort(port);
        _logInfo = logInfo;
        _logWarn = logWarn;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45) // YTMDesktop auth prompt allows up to 30s
        };

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _tokenPath = Path.Combine(appData, "YtmSyncedLyrics", "token.txt");
    }

    public void Start()
    {
        if (_disposed) return;

        lock (_lifeLock)
        {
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
                if (elapsed > 0)
                    progress += elapsed;
            }

            return _latestState with { ProgressSeconds = Math.Max(0, progress) };
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                string? token = await LoadOrRequestTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(token))
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    continue;
                }

                bool authRejected = await RunSocketIoSessionAsync(token, ct);
                if (authRejected)
                {
                    ClearSavedToken();
                    ReportStatus("YTMDesktop token rejected — re-pairing...");
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    continue;
                }

                // Fallback REST polling (spaced >= 6s to respect YTMDesktop's REST rate limit)
                authRejected = await RunRestFallbackBurstAsync(token, ct);
                if (authRejected)
                {
                    ClearSavedToken();
                    ReportStatus("YTMDesktop token rejected — re-pairing...");
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logWarn?.Invoke(ex, "YTMDesktop connection error.");
                ReportStatus($"Cannot reach YTMDesktop (port {Port})");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task<string?> LoadOrRequestTokenAsync(CancellationToken ct)
    {
        if (File.Exists(_tokenPath))
        {
            string existing = (await File.ReadAllTextAsync(_tokenPath, ct)).Trim();
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;
        }

        ReportStatus($"Requesting YTMDesktop pairing (port {Port})...");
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
            ReportStatus("Enable Companion Auth in YTMDesktop Settings");
            _logWarn?.Invoke(null, "YTMDesktop returned 403 on /auth/requestcode. Enable Companion Server authorization in YTMDesktop Settings -> Integrations.");
            return null;
        }

        if (!codeResp.IsSuccessStatusCode)
        {
            string body = await codeResp.Content.ReadAsStringAsync(ct);
            ReportStatus($"YTMDesktop pairing failed ({(int)codeResp.StatusCode})");
            _logWarn?.Invoke(null, $"POST /api/v1/auth/requestcode failed: {(int)codeResp.StatusCode} {body}");
            return null;
        }

        string codeBody = await codeResp.Content.ReadAsStringAsync(ct);
        using var codeDoc = JsonDocument.Parse(codeBody);
        if (!codeDoc.RootElement.TryGetProperty("code", out var codeProp) ||
            codeProp.ValueKind != JsonValueKind.String)
        {
            _logWarn?.Invoke(null, $"Unexpected /auth/requestcode response: {codeBody}");
            return null;
        }

        string code = codeProp.GetString() ?? string.Empty;
        ReportStatus($"Click Allow in YTMDesktop (code: {code})");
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
            string errBody = await reqResp.Content.ReadAsStringAsync(ct);
            ReportStatus("YTMDesktop pairing denied or timed out");
            _logWarn?.Invoke(null, $"POST /api/v1/auth/request failed: {(int)reqResp.StatusCode} {errBody}");
            return null;
        }

        string tokenBody = await reqResp.Content.ReadAsStringAsync(ct);
        using var tokenDoc = JsonDocument.Parse(tokenBody);
        if (!tokenDoc.RootElement.TryGetProperty("token", out var tokenProp) ||
            tokenProp.ValueKind != JsonValueKind.String)
        {
            _logWarn?.Invoke(null, $"Unexpected /auth/request response: {tokenBody}");
            return null;
        }

        string token = tokenProp.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token))
            return null;

        string? dir = Path.GetDirectoryName(_tokenPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(_tokenPath, token, ct);
        _logInfo?.Invoke($"YTMDesktop paired! Token saved to {_tokenPath}");
        return token;
    }

    private async Task<bool> RunSocketIoSessionAsync(string token, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        try
        {
            _logInfo?.Invoke($"Connecting to YTMDesktop Socket.IO at {RealtimeWsUrl}...");
            await ws.ConnectAsync(new Uri(RealtimeWsUrl), ct);
        }
        catch (Exception ex)
        {
            _logWarn?.Invoke(ex, "Socket.IO WebSocket connect failed; falling back to REST /api/v1/state.");
            return false;
        }

        bool namespaceConnected = false;
        var buffer = new byte[8192];

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            string? message = await ReceiveTextMessageAsync(ws, buffer, ct);
            if (message == null)
                break;

            if (message == "2")
            {
                await SendTextAsync(ws, "3", ct);
                continue;
            }

            if (message.StartsWith('0'))
            {
                string authPayload = JsonSerializer.Serialize(new { token });
                await SendTextAsync(ws, $"40{RealtimeNamespace},{authPayload}", ct);
                continue;
            }

            if (message.StartsWith($"40{RealtimeNamespace}", StringComparison.Ordinal))
            {
                namespaceConnected = true;
                _logInfo?.Invoke("Connected to YTMDesktop realtime Socket.IO!");
                ReportStatus("Connected — play a song");
                continue;
            }

            if (message.StartsWith($"44{RealtimeNamespace}", StringComparison.Ordinal))
            {
                _logWarn?.Invoke(null, $"YTMDesktop realtime auth rejected: {message}");
                return true;
            }

            string eventPrefix = $"42{RealtimeNamespace},";
            if (message.StartsWith(eventPrefix, StringComparison.Ordinal))
            {
                string jsonArray = message[eventPrefix.Length..];
                HandleEventArray(jsonArray);
            }
        }

        if (!namespaceConnected)
            _logWarn?.Invoke(null, "Socket.IO closed before entering /api/v1/realtime; trying REST fallback.");

        return false;
    }

    private async Task<bool> RunRestFallbackBurstAsync(string token, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseHttpUrl}/api/v1/state");
            request.Headers.TryAddWithoutValidation("Authorization", token);

            using var resp = await _http.SendAsync(request, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return true;

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                continue;
            }

            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                UpdateStateFromJson(doc.RootElement);
            }

            await Task.Delay(TimeSpan.FromSeconds(6), ct);
        }

        return false;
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

    private void UpdateStateFromJson(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object)
            return;

        string videoId = string.Empty;
        string title = string.Empty;
        string author = string.Empty;

        if (state.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object)
        {
            if (video.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                videoId = idProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                title = titleProp.GetString() ?? string.Empty;

            if (video.TryGetProperty("author", out var authorProp) && authorProp.ValueKind == JsonValueKind.String)
                author = authorProp.GetString() ?? string.Empty;
        }

        double progress = 0;
        bool isPlaying = false;

        if (state.TryGetProperty("player", out var player) && player.ValueKind == JsonValueKind.Object)
        {
            if (player.TryGetProperty("videoProgress", out var progProp) &&
                progProp.ValueKind == JsonValueKind.Number &&
                progProp.TryGetDouble(out double parsedProg))
            {
                progress = parsedProg;
            }

            if (player.TryGetProperty("trackState", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.Number &&
                tsProp.TryGetInt32(out int trackState))
            {
                isPlaying = trackState == 1;
            }
        }

        bool trackChanged;
        lock (_stateLock)
        {
            trackChanged = _latestState == null ||
                           !string.Equals(_latestState.VideoId, videoId, StringComparison.Ordinal) ||
                           !string.Equals(_latestState.Title, title, StringComparison.Ordinal);

            _latestState = new YtmPlaybackState(videoId, title, author, progress, isPlaying);
            _lastProgressSeconds = progress;
            _lastProgressTick = Environment.TickCount64;
        }

        if (trackChanged && !string.IsNullOrWhiteSpace(title))
        {
            _logInfo?.Invoke($"Now playing: '{title}' by '{author}' ({progress:0.0}s, playing={isPlaying})");
        }
    }

    private void ClearSavedToken()
    {
        try
        {
            if (File.Exists(_tokenPath))
                File.Delete(_tokenPath);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    private void ReportStatus(string status) => StatusChanged?.Invoke(status);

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
                ms.Write(buffer, 0, result.Count);

            if (result.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        CancellationTokenSource? cts;
        Task? task;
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

        if (task != null)
        {
            try { await task; } catch { /* ignored */ }
        }

        cts?.Dispose();
        _http.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancellationTokenSource? cts;
        lock (_lifeLock)
        {
            cts = _cts;
            _cts = null;
            _runnerTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        _http.Dispose();
    }
}