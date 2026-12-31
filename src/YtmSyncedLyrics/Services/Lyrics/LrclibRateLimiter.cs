using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;
internal sealed class LrclibRateLimiter(int interRequestDelayMs)
{
    private readonly object _lock = new();
    private long _blockedUntilTick;
    private long _nextRequestAllowedTick;
    private int _consecutiveThrottles;

    public bool IsBlocked(out TimeSpan remaining)
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            long diff = _blockedUntilTick - now;
            if (diff > 0)
            {
                remaining = TimeSpan.FromMilliseconds(diff);
                return true;
            }

            remaining = TimeSpan.Zero;
            return false;
        }
    }

    public async Task WaitPacingAsync(CancellationToken ct)
    {
        if (interRequestDelayMs <= 0)
            return;

        int waitMs;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            long target = Math.Max(now, _nextRequestAllowedTick);
            waitMs = (int)Math.Clamp(target - now, 0, interRequestDelayMs);
            _nextRequestAllowedTick = target + interRequestDelayMs;
        }

        if (waitMs > 0)
            await Task.Delay(waitMs, ct);
    }

    public void RecordSuccess()
    {
        lock (_lock)
        {
            _consecutiveThrottles = 0;
        }
    }

    public long RecordThrottle(HttpStatusCode statusCode, long? retryAfterMs)
    {
        lock (_lock)
        {
            _consecutiveThrottles = Math.Min(_consecutiveThrottles + 1, 10);
            long defaultBackoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(_consecutiveThrottles - 1, 3)));
            long minBackoffMs = statusCode == HttpStatusCode.ServiceUnavailable ? 5_000L : 15_000L;
            long backoffMs = retryAfterMs.HasValue
                ? Math.Clamp(retryAfterMs.Value, minBackoffMs, 300_000L)
                : defaultBackoffMs;

            long candidateUntil = Environment.TickCount64 + backoffMs;
            if (candidateUntil > _blockedUntilTick)
                _blockedUntilTick = candidateUntil;

            return Math.Max(1_000L, _blockedUntilTick - Environment.TickCount64);
        }
    }
}
