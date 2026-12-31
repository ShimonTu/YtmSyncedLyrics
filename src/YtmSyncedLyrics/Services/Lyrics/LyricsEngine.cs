using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace YtmSyncedLyrics.Services;
public sealed class LyricsEngine : IDisposable
{
    public const int MaxRequestsPerTrack = 5;
    public const int MaxCacheEntries = 400;
    public const double DurationCacheToleranceSeconds = 2.5;
    public const int MaxRetainedCandidates = 5;

    private const int DefaultInterRequestDelayMs = 250;
    private const int RequestTimeoutSeconds = 5;
    private const int TrackLookupBudgetMs = 8_000;
    private const long MissCacheTtlMs = 30 * 60 * 1000L;
    private const int LrclibSearchCap = 20;
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;

    private static readonly TrackCacheEntry EmptyInitialEntry = new([], 0, TrackStatus.NotFound, 0, 0, false, false, false, 0, false);
    private static readonly TrackCacheEntry LoadingEntry = new([], 0, TrackStatus.Loading, 0, 0, false, false, false, 0, false);

    private readonly HttpClient _http;
    private readonly Action<string>? _logInfo;
    private readonly Action<Exception, string>? _logWarn;
    private readonly LrclibRateLimiter _rateLimiter;
    private readonly TimeSpan _trackBudget;
    private readonly string? _localLyricsDirectory;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, List<CacheBucket>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheBucket> _lru = new();

    private string _currentBaseKey = string.Empty;
    private double? _currentDuration;
    private TrackCacheEntry _currentEntry = EmptyInitialEntry;
    private double _lastObservedTimeSeconds;
    private int _disposed;

    public LyricsEngine(
        string? userAgent = null,
        Action<string>? logInfo = null,
        Action<Exception, string>? logWarn = null,
        HttpClient? httpClient = null)
        : this(userAgent, logInfo, logWarn, httpHandler: null, interRequestDelayMs: DefaultInterRequestDelayMs, httpClient: httpClient)
    {
    }

    public LyricsEngine(
        string? userAgent,
        Action<string>? logInfo,
        Action<Exception, string>? logWarn,
        HttpMessageHandler? httpHandler)
        : this(userAgent, logInfo, logWarn, httpHandler, interRequestDelayMs: DefaultInterRequestDelayMs)
    {
    }

    public LyricsEngine(
        string? userAgent,
        Action<string>? logInfo,
        Action<Exception, string>? logWarn,
        HttpMessageHandler? httpHandler,
        int interRequestDelayMs,
        int trackBudgetMs = TrackLookupBudgetMs,
        int requestTimeoutSeconds = RequestTimeoutSeconds,
        HttpClient? httpClient = null,
        string? localLyricsDirectory = null)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;
        _rateLimiter = new LrclibRateLimiter(Math.Max(0, interRequestDelayMs));
        _trackBudget = TimeSpan.FromMilliseconds(Math.Clamp(trackBudgetMs, 500, 30_000));
        _localLyricsDirectory = localLyricsDirectory ?? LocalLrcProvider.ResolveDefaultDirectory();

