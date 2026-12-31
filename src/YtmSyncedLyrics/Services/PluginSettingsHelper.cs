using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace YtmSyncedLyrics.Services;

public static partial class PluginSettingsHelper
{
    public const string YtmDesktopHttpClientName = "YtmDesktop";
    public const string LrclibHttpClientName = "Lrclib";
    public const string PluginDataDirEnvVar = "MACRO_DECK_PLUGIN_DATA_DIRECTORY";
    public const string PluginStateDirEnvVar = "MACRO_DECK_PLUGIN_STATE_DIRECTORY";
    public const int MinPort = 1;
    public const int MaxPort = 65535;
    public const int DefaultPort = 9863;
    public const double DefaultOffsetSeconds = 0.0;
    public const double MinOffsetSeconds = -15.0;
    public const double MaxOffsetSeconds = 15.0;
    public const double MinFontSize = 6.0;
    public const double MaxFontSize = 30.0;
    public const double DefaultFontSize = 13.0;          // Maps to UiSize.FromBasis(0.13)
    public const double MinSecondaryFontSize = 4.0;
    public const double MaxSecondaryFontSize = 24.0;
    public const double DefaultSecondaryFontSize = 8.0;  // Maps to UiSize.FromBasis(0.08)
    public const string DefaultActiveColor = "#FF4E45";
    public const string DefaultInactiveColor = "#71717A";

    [GeneratedRegex("^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColorRegex();

    public static int NormalizePort(int? rawPort)
        => rawPort is >= MinPort and <= MaxPort ? rawPort.Value : DefaultPort;

    public static int NormalizePort(double? rawPort)
    {
        if (rawPort is null || !double.IsFinite(rawPort.Value))
            return DefaultPort;

        double rounded = Math.Round(rawPort.Value);
        return rounded is >= MinPort and <= MaxPort ? (int)rounded : DefaultPort;
    }

    public static int ParsePort(string? rawPort)
        => int.TryParse(rawPort?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? NormalizePort(parsed)
            : DefaultPort;

    public static double NormalizeOffsetSeconds(double? rawOffset)
    {
        if (rawOffset is null || !double.IsFinite(rawOffset.Value))
            return DefaultOffsetSeconds;

        return Math.Clamp(rawOffset.Value, MinOffsetSeconds, MaxOffsetSeconds);
    }

    public static string FormatOffset(double seconds)
    {
        double clamped = NormalizeOffsetSeconds(seconds);
        if (Math.Abs(clamped) < 0.005)
            clamped = 0.0;
        return $"{clamped:+0.00;-0.00;0.00}s";
    }

    public static double NormalizeFontSize(double? rawSize, double fallback = DefaultFontSize)
    {
        if (rawSize is null || !double.IsFinite(rawSize.Value))
            return fallback;

        return Math.Clamp(rawSize.Value, MinFontSize, MaxFontSize);
    }

    public static double NormalizeSecondaryFontSize(double? rawSize, double fallback = DefaultSecondaryFontSize)
    {
        if (rawSize is null || !double.IsFinite(rawSize.Value))
            return fallback;

        return Math.Clamp(rawSize.Value, MinSecondaryFontSize, MaxSecondaryFontSize);
    }

    public static string ResolveAppVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version == null ? "1.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    public static double ToBasis(double percent) => percent / 100.0;

    public static string NormalizeHexColor(string? rawColor, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawColor))
            return fallback;

        var trimmed = rawColor.Trim();
        if (!trimmed.StartsWith('#'))
            trimmed = "#" + trimmed;

        return HexColorRegex().IsMatch(trimmed) ? trimmed.ToUpperInvariant() : fallback;
    }

    public static string BuildYtmBaseUrl(int? port)
        => $"http://127.0.0.1:{NormalizePort(port)}";

    public static string BuildYtmRealtimeWsUrl(int? port)
        => $"ws://127.0.0.1:{NormalizePort(port)}/socket.io/?EIO=4&transport=websocket";

    public static string? ResolvePluginDataDirectory(string? explicitDirectory = null, Action<Exception?, string>? logWarn = null)
    {
        try
        {
            string? dir = !string.IsNullOrWhiteSpace(explicitDirectory)
                ? explicitDirectory
                : Environment.GetEnvironmentVariable(PluginDataDirEnvVar);

            if (string.IsNullOrWhiteSpace(dir))
                dir = Environment.GetEnvironmentVariable(PluginStateDirEnvVar);

            if (string.IsNullOrWhiteSpace(dir))
                return null;

            return Path.GetFullPath(dir.Trim());
        }
        catch (Exception ex)
        {
            logWarn?.Invoke(ex, $"Invalid {PluginDataDirEnvVar} path; falling back to in-memory storage.");
            return null;
        }
    }

    public static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declaredLength && declaredLength > maxBytes)
            throw new IOException($"HTTP response exceeded maximum allowed size ({maxBytes} bytes).");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                throw new IOException($"HTTP response exceeded maximum allowed size ({maxBytes} bytes).");

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}