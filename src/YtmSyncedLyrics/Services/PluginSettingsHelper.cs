using System.Globalization;
using System.Text.RegularExpressions;

namespace YtmSyncedLyrics.Services;

public static partial class PluginSettingsHelper
{
    public const int DefaultPort = 9863;
    public const double DefaultOffsetSeconds = 0.0;
    public const double MinOffsetSeconds = -15.0;
    public const double MaxOffsetSeconds = 15.0;
    public const double DefaultFontSize = 13.0;          // Maps to UiSize.FromBasis(0.13)
    public const double DefaultSecondaryFontSize = 8.0;  // Maps to UiSize.FromBasis(0.08)
    public const string DefaultActiveColor = "#FF4E45";
    public const string DefaultInactiveColor = "#71717A";

    [GeneratedRegex("^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColorRegex();

    public static int NormalizePort(int? rawPort)
        => rawPort is >= 1 and <= 65535 ? rawPort.Value : DefaultPort;

    public static int NormalizePort(double? rawPort)
    {
        if (rawPort is null || !double.IsFinite(rawPort.Value))
            return DefaultPort;

        double rounded = Math.Round(rawPort.Value);
        return rounded is >= 1 and <= 65535 ? (int)rounded : DefaultPort;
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

    public static double NormalizeFontSize(double? rawSize, double fallback = DefaultFontSize)
    {
        if (rawSize is null || !double.IsFinite(rawSize.Value))
            return fallback;

        return Math.Clamp(rawSize.Value, 6.0, 30.0);
    }

    public static double NormalizeSecondaryFontSize(double? rawSize, double fallback = DefaultSecondaryFontSize)
    {
        if (rawSize is null || !double.IsFinite(rawSize.Value))
            return fallback;

        return Math.Clamp(rawSize.Value, 4.0, 24.0);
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
}