        if (httpClient != null)
        {
            _http = httpClient;
        }
        else if (httpHandler != null)
        {
            _http = new HttpClient(httpHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 30))
            };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 10))
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(requestTimeoutSeconds, 1, 30))
            };
        }

        string pluginAgent = BuildPluginUserAgent();
        bool added = !string.IsNullOrWhiteSpace(userAgent) &&
                     _http.DefaultRequestHeaders.UserAgent.TryParseAdd($"{pluginAgent} {userAgent.Trim()}");
        if (!added)
        {
            _http.DefaultRequestHeaders.UserAgent.Clear();
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd(pluginAgent);
        }
    }

    public int CandidateCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _currentEntry.Status == TrackStatus.PlainLyrics
                    ? _currentEntry.PlainCandidates.Count
                    : _currentEntry.Candidates.Count;
            }
        }
    }

    public int SelectedCandidateIndex
    {
        get
        {
            lock (_cacheLock)
            {
                return _currentEntry.SelectedIndex;
            }
        }
    }

    public (int SelectedIndex, int CandidateCount, LyricMatchCandidate? Active) GetActiveMatchInfo()
    {
        lock (_cacheLock)
        {
            if (_currentEntry.Status == TrackStatus.PlainLyrics)
            {
                int plainCount = _currentEntry.PlainCandidates.Count;
                if (plainCount == 0)
                    return (0, 0, null);

                int pIdx = _currentEntry.SelectedIndex >= 0 && _currentEntry.SelectedIndex < plainCount
                    ? _currentEntry.SelectedIndex
                    : 0;
                var plain = _currentEntry.PlainCandidates[pIdx];
                var summary = new LyricMatchCandidate(
                    null,
                    plain.Title,
                    plain.Artist,
                    string.Empty,
                    _currentDuration,
                    plain.Score,
                    plain.IsUnverifiedTitleOnly ? "plain-cover-fallback" : "plain",
                    []);
                return (pIdx, plainCount, summary);
            }

            int count = _currentEntry.Candidates.Count;
            if (count == 0)
                return (0, 0, null);

            int idx = _currentEntry.SelectedIndex >= 0 && _currentEntry.SelectedIndex < count
                ? _currentEntry.SelectedIndex
                : 0;
            return (idx, count, _currentEntry.Candidates[idx]);
        }
    }

    public string ActiveStatusKey
    {
        get
        {
            lock (_cacheLock)
            {
                return _currentEntry.Status switch
                {
                    TrackStatus.Loading => "loading",
                    TrackStatus.Found => "synced",
                    TrackStatus.PlainLyrics => "plain",
                    TrackStatus.Instrumental => "instrumental",
                    TrackStatus.RateLimited => "rate_limited",
                    TrackStatus.TransientError => "error",
                    _ => "not_found"
                };
            }
        }
    }

    public (bool IsPlain, int CurrentLine, int TotalLines, bool IsAutoScrolling, bool IsUnverifiedTitleOnly) GetPlainLyricsState(
        double? currentTimeSeconds = null,
        bool autoScrollPlain = true)
    {
        lock (_cacheLock)
        {
            var activePlain = _currentEntry.ActivePlain;
            if (_currentEntry.Status != TrackStatus.PlainLyrics || activePlain == null || activePlain.Lines.Count == 0)
                return (false, 0, 0, false, false);

            bool useAuto = autoScrollPlain && activePlain.EstimatedStartSeconds is { Count: > 0 };
            int idx;
            if (useAuto)
            {
                double time = currentTimeSeconds ?? _lastObservedTimeSeconds;
                int baseIdx = PlainLyricsPacer.FindActiveLineIndex(activePlain.EstimatedStartSeconds!, time);
                idx = baseIdx < 0 && _currentEntry.PlainLineBias == 0
                    ? 0
                    : Math.Clamp(Math.Max(0, baseIdx) + _currentEntry.PlainLineBias, 0, activePlain.Lines.Count - 1);
            }
            else
            {
                idx = Math.Clamp(_currentEntry.PlainLineIndex, 0, activePlain.Lines.Count - 1);
            }

            return (true, idx + 1, activePlain.Lines.Count, useAuto, activePlain.IsUnverifiedTitleOnly);
        }
    }

    public bool ScrollPlainLyrics(int delta, bool autoScrollPlain = true)
    {
        if (delta == 0)
            return false;

        lock (_cacheLock)
        {
            var activePlain = _currentEntry.ActivePlain;
            if (_currentEntry.Status != TrackStatus.PlainLyrics || activePlain == null || activePlain.Lines.Count == 0)
                return false;

            int maxIndex = activePlain.Lines.Count - 1;
            if (autoScrollPlain && activePlain.EstimatedStartSeconds is { Count: > 0 } starts)
            {
                int baseIdx = Math.Max(0, PlainLyricsPacer.FindActiveLineIndex(starts, _lastObservedTimeSeconds));
                int currentIdx = Math.Clamp(baseIdx + _currentEntry.PlainLineBias, 0, maxIndex);
                int nextIdx = Math.Clamp(currentIdx + delta, 0, maxIndex);
                if (nextIdx == currentIdx)
                    return false;

                int newBias = nextIdx - baseIdx;
                var updated = _currentEntry with
                {
                    PlainLineBias = newBias,
                    PlainLineIndex = nextIdx,
                    LastAccessTick = Environment.TickCount64
                };
                _currentEntry = updated;
                UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, updated);
                return true;
            }

            int nextManualIdx = Math.Clamp(_currentEntry.PlainLineIndex + delta, 0, maxIndex);
            if (nextManualIdx == _currentEntry.PlainLineIndex)
                return false;

            var manualUpdated = _currentEntry with
            {
                PlainLineIndex = nextManualIdx,
                LastAccessTick = Environment.TickCount64
            };
            _currentEntry = manualUpdated;
            UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, manualUpdated);
            return true;
        }
    }

    public void ResetPlainLineBias()
    {
        lock (_cacheLock)
        {
            if (_currentEntry.Status != TrackStatus.PlainLyrics || _currentEntry.PlainLineBias == 0)
                return;

            var updated = _currentEntry with { PlainLineBias = 0, LastAccessTick = Environment.TickCount64 };
            _currentEntry = updated;
            UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, updated);
        }
    }

    public bool SelectNextCandidate()
    {
        lock (_cacheLock)
        {
            if (_currentEntry.Status == TrackStatus.PlainLyrics)
            {
                if (_currentEntry.PlainCandidates.Count < 2)
                    return false;

                int nextPlainIdx = (_currentEntry.SelectedIndex + 1) % _currentEntry.PlainCandidates.Count;
                var updatedPlain = _currentEntry with
                {
                    SelectedIndex = nextPlainIdx,
                    PlainLineIndex = 0,
                    PlainLineBias = 0,
                    LastAccessTick = Environment.TickCount64
                };
                _currentEntry = updatedPlain;
                UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, updatedPlain);
                return true;
            }

            if (_currentEntry.Candidates.Count < 2)
                return false;

            int nextIdx = (_currentEntry.SelectedIndex + 1) % _currentEntry.Candidates.Count;
            var updated = _currentEntry with { SelectedIndex = nextIdx, LastAccessTick = Environment.TickCount64 };
            _currentEntry = updated;
            UpdateActiveBucketLocked(_currentBaseKey, _currentDuration, updated);
            return true;
        }
    }

    public bool IsRateLimited(out TimeSpan remaining)
        => _rateLimiter.IsBlocked(out remaining);

    public bool IsTrackCached(
        string rawTitle,
        string rawArtist,
        double? durationSeconds = null,
        string? rawAlbum = null)
    {
        string baseKey = BuildBaseCacheKey(rawTitle, rawArtist);
        if (baseKey.Length == 0)
            return false;

        bool hasAlbum = !string.IsNullOrWhiteSpace(rawAlbum);
        bool hasDuration = durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value);
        long now = Environment.TickCount64;
        long localDirTicks = LocalLrcProvider.GetDirectoryWriteUtcTicks(_localLyricsDirectory);

        lock (_cacheLock)
        {
            if (TryFindBucketLocked(baseKey, durationSeconds, out var bucket))
            {
                return IsBucketFreshLocked(bucket.Entry, hasAlbum, hasDuration, now, localDirTicks);
            }
        }

        return false;
    }

    public Task LoadTrackAsync(
        string rawTitle,
        string rawArtist,
        double? durationSeconds = null,
        CancellationToken ct = default)
        => LoadTrackAsync(rawTitle, rawArtist, durationSeconds, rawAlbum: null, ct);

    public async Task LoadTrackAsync(
        string rawTitle,
        string rawArtist,
        double? durationSeconds,
        string? rawAlbum,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string title = MetadataNormalizer.NormalizeForQuery(rawTitle);
        string artist = MetadataNormalizer.NormalizeForQuery(rawArtist);
        string album = MetadataNormalizer.NormalizeForQuery(rawAlbum);
        if (title.Length == 0)
            return;

        bool hasAlbum = album.Length > 0;
        bool hasDuration = durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value);
        double? validDuration = hasDuration ? durationSeconds : null;
        string baseKey = BuildBaseCacheKey(title, artist);
        long now = Environment.TickCount64;
        long localDirTicks = LocalLrcProvider.GetDirectoryWriteUtcTicks(_localLyricsDirectory);

        int priorFailures = 0;
        bool enrichmentRetried = false;
        bool isEnrichmentRetry = false;
        TrackCacheEntry? existingNonLocalEntry = null;

        lock (_cacheLock)
        {
            if (TryFindBucketLocked(baseKey, validDuration, out var cached))
            {
                if (IsBucketFreshLocked(cached.Entry, hasAlbum, hasDuration, now, localDirTicks))
                {
                    if (cached.DurationSeconds is null && validDuration.HasValue)
                        cached.DurationSeconds = validDuration;

                    var touched = cached.Entry with { LastAccessTick = now };
                    cached.Entry = touched;
                    TouchBucketLocked(cached);
                    _currentBaseKey = baseKey;
                    _currentDuration = cached.DurationSeconds ?? validDuration;
                    _currentEntry = touched;
                    return;
                }

                // If the local lyrics folder changed while a non-local entry was still otherwise fresh,
                // keep the existing entry so we do not re-query LRCLIB when no matching .lrc was added.
                if (localDirTicks > cached.Entry.LocalDirWriteUtcTicks &&
                    IsBucketFreshLocked(cached.Entry, hasAlbum, hasDuration, now, cached.Entry.LocalDirWriteUtcTicks))
                {
                    existingNonLocalEntry = cached.Entry;
                }

                priorFailures = cached.Entry.FailureCount;
                isEnrichmentRetry = cached.Entry.Status == TrackStatus.NotFound &&
                                    now < cached.Entry.ExpiresOrRetryAtTick &&
                                    !cached.Entry.EnrichmentRetried &&
                                    ((!cached.Entry.HadAlbum && hasAlbum && cached.Entry.AllowAlbumEnrichmentRetry) ||
                                     (!cached.Entry.HadDuration && hasDuration));
                enrichmentRetried = cached.Entry.EnrichmentRetried || isEnrichmentRetry;
            }

            bool trackChanged = !string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) ||
                                !AreDurationsClose(_currentDuration, validDuration);
            if (existingNonLocalEntry == null && (trackChanged || _currentEntry.Status != TrackStatus.Found))
            {
                _currentBaseKey = baseKey;
                _currentDuration = validDuration;
                _currentEntry = LoadingEntry;
            }
        }

        // Check optional local .lrc override folder before calling LRCLIB (works offline and during cooldown)
        if (LocalLrcProvider.TryLoad(_localLyricsDirectory, title, artist, validDuration, out var localLines, out string localFile, _logInfo))
        {
            var localCandidate = new LyricMatchCandidate(
                LrclibId: null,
                Title: title,
                Artist: artist,
                Album: album,
                DurationSeconds: validDuration,
                Score: 100.0,
                StepLabel: "local-lrc",
                Lines: localLines);
            var localEntry = new TrackCacheEntry(
                [localCandidate], 0, TrackStatus.Found, 0, 0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false,
                LocalDirWriteUtcTicks: localDirTicks);
            StoreEntry(baseKey, validDuration, localEntry);
            _logInfo?.Invoke($"Loaded {localLines.Count} local synced line(s) from '{localFile}' for '{title}'.");
            return;
        }

        if (existingNonLocalEntry != null)
        {
            var refreshed = existingNonLocalEntry with
            {
                LastAccessTick = Environment.TickCount64,
                LocalDirWriteUtcTicks = localDirTicks
            };
            StoreEntry(baseKey, validDuration, refreshed);
            return;
        }

        // Respect shared host-wide 429/503 circuit breaker before sending any HTTP request
        if (_rateLimiter.IsBlocked(out TimeSpan blockedFor))
        {
            var limitedEntry = new TrackCacheEntry(
                [], 0, TrackStatus.RateLimited, Environment.TickCount64 + (long)blockedFor.TotalMilliseconds,
                priorFailures, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreActiveOnlyIfCurrent(baseKey, validDuration, limitedEntry);
            _logInfo?.Invoke($"LRCLIB lookup skipped for '{title}' (global cooldown {Math.Max(1, (int)Math.Ceiling(blockedFor.TotalSeconds))}s remaining).");
            return;
        }

        long startTick = Stopwatch.GetTimestamp();
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(_trackBudget);
        CancellationToken effectiveCt = budgetCts.Token;

        var ctx = AdaptiveQueryPlanner.CreateContext(title, artist, album, validDuration);
        var pool = new Dictionary<string, PooledCandidate>(StringComparer.Ordinal);
        var artistPlainPool = new Dictionary<string, PlainCandidate>(StringComparer.Ordinal);
        var coverOriginalPlainPool = new Dictionary<string, PlainCandidate>(StringComparer.Ordinal);
        var unlabeledCoverPlainPool = new Dictionary<string, PlainCandidate>(StringComparer.Ordinal);
        var seenQueries = new HashSet<string>(StringComparer.Ordinal);

        RejectionSummary? bestRejection = null;
        Exception? lastTransientError = null;
        HttpStatusCode? throttleStatus = null;
        long? throttleRetryAfterMs = null;
        bool sawInstrumental = false;
        int requestCount = 0;

        static void MergePlainPool(Dictionary<string, PlainCandidate> target, List<PlainCandidate> incoming)
        {
            foreach (var cand in incoming)
            {
                if (!target.TryGetValue(cand.PoolKey, out var existing) || cand.Score > existing.Score)
                    target[cand.PoolKey] = cand;
            }
        }

        static bool HasHighConfidenceWinner(Dictionary<string, PooledCandidate> candidates)
        {
            foreach (var c in candidates.Values)
            {
                if (c.Evaluation.Score >= 95.0 && (c.Evaluation.DurationDiffSeconds is null or <= 2.5))
                    return true;
            }

            return false;
        }

        try
        {
            async Task<QueryStepOutcome> ExecutePlanAsync(LookupPlan plan)
            {
                if (requestCount >= MaxRequestsPerTrack)
                    return QueryStepOutcome.BudgetExhausted;

                string dedupKey = BuildPlanDedupKey(plan);
                if (!seenQueries.Add(dedupKey))
                    return QueryStepOutcome.Skipped;

                effectiveCt.ThrowIfCancellationRequested();
                await _rateLimiter.WaitPacingAsync(effectiveCt);
                requestCount++;

                try
                {
                    var outcome = plan.Kind switch
                    {
                        LookupKind.ExactGet => await QueryExactGetAsync(plan, ctx, validDuration, effectiveCt),
                        LookupKind.StructuredSearch => await QueryStructuredSearchAsync(plan, ctx, validDuration, effectiveCt),
                        _ => await QueryBroadSearchAsync(plan, ctx, validDuration, effectiveCt)
                    };

                    _rateLimiter.RecordSuccess();

                    foreach (var accepted in outcome.Accepted)
                    {
                        if (!pool.TryGetValue(accepted.PoolKey, out var existing) || CompareCandidates(accepted, existing) > 0)
                            pool[accepted.PoolKey] = accepted;
                    }

                    if (outcome.BestRejection != null)
                        bestRejection = PickCloserRejection(bestRejection, outcome.BestRejection);

                    MergePlainPool(artistPlainPool, outcome.ArtistPlainCandidates);
                    MergePlainPool(coverOriginalPlainPool, outcome.CoverOriginalPlainCandidates);
                    MergePlainPool(unlabeledCoverPlainPool, outcome.UnlabeledCoverPlainCandidates);

                    if (outcome.SawInstrumental)
                    {
                        sawInstrumental = true;
                        if (plan.Kind == LookupKind.ExactGet && outcome.InstrumentalScore >= 75.0 && pool.Count == 0)
                            return QueryStepOutcome.ExactInstrumentalStop;
                    }

                    return pool.Count > 0 ? QueryStepOutcome.FoundWinner :
                           outcome.RawItemCount >= LrclibSearchCap ? QueryStepOutcome.SaturatedMiss :
                           outcome.RawItemCount == 0 ? QueryStepOutcome.EmptyMiss :
                           QueryStepOutcome.RejectedMiss;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (LrclibThrottleException ex)
                {
                    lastTransientError = ex;
                    throttleStatus = ex.StatusCode;
                    throttleRetryAfterMs = ex.RetryAfterMs;
                    return QueryStepOutcome.Throttled;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or ObjectDisposedException)
                {
                    lastTransientError = ex;
                    return QueryStepOutcome.TransientFailure;
                }
            }

            async Task ExecuteLookupStepsAsync()
            {
                bool splitReturnedEmpty = false;

                // Step 1: smart entry call (split title, exact album get, or direct structured search)
                var step1Result = await ExecutePlanAsync(ctx.PrimaryEntryPlan);
                if (ctx.PrimaryEntryPlan.IsSplitPrimary && step1Result == QueryStepOutcome.EmptyMiss)
                    splitReturnedEmpty = true;

                if (step1Result is QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                    return;

                // Quality-gated early stop: always stop on non-ExactGet winners or high-confidence ExactGet hits
                if (step1Result == QueryStepOutcome.FoundWinner &&
                    (ctx.PrimaryEntryPlan.Kind != LookupKind.ExactGet || HasHighConfidenceWinner(pool)))
                {
                    return;
                }

                // Step 2: escalate after ExactGet (miss or borderline hit) or saturated structured search
                if (ctx.PrimaryEntryPlan.Kind == LookupKind.ExactGet)
                {
                    var step2 = await ExecutePlanAsync(ctx.StructuredSearchPlan);
                    if (pool.Count > 0 || step2 == QueryStepOutcome.Throttled)
                        return;
                }
                else if (step1Result == QueryStepOutcome.SaturatedMiss && ctx.PrecisionGetNoAlbumPlan != null)
                {
                    var step2 = await ExecutePlanAsync(ctx.PrecisionGetNoAlbumPlan);
                    if (step2 is QueryStepOutcome.FoundWinner or QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                        return;
                }

                // Step 3 & 4: signal-driven alternate hypotheses, reserving 1 slot for broad fallback when applicable
                int broadReserve = ctx.BroadPlans.Count > 0 ? 1 : 0;

                foreach (var altPlan in ctx.AlternateStrictPlans)
                {
                    if (requestCount >= MaxRequestsPerTrack - broadReserve)
                        break;

                    if (altPlan.OnlyIfSplitEmpty && !splitReturnedEmpty)
                        continue;

                    // Skip cover-original plain fallback if we already found an artist-matched plain fallback
                    if (altPlan.PlainFallbackOnly && artistPlainPool.Count > 0)
                        continue;

                    var altOutcome = await ExecutePlanAsync(altPlan);
                    if (altPlan.IsSplitPrimary && altOutcome == QueryStepOutcome.EmptyMiss)
                        splitReturnedEmpty = true;

                    if (altOutcome is QueryStepOutcome.FoundWinner or QueryStepOutcome.ExactInstrumentalStop or QueryStepOutcome.Throttled)
                        return;
                }

                // Step 5: reserved high-confidence broad q= fallback (uses remaining budget up to hard cap 5)
                foreach (var broadPlan in ctx.BroadPlans)
                {
                    if (requestCount >= MaxRequestsPerTrack)
                        break;

                    var broadOutcome = await ExecutePlanAsync(broadPlan);
                    if (broadOutcome is QueryStepOutcome.FoundWinner or QueryStepOutcome.Throttled)
                        return;
                }
            }

            await ExecuteLookupStepsAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_cacheLock)
            {
                if (string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) &&
                    AreDurationsClose(_currentDuration, validDuration) &&
                    _currentEntry.Status == TrackStatus.Loading)
                {
                    _currentBaseKey = string.Empty;
                    _currentDuration = null;
                    _currentEntry = EmptyInitialEntry;
                }
            }
            throw;
        }
        catch (OperationCanceledException)
        {
            lastTransientError ??= new TimeoutException($"LRCLIB track lookup exceeded {_trackBudget.TotalSeconds:0.#}s budget.");
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        long elapsedMs = (long)Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;

        if (pool.Count > 0)
        {
            var ranked = pool.Values.ToList();
            ranked.Sort((a, b) => CompareCandidates(b, a));

            var topCandidates = ranked
                .Take(MaxRetainedCandidates)
                .Select(c => new LyricMatchCandidate(
                    c.LrclibId,
                    c.Title,
                    c.Artist,
                    c.Album,
                    c.DurationSeconds,
                    c.Evaluation.Score,
                    c.StepLabel,
                    c.Lines))
                .ToList();

            var winner = topCandidates[0];
            var foundEntry = new TrackCacheEntry(
                topCandidates, 0, TrackStatus.Found, 0, 0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false,
                LocalDirWriteUtcTicks: localDirTicks);
            StoreEntry(baseKey, validDuration, foundEntry);

            _logInfo?.Invoke(
                $"Loaded {winner.Lines.Count} synced line(s) for '{title}' -> '{winner.Title}' by '{winner.Artist}' " +
                $"(score={winner.Score:0.0}, step={winner.StepLabel}, calls={requestCount}, {elapsedMs}ms, altMatches={Math.Max(0, topCandidates.Count - 1)}{(isEnrichmentRetry ? ", enriched" : string.Empty)}).");
            return;
        }

        if (throttleStatus.HasValue)
        {
            long backoffMs = _rateLimiter.RecordThrottle(throttleStatus.Value, throttleRetryAfterMs);
            int failureCount = Math.Min(priorFailures + 1, 10);
            var limitedEntry = new TrackCacheEntry(
                [], 0, TrackStatus.RateLimited, Environment.TickCount64 + backoffMs,
                failureCount, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, limitedEntry);

            _logWarn?.Invoke(
                lastTransientError ?? new HttpRequestException($"LRCLIB returned HTTP {(int)throttleStatus.Value}."),
                $"LRCLIB throttled ({(int)throttleStatus.Value}) on '{title}'; global cooldown {Math.Max(1, backoffMs / 1000)}s (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        if (lastTransientError != null)
        {
            int failureCount = Math.Min(priorFailures + 1, 10);
            long backoffMs = Math.Min(120_000L, 15_000L * (1L << Math.Min(failureCount - 1, 3)));
            var retryEntry = new TrackCacheEntry(
                [], 0, TrackStatus.TransientError, Environment.TickCount64 + backoffMs,
                failureCount, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false);
            StoreEntry(baseKey, validDuration, retryEntry);
            _logWarn?.Invoke(
                lastTransientError,
                $"LRCLIB lookup failed for '{title}'; retrying in {Math.Max(1, backoffMs / 1000)}s (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        if (sawInstrumental)
        {
            var instEntry = new TrackCacheEntry(
                [], 0, TrackStatus.Instrumental, Environment.TickCount64 + MissCacheTtlMs,
                0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, false,
                LocalDirWriteUtcTicks: localDirTicks);
            StoreEntry(baseKey, validDuration, instEntry);
            _logInfo?.Invoke($"Track '{title}' by '{artist}' marked instrumental on LRCLIB (calls={requestCount}, {elapsedMs}ms).");
            return;
        }

        Dictionary<string, PlainCandidate>? chosenPlainPool =
            artistPlainPool.Count > 0 ? artistPlainPool :
            coverOriginalPlainPool.Count > 0 ? coverOriginalPlainPool :
            unlabeledCoverPlainPool.Count > 0 ? unlabeledCoverPlainPool :
            null;

        if (chosenPlainPool != null)
        {
            var rankedPlain = chosenPlainPool.Values
                .OrderByDescending(static p => p.Score)
                .Take(MaxRetainedCandidates)
                .Select(p => new PlainLyricMatch(
                    p.Title,
                    p.Artist,
                    p.Lines.Select(static l => l.Text).ToList(),
                    PlainLyricsPacer.BuildEstimatedStartSeconds(p.Lines, validDuration ?? p.DurationSeconds),
                    p.IsUnverifiedTitleOnly,
                    p.Score))
                .ToList();

            var topPlain = rankedPlain[0];
            bool allowPlainAlbumRetry = ctx.CouldUseAlbumGet;
            var plainEntry = new TrackCacheEntry(
                [], 0, TrackStatus.PlainLyrics, Environment.TickCount64 + MissCacheTtlMs,
                0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, allowPlainAlbumRetry,
                rankedPlain, 0, 0, localDirTicks);
            StoreEntry(baseKey, validDuration, plainEntry);
            _logInfo?.Invoke(
                $"Loaded {topPlain.Lines.Count} unsynced plain lyric line(s) for '{title}' -> '{topPlain.Title}' by '{topPlain.Artist}' " +
                $"(score={topPlain.Score:0.0}, mode={(topPlain.IsUnverifiedTitleOnly ? "title-only-cover" : "plain")}, calls={requestCount}, {elapsedMs}ms, altMatches={Math.Max(0, rankedPlain.Count - 1)}).");
            return;
        }

        bool allowAlbumEnrichmentRetry = ctx.CouldUseAlbumGet ||
            (bestRejection?.Reason.StartsWith("below_", StringComparison.Ordinal) == true);
        var missEntry = new TrackCacheEntry(
            [], 0, TrackStatus.NotFound, Environment.TickCount64 + MissCacheTtlMs,
            0, hasAlbum, hasDuration, enrichmentRetried, Environment.TickCount64, allowAlbumEnrichmentRetry,
            LocalDirWriteUtcTicks: localDirTicks);
        StoreEntry(baseKey, validDuration, missEntry);

        string rejectInfo = bestRejection == null
            ? "no_candidates"
            : $"best_rejected='{bestRejection.Title}' by '{bestRejection.Artist}' reason={bestRejection.Reason}";
        _logInfo?.Invoke(
            $"No reliable synced lyrics for '{title}' by '{artist}' (calls={requestCount}, {elapsedMs}ms, {rejectInfo}).");
    }

    public LyricWindow GetWindowAt(double currentTimeSeconds, bool autoScrollPlain = true, bool showPlainLyrics = true)
    {
        double time = double.IsFinite(currentTimeSeconds) ? Math.Max(0, currentTimeSeconds) : 0;

        TrackCacheEntry entry;
        lock (_cacheLock)
        {
            _lastObservedTimeSeconds = time;
            entry = _currentEntry;
        }

        var activeLines = entry.ActiveLines;
        if (activeLines.Count == 0)
        {
            var activePlain = entry.ActivePlain;
            if (showPlainLyrics && entry.Status == TrackStatus.PlainLyrics && activePlain != null && activePlain.Lines.Count > 0)
            {
                var lines = activePlain.Lines;
                if (autoScrollPlain && activePlain.EstimatedStartSeconds is { Count: > 0 } starts)
                {
                    int estimatedIdx = PlainLyricsPacer.FindActiveLineIndex(starts, time);
                    if (estimatedIdx < 0 && entry.PlainLineBias == 0)
                        return new LyricWindow(string.Empty, "♪ ...", lines[0]);

                    int idx = Math.Clamp(Math.Max(0, estimatedIdx) + entry.PlainLineBias, 0, lines.Count - 1);
                    string pPrev = idx > 0 ? lines[idx - 1] : string.Empty;
                    string pCurr = lines[idx];
                    string pNext = idx + 1 < lines.Count ? lines[idx + 1] : string.Empty;
                    return new LyricWindow(pPrev, pCurr, pNext);
                }

                int plainIdx = Math.Clamp(entry.PlainLineIndex, 0, lines.Count - 1);
                string plainPrev = plainIdx > 0 ? lines[plainIdx - 1] : string.Empty;
                string plainCurr = lines[plainIdx];
                string plainNext = plainIdx + 1 < lines.Count ? lines[plainIdx + 1] : string.Empty;
                return new LyricWindow(plainPrev, plainCurr, plainNext);
            }

            string message = entry.Status switch
            {
                TrackStatus.Loading => "Loading lyrics...",
                TrackStatus.Instrumental => "♪ Instrumental",
                TrackStatus.RateLimited => "Lyrics rate-limited - retrying...",
                TrackStatus.TransientError => "Lyrics unavailable - retrying...",
                _ => "No synced lyrics found"
            };
            return new LyricWindow(string.Empty, message, string.Empty);
        }

        int lo = 0;
        int hi = activeLines.Count - 1;
        int activeIndex = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (activeLines[mid].TimeSeconds <= time)
            {
                activeIndex = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (activeIndex == -1)
            return new LyricWindow(string.Empty, "♪ ...", activeLines[0].Text);

        string prev = string.Empty;
        for (int i = activeIndex - 1; i >= 0; i--)
        {
            if (activeLines[i].Text.Length > 0)
            {
                prev = activeLines[i].Text;
                break;
            }
        }

        string curr = activeLines[activeIndex].Text;

        string next = string.Empty;
        for (int i = activeIndex + 1; i < activeLines.Count; i++)
        {
            if (activeLines[i].Text.Length > 0)
            {
                next = activeLines[i].Text;
                break;
            }
        }

        return new LyricWindow(prev, curr, next);
    }

    private async Task<QueryOutcome> QueryExactGetAsync(
        LookupPlan plan,
        PlanningContext ctx,
        double? durationSeconds,
        CancellationToken ct)
    {
        var queryParts = new List<string>
        {
            $"track_name={Uri.EscapeDataString(plan.QueryTitle)}",
            $"artist_name={Uri.EscapeDataString(plan.QueryArtist)}"
        };

        if (!string.IsNullOrWhiteSpace(plan.QueryAlbum))
            queryParts.Add($"album_name={Uri.EscapeDataString(plan.QueryAlbum)}");

        if (durationSeconds is > 1.0 && double.IsFinite(durationSeconds.Value))
            queryParts.Add($"duration={((int)Math.Round(durationSeconds.Value)).ToString(CultureInfo.InvariantCulture)}");

        string url = $"https://lrclib.net/api/get?{string.Join("&", queryParts)}";
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryOutcome.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await PluginSettingsHelper.ReadBoundedStringAsync(resp.Content, MaxHttpResponseBytes, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return QueryOutcome.Empty;

        var accepted = new List<PooledCandidate>(1);
        var artistPlain = new List<PlainCandidate>();
        var coverOriginalPlain = new List<PlainCandidate>();
        var unlabeledCoverPlain = new List<PlainCandidate>();
        RejectionSummary? rejection = null;
        bool sawInst = false;
        double instScore = 0.0;

        EvaluateItem(doc.RootElement, plan, ctx, durationSeconds, accepted, artistPlain, coverOriginalPlain, unlabeledCoverPlain, ref rejection, ref sawInst, ref instScore);
        return new QueryOutcome(1, accepted, rejection, artistPlain, coverOriginalPlain, unlabeledCoverPlain, sawInst, instScore);
    }

    private Task<QueryOutcome> QueryStructuredSearchAsync(
        LookupPlan plan,
        PlanningContext ctx,
        double? durationSeconds,
        CancellationToken ct)
    {
        var queryParts = new List<string> { $"track_name={Uri.EscapeDataString(plan.QueryTitle)}" };
        if (!string.IsNullOrWhiteSpace(plan.QueryArtist))
            queryParts.Add($"artist_name={Uri.EscapeDataString(plan.QueryArtist)}");

        string url = $"https://lrclib.net/api/search?{string.Join("&", queryParts)}";
        return QuerySearchArrayAsync(url, plan, ctx, durationSeconds, ct);
    }

    private Task<QueryOutcome> QueryBroadSearchAsync(
        LookupPlan plan,
        PlanningContext ctx,
        double? durationSeconds,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(plan.BroadQuery)}";
        return QuerySearchArrayAsync(url, plan, ctx, durationSeconds, ct);
    }

    private async Task<QueryOutcome> QuerySearchArrayAsync(
        string url,
        LookupPlan plan,
        PlanningContext ctx,
        double? durationSeconds,
        CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new LrclibThrottleException(resp.StatusCode, ParseRetryAfterMs(resp));

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            return QueryOutcome.Empty;

        resp.EnsureSuccessStatusCode();

        string json = await PluginSettingsHelper.ReadBoundedStringAsync(resp.Content, MaxHttpResponseBytes, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return QueryOutcome.Empty;

        int rawCount = 0;
        var accepted = new List<PooledCandidate>();
        var artistPlain = new List<PlainCandidate>();
        var coverOriginalPlain = new List<PlainCandidate>();
        var unlabeledCoverPlain = new List<PlainCandidate>();
        RejectionSummary? rejection = null;
        bool sawInst = false;
        double instScore = 0.0;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            rawCount++;
            EvaluateItem(item, plan, ctx, durationSeconds, accepted, artistPlain, coverOriginalPlain, unlabeledCoverPlain, ref rejection, ref sawInst, ref instScore);
        }

        return new QueryOutcome(rawCount, accepted, rejection, artistPlain, coverOriginalPlain, unlabeledCoverPlain, sawInst, instScore);
    }

    private static void EvaluateItem(
        JsonElement item,
        LookupPlan plan,
        PlanningContext ctx,
        double? durationSeconds,
        List<PooledCandidate> accepted,
        List<PlainCandidate> artistPlain,
        List<PlainCandidate> coverOriginalPlain,
        List<PlainCandidate> unlabeledCoverPlain,
        ref RejectionSummary? bestRejection,
        ref bool sawInstrumental,
        ref double bestInstrumentalScore)
    {
        long? id = GetInt64Property(item, "id");
        string candidateTitle = GetStringProperty(item, "trackName");
        string candidateArtist = GetStringProperty(item, "artistName");
        string candidateAlbum = GetStringProperty(item, "albumName");
        double? candidateDuration = GetDoubleProperty(item, "duration");
        bool isInstrumental = item.TryGetProperty("instrumental", out var instProp) && instProp.ValueKind == JsonValueKind.True;
        string lrc = GetStringProperty(item, "syncedLyrics");
        string plainRaw = GetStringProperty(item, "plainLyrics");

        List<LyricLine> parsedLines = [];
        string? lrcRejection = null;
        if (!string.IsNullOrWhiteSpace(lrc))
        {
            (parsedLines, lrcRejection) = LrcQualityValidator.ParseAndValidate(lrc, durationSeconds ?? candidateDuration);
        }

        bool hasSyncedLyrics = parsedLines.Count > 0;
        bool isBroad = plan.Kind == LookupKind.BroadSearch;

        string poolKey = id.HasValue
            ? $"id:{id.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"{MetadataNormalizer.NormalizeComparison(candidateTitle)}|{MetadataNormalizer.NormalizeComparison(candidateArtist)}|{MetadataNormalizer.NormalizeComparison(candidateAlbum)}|{(candidateDuration.HasValue ? ((int)Math.Round(candidateDuration.Value)).ToString(CultureInfo.InvariantCulture) : "unk")}";

        List<PlainLyricLine>? cachedPlainLines = null;
        List<PlainLyricLine> GetAvailablePlainLines()
        {
            if (cachedPlainLines != null)
                return cachedPlainLines;

            if (!string.IsNullOrWhiteSpace(plainRaw))
            {
                var fromPlain = PlainLyricsPacer.ParsePlainLines(plainRaw);
                if (fromPlain.Count >= 2)
                {
                    cachedPlainLines = fromPlain;
                    return cachedPlainLines;
                }
            }

            if (hasSyncedLyrics)
            {
                var fromLrc = PlainLyricsPacer.ExtractPlainLinesFromLrc(lrc, durationSeconds ?? candidateDuration);
                if (fromLrc.Count >= 2)
                {
                    cachedPlainLines = fromLrc;
                    return cachedPlainLines;
                }
            }

            cachedPlainLines = [];
            return cachedPlainLines;
        }

        // Labeled cover original-artist query: only populates coverOriginalPlain (never hijacks synced lyrics)
        if (plan.PlainFallbackOnly)
        {
            if (!isInstrumental)
            {
                var coverLines = GetAvailablePlainLines();
                if (coverLines.Count >= 2)
                {
                    var coverEval = LyricMatcher.EvaluateStrictCandidate(
                        plan.TargetTitle,
                        plan.TargetArtist,
                        plan.TargetAlbum,
                        queryDurationSeconds: null,
                        candidateTitle,
                        candidateArtist,
                        candidateAlbum,
                        candidateDuration,
                        hasSyncedLyrics: false,
                        isInstrumental: false,
                        lineCount: coverLines.Count,
                        plan.TargetTitle);

                    if (coverEval.IsAccepted(LyricMatcher.MinAcceptedScore))
                    {
                        coverOriginalPlain.Add(new PlainCandidate(
                            poolKey,
                            coverEval.Score,
                            candidateTitle,
                            candidateArtist,
                            candidateDuration,
                            coverLines,
                            IsUnverifiedTitleOnly: false));
                    }
                }
            }

            return;
        }

        // Helper to collect cover / title-only plain fallback candidates when artist match fails
        void TryCollectCoverOrTitleOnlyPlainFallback()
        {
            if (isInstrumental)
                return;

            var fallbackLines = GetAvailablePlainLines();
            if (fallbackLines.Count < 2)
                return;

            var titleOnlyEval = LyricMatcher.EvaluateTitleOnlyPlainCandidate(
                plan.TargetTitle,
                durationSeconds,
                candidateTitle,
                candidateArtist,
                candidateDuration,
                isInstrumental,
                fallbackLines.Count,
                allowShortTitle: ctx.HasCoverTag,
                plan.VersionTagTitle);

            if (!titleOnlyEval.IsAccepted(60.0))
                return;

            if (ctx.HasCoverTag)
            {
                coverOriginalPlain.Add(new PlainCandidate(
                    poolKey,
                    titleOnlyEval.Score,
                    candidateTitle,
                    candidateArtist,
                    candidateDuration,
                    fallbackLines,
                    IsUnverifiedTitleOnly: string.IsNullOrWhiteSpace(ctx.CoverOriginalArtist)));
            }
            else
            {
                unlabeledCoverPlain.Add(new PlainCandidate(
                    poolKey,
                    titleOnlyEval.Score,
                    candidateTitle,
                    candidateArtist,
                    candidateDuration,
                    fallbackLines,
                    IsUnverifiedTitleOnly: true));
            }
        }

        if (!hasSyncedLyrics && !isInstrumental)
        {
            if (!isBroad && !string.IsNullOrWhiteSpace(plainRaw))
            {
                var plainLines = GetAvailablePlainLines();
                if (plainLines.Count >= 2)
                {
                    var plainEval = LyricMatcher.EvaluateStrictCandidate(
                        plan.TargetTitle,
                        plan.TargetArtist,
                        plan.TargetAlbum,
                        durationSeconds,
                        candidateTitle,
                        candidateArtist,
                        candidateAlbum,
                        candidateDuration,
                        hasSyncedLyrics: false,
                        isInstrumental: false,
                        lineCount: plainLines.Count,
                        plan.VersionTagTitle);

                    if (plainEval.IsAccepted(LyricMatcher.MinAcceptedScore))
                    {
                        artistPlain.Add(new PlainCandidate(
                            poolKey,
                            plainEval.Score,
                            candidateTitle,
                            candidateArtist,
                            candidateDuration,
                            plainLines,
                            IsUnverifiedTitleOnly: false));
                    }
                    else
                    {
                        TryCollectCoverOrTitleOnlyPlainFallback();
                    }
                }
            }
            else if (isBroad)
            {
                TryCollectCoverOrTitleOnlyPlainFallback();
            }

            string reason = lrcRejection ?? (string.IsNullOrWhiteSpace(lrc) ? "plain_only" : "invalid_lrc");
            bestRejection = PickCloserRejection(bestRejection, new RejectionSummary(candidateTitle, candidateArtist, reason, 1));
            return;
        }

        if (isBroad && !hasSyncedLyrics)
            return;

        int nonEmptyLineCount = parsedLines.Count(static l => l.Text.Length > 0);
        CandidateEvaluation eval = isBroad
            ? LyricMatcher.EvaluateBroadCandidate(
                plan.TargetTitle,
                plan.TargetArtist,
                plan.TargetAlbum,
                durationSeconds,
                candidateTitle,
                candidateArtist,
                candidateAlbum,
                candidateDuration,
                hasSyncedLyrics,
                isInstrumental,
                nonEmptyLineCount,
                plan.VersionTagTitle)
            : LyricMatcher.EvaluateStrictCandidate(
                plan.TargetTitle,
                plan.TargetArtist,
                plan.TargetAlbum,
                durationSeconds,
                candidateTitle,
                candidateArtist,
                candidateAlbum,
                candidateDuration,
                hasSyncedLyrics,
                isInstrumental,
                nonEmptyLineCount,
                plan.VersionTagTitle);

        double minScore = isBroad ? LyricMatcher.MinBroadAcceptedScore : LyricMatcher.MinAcceptedScore;
        if (!eval.IsAccepted(minScore))
        {
            // Keep large duration gaps from unrelated artists from hiding closer near-miss diagnostics
            int priority = eval.RejectionReason.StartsWith("below_", StringComparison.Ordinal) ? 5
                         : eval.RejectionReason.StartsWith("version_mismatch", StringComparison.Ordinal) ? 4
                         : eval.RejectionReason.StartsWith("duration_diff", StringComparison.Ordinal) &&
                           (eval.DurationDiffSeconds is null || eval.DurationDiffSeconds <= 20.0) ? 4
                         : eval.RejectionReason.StartsWith("low_artist_sim", StringComparison.Ordinal) ? 3
                         : eval.RejectionReason.StartsWith("broad_confidence", StringComparison.Ordinal) ? 3
                         : eval.RejectionReason.StartsWith("duration_diff", StringComparison.Ordinal) ? 2
                         : 1;
            bestRejection = PickCloserRejection(bestRejection, new RejectionSummary(candidateTitle, candidateArtist, eval.RejectionReason, priority));

            // If synced match failed due to artist/cover mismatch, still offer the song's plain text as cover fallback
            if (hasSyncedLyrics &&
                (eval.RejectionReason.StartsWith("low_artist_sim", StringComparison.Ordinal) ||
                 eval.RejectionReason.StartsWith("broad_confidence", StringComparison.Ordinal) ||
                 eval.RejectionReason.StartsWith("duration_diff", StringComparison.Ordinal) ||
                 string.Equals(eval.RejectionReason, "version_mismatch:cover", StringComparison.Ordinal)))
            {
                TryCollectCoverOrTitleOnlyPlainFallback();
            }

            return;
        }

        if (hasSyncedLyrics)
        {
            accepted.Add(new PooledCandidate(poolKey, id, candidateTitle, candidateArtist, candidateAlbum, candidateDuration, parsedLines, plan.Label, eval));
        }
        else if (isInstrumental)
        {
            sawInstrumental = true;
            if (eval.Score > bestInstrumentalScore)
                bestInstrumentalScore = eval.Score;
        }
    }

    private static int CompareCandidates(PooledCandidate a, PooledCandidate b)
    {
        // Banded comparison keeps strict weak ordering so List<T>.Sort stays transitive
        long scoreBandA = (long)Math.Floor(a.Evaluation.Score / 1.5);
        long scoreBandB = (long)Math.Floor(b.Evaluation.Score / 1.5);
        if (scoreBandA != scoreBandB)
            return scoreBandA.CompareTo(scoreBandB);

        if (a.Evaluation.AlbumMatched != b.Evaluation.AlbumMatched)
            return a.Evaluation.AlbumMatched ? 1 : -1;

        double durA = a.Evaluation.DurationDiffSeconds ?? double.MaxValue;
        double durB = b.Evaluation.DurationDiffSeconds ?? double.MaxValue;
        long durBandA = durA < double.MaxValue ? (long)Math.Round(durA * 2.0) : long.MaxValue;
        long durBandB = durB < double.MaxValue ? (long)Math.Round(durB * 2.0) : long.MaxValue;
        if (durBandA != durBandB)
            return durBandB.CompareTo(durBandA); // smaller duration difference wins

        if (a.Evaluation.LineCount != b.Evaluation.LineCount)
            return a.Evaluation.LineCount.CompareTo(b.Evaluation.LineCount);

        int exactDurCmp = durB.CompareTo(durA); // smaller duration difference wins
        if (exactDurCmp != 0)
            return exactDurCmp;

        return a.Evaluation.Score.CompareTo(b.Evaluation.Score);
    }

    private static RejectionSummary PickCloserRejection(RejectionSummary? current, RejectionSummary incoming)
        => current == null || incoming.Priority > current.Priority ? incoming : current;

    private static string BuildBaseCacheKey(string rawTitle, string rawArtist)
    {
        string normTitle = MetadataNormalizer.NormalizeComparison(rawTitle);
        if (normTitle.Length == 0)
            return string.Empty;

        string normArtist = MetadataNormalizer.NormalizeComparison(rawArtist);
        return $"{normArtist}|{normTitle}";
    }

    private static string BuildPlanDedupKey(LookupPlan plan)
        => $"{plan.Kind}|{MetadataNormalizer.NormalizeComparison(plan.QueryTitle)}|{MetadataNormalizer.NormalizeComparison(plan.QueryArtist)}|{MetadataNormalizer.NormalizeComparison(plan.QueryAlbum)}|{MetadataNormalizer.NormalizeComparison(plan.BroadQuery)}";

    private static bool AreDurationsClose(double? a, double? b)
    {
        if (!a.HasValue && !b.HasValue)
            return true;

        if (!a.HasValue || !b.HasValue)
            return false;

        return Math.Abs(a.Value - b.Value) <= DurationCacheToleranceSeconds;
    }

    private bool TryFindBucketLocked(string baseKey, double? durationSeconds, out CacheBucket match)
    {
        match = null!;
        if (!_cache.TryGetValue(baseKey, out var buckets) || buckets.Count == 0)
            return false;

        CacheBucket? best = null;
        double bestDiff = double.MaxValue;
        CacheBucket? nullDurationBucket = null;

        foreach (var bucket in buckets)
        {
            if (AreDurationsClose(bucket.DurationSeconds, durationSeconds))
            {
                double diff = (bucket.DurationSeconds.HasValue && durationSeconds.HasValue)
                    ? Math.Abs(bucket.DurationSeconds.Value - durationSeconds.Value)
                    : 0.0;
                if (best == null || diff < bestDiff)
                {
                    best = bucket;
                    bestDiff = diff;
                }
            }
            else if (!bucket.DurationSeconds.HasValue)
            {
                nullDurationBucket = bucket;
            }
        }

        if (best != null)
        {
            match = best;
            return true;
        }

        // Reconcile a null-duration bucket when duration arrives late, avoiding duplicate buckets
        if (durationSeconds.HasValue &&
            nullDurationBucket != null &&
            IsNullDurationBucketCompatible(nullDurationBucket.Entry, durationSeconds.Value))
        {
            match = nullDurationBucket;
            return true;
        }

        // Reuse the active or sole duration-anchored bucket if duration transiently wobbles to null
        if (!durationSeconds.HasValue)
        {
            if (buckets.Count == 1)
            {
                match = buckets[0];
                return true;
            }

            if (string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) && _currentDuration.HasValue)
            {
                foreach (var bucket in buckets)
                {
                    if (AreDurationsClose(bucket.DurationSeconds, _currentDuration))
                    {
                        match = bucket;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsNullDurationBucketCompatible(TrackCacheEntry entry, double incomingDurationSeconds)
    {
        if (entry.Status != TrackStatus.Found || entry.Candidates.Count == 0)
            return true;

        int idx = entry.SelectedIndex >= 0 && entry.SelectedIndex < entry.Candidates.Count
            ? entry.SelectedIndex
            : 0;
        double? candidateDuration = entry.Candidates[idx].DurationSeconds;
        return !candidateDuration.HasValue ||
               Math.Abs(candidateDuration.Value - incomingDurationSeconds) <= LyricMatcher.MaxDurationDiffSeconds;
    }

    private static bool IsBucketFreshLocked(TrackCacheEntry entry, bool hasAlbum, bool hasDuration, long now, long localDirTicks)
    {
        if (localDirTicks > entry.LocalDirWriteUtcTicks)
            return false;

        if (entry.Status == TrackStatus.Found)
            return true;

        if (now >= entry.ExpiresOrRetryAtTick)
            return false;

        bool albumEnriched = !entry.HadAlbum && hasAlbum && entry.AllowAlbumEnrichmentRetry;
        bool durationEnriched = !entry.HadDuration && hasDuration;
        if (entry.Status is TrackStatus.NotFound or TrackStatus.PlainLyrics && !entry.EnrichmentRetried && (albumEnriched || durationEnriched))
        {
            return false;
        }

        return entry.Status is TrackStatus.NotFound or TrackStatus.PlainLyrics or TrackStatus.Instrumental or TrackStatus.TransientError or TrackStatus.RateLimited;
    }

    private void StoreActiveOnlyIfCurrent(string baseKey, double? durationSeconds, TrackCacheEntry entry)
    {
        lock (_cacheLock)
        {
            if (string.Equals(_currentBaseKey, baseKey, StringComparison.Ordinal) &&
                AreDurationsClose(_currentDuration, durationSeconds))
            {
                _currentEntry = entry;
            }
        }
    }

    private void StoreEntry(string baseKey, double? durationSeconds, TrackCacheEntry entry)
    {
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(baseKey, out var buckets))
            {
                buckets = [];
                _cache[baseKey] = buckets;
            }

            CacheBucket? existing = null;
            CacheBucket? nullDurationBucket = null;
            foreach (var b in buckets)
            {
                if (AreDurationsClose(b.DurationSeconds, durationSeconds))
                {
                    existing = b;
                    break;
                }

                if (!b.DurationSeconds.HasValue)
                    nullDurationBucket = b;
            }

            if (existing == null &&
                durationSeconds.HasValue &&
                nullDurationBucket != null &&
                IsNullDurationBucketCompatible(nullDurationBucket.Entry, durationSeconds.Value))
            {
                existing = nullDurationBucket;
            }

            double? storedDuration;
            if (existing != null)
            {
                existing.DurationSeconds ??= durationSeconds;
                existing.Entry = entry;
                TouchBucketLocked(existing);
                storedDuration = existing.DurationSeconds;
            }
            else
            {
                var added = new CacheBucket(baseKey, durationSeconds, entry);
                buckets.Add(added);
                added.LruNode = _lru.AddLast(added);
                storedDuration = durationSeconds;
            }

            _currentBaseKey = baseKey;
            _currentDuration = storedDuration;
            _currentEntry = entry;

            EvictOldestIfNeededLocked(baseKey);
        }
    }

    private void UpdateActiveBucketLocked(string baseKey, double? durationSeconds, TrackCacheEntry updated)
    {
        if (baseKey.Length == 0)
            return;

        if (TryFindBucketLocked(baseKey, durationSeconds, out var bucket))
        {
            bucket.Entry = updated;
            TouchBucketLocked(bucket);
        }
    }

    private void TouchBucketLocked(CacheBucket bucket)
    {
        if (bucket.LruNode != null)
        {
            _lru.Remove(bucket.LruNode);
            _lru.AddLast(bucket.LruNode);
        }
        else
        {
            bucket.LruNode = _lru.AddLast(bucket);
        }
    }

    private void EvictOldestIfNeededLocked(string protectedKey)
    {
        while (_lru.Count > MaxCacheEntries)
        {
            var node = _lru.First;
            while (node != null)
            {
                var bucket = node.Value;
                bool protect = string.Equals(bucket.BaseKey, protectedKey, StringComparison.Ordinal) &&
                               _cache.TryGetValue(bucket.BaseKey, out var list) &&
                               list.Count == 1;
                if (!protect)
                    break;

                node = node.Next;
            }

            if (node == null)
                break;

            var oldestBucket = node.Value;
            _lru.Remove(node);
            oldestBucket.LruNode = null;

            if (_cache.TryGetValue(oldestBucket.BaseKey, out var targetList))
            {
                targetList.Remove(oldestBucket);
                if (targetList.Count == 0)
                    _cache.Remove(oldestBucket.BaseKey);
            }
        }
    }

    private static long? ParseRetryAfterMs(HttpResponseMessage resp)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter == null)
            return null;

        if (retryAfter.Delta.HasValue)
            return (long)Math.Max(0, retryAfter.Delta.Value.TotalMilliseconds);

        if (retryAfter.Date.HasValue)
            return (long)Math.Max(0, (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds);

        return null;
    }

    private static string GetStringProperty(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static double? GetDoubleProperty(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) &&
           prop.ValueKind == JsonValueKind.Number &&
           prop.TryGetDouble(out double value) &&
           double.IsFinite(value)
            ? value
            : null;

    private static long? GetInt64Property(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) &&
           prop.ValueKind == JsonValueKind.Number &&
           prop.TryGetInt64(out long value)
            ? value
            : null;

    private static string BuildPluginUserAgent()
        => $"YtmSyncedLyrics/{PluginSettingsHelper.ResolveAppVersion()} (https://github.com/ShimonTu/YtmSyncedLyrics)";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _http.Dispose();
    }

    private enum TrackStatus
    {
        Loading,
        Found,
        PlainLyrics,
        NotFound,
        Instrumental,
        TransientError,
        RateLimited
    }

    private enum QueryStepOutcome
    {
        Skipped,
        BudgetExhausted,
        FoundWinner,
        ExactInstrumentalStop,
        SaturatedMiss,
        EmptyMiss,
        RejectedMiss,
        TransientFailure,
        Throttled
    }

    private sealed record PooledCandidate(
        string PoolKey,
        long? LrclibId,
        string Title,
        string Artist,
        string Album,
        double? DurationSeconds,
        List<LyricLine> Lines,
        string StepLabel,
        CandidateEvaluation Evaluation
    );

    private sealed record RejectionSummary(
        string Title,
        string Artist,
        string Reason,
        int Priority
    );

    private sealed record PlainCandidate(
        string PoolKey,
        double Score,
        string Title,
        string Artist,
        double? DurationSeconds,
        IReadOnlyList<PlainLyricLine> Lines,
        bool IsUnverifiedTitleOnly
    );

    private sealed record QueryOutcome(
        int RawItemCount,
        List<PooledCandidate> Accepted,
        RejectionSummary? BestRejection,
        List<PlainCandidate> ArtistPlainCandidates,
        List<PlainCandidate> CoverOriginalPlainCandidates,
        List<PlainCandidate> UnlabeledCoverPlainCandidates,
        bool SawInstrumental,
        double InstrumentalScore)
    {
        public static readonly QueryOutcome Empty = new(0, [], null, [], [], [], false, 0.0);
    }

    private sealed class CacheBucket(string baseKey, double? durationSeconds, TrackCacheEntry entry)
    {
        public string BaseKey { get; } = baseKey;
        public double? DurationSeconds { get; set; } = durationSeconds;
        public TrackCacheEntry Entry { get; set; } = entry;
        public LinkedListNode<CacheBucket>? LruNode { get; set; }
    }

    private sealed record TrackCacheEntry(
        IReadOnlyList<LyricMatchCandidate> Candidates,
        int SelectedIndex,
        TrackStatus Status,
        long ExpiresOrRetryAtTick,
        int FailureCount,
        bool HadAlbum,
        bool HadDuration,
        bool EnrichmentRetried,
        long LastAccessTick,
        bool AllowAlbumEnrichmentRetry,
        IReadOnlyList<PlainLyricMatch>? PlainCandidatesArg = null,
        int PlainLineIndex = 0,
        int PlainLineBias = 0,
        long LocalDirWriteUtcTicks = 0)
    {
        public IReadOnlyList<PlainLyricMatch> PlainCandidates => PlainCandidatesArg ?? [];

        public PlainLyricMatch? ActivePlain
            => PlainCandidates.Count > 0 && SelectedIndex >= 0 && SelectedIndex < PlainCandidates.Count
                ? PlainCandidates[SelectedIndex]
                : null;

        public IReadOnlyList<LyricLine> ActiveLines
            => Candidates.Count > 0 && SelectedIndex >= 0 && SelectedIndex < Candidates.Count
                ? Candidates[SelectedIndex].Lines
                : [];
    }

    private sealed class LrclibThrottleException(HttpStatusCode statusCode, long? retryAfterMs)
        : HttpRequestException($"LRCLIB returned HTTP {(int)statusCode}.", null, statusCode)
    {
        public long? RetryAfterMs { get; } = retryAfterMs;
    }
}
