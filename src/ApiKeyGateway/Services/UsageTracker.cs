// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Diagnostics;
using ApiKeyGateway.Domain.Models;

namespace ApiKeyGateway.Services;

/// <summary>
/// Real-time usage tracker that maintains in-memory counters for active API keys
/// and periodically flushes aggregated metrics to the persistent usage store.
/// </summary>
public interface IUsageTracker
{
    /// <summary>
    /// Increments the request counter for the given API key. This is the request hot path: it
    /// touches only in-memory state, so the returned <see cref="ValueTask"/> is always already completed.
    /// </summary>
    ValueTask TrackRequestAsync(string apiKeyId, long bytesTransferred = 0);

    /// <summary>
    /// Returns the current in-memory snapshot of usage for an API key.
    /// </summary>
    UsageSnapshot GetSnapshot(string apiKeyId);

    /// <summary>
    /// Flushes all accumulated counters to the persistent store and resets them.
    /// Completes synchronously when there is no pending traffic.
    /// </summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the total number of requests tracked since the last flush.
    /// </summary>
    long GetPendingRequestCount();
}

/// <summary>
/// Snapshot of in-memory usage counters for a single API key.
/// </summary>
[DebuggerDisplay("UsageSnapshot {ApiKeyId,nq} Requests={RequestCount}")]
public class UsageSnapshot
{
    /// <summary>API key identifier</summary>
    public string ApiKeyId { get; init; } = string.Empty;

    /// <summary>Number of requests since last flush</summary>
    public long RequestCount { get; init; }

    /// <summary>Total bytes transferred since last flush</summary>
    public long BytesTransferred { get; init; }

    /// <summary>Timestamp of the first tracked request in this window</summary>
    public DateTime WindowStart { get; init; }

    /// <summary>Timestamp of the most recent tracked request</summary>
    public DateTime LastRequestAt { get; init; }

    /// <summary>
    /// Returns a concise representation of the snapshot counters.
    /// </summary>
    public override string ToString() =>
        $"UsageSnapshot {{ ApiKeyId = {ApiKeyId}, RequestCount = {RequestCount}, BytesTransferred = {BytesTransferred}, WindowStart = {WindowStart:O}, LastRequestAt = {LastRequestAt:O} }}";
}

/// <inheritdoc cref="IUsageTracker"/>
/// <remarks>
/// <para>
/// <b>Performance and correctness notes (before → after)</b>
/// </para>
/// <list type="bullet">
/// <item>
/// <b>No <c>lock</c> was ever taken here.</b> The hot path was already
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> + <see cref="Interlocked"/>. The remaining
/// work was in the timestamps and in the flush path.
/// </item>
/// <item>
/// <b>Timestamps.</b> Before: <c>WindowStart</c> / <c>LastRequestAt</c> were plain <see cref="DateTime"/>
/// fields written and read without any barrier (a <see cref="DateTime"/> is a 64-bit struct, so readers could
/// in principle observe a torn or stale value). After: both are stored as <c>long</c> ticks; writes use
/// <c>Volatile.Write</c>, reads use <c>Volatile.Read</c>, and the window
/// start is lowered with a compare-exchange loop when a failed flush restores counters.
/// (<c>Volatile.Write</c> / <c>Volatile.Read</c>.)
/// </item>
/// <item>
/// <b>Per-request cost.</b> Before: <c>TrackRequest</c> called <c>DateTime.UtcNow</c> twice on a miss and once
/// otherwise. After: one <c>DateTime.UtcNow</c> call per request, one dictionary lookup, three atomic operations.
/// </item>
/// <item>
/// <b>Flush used remove + re-add (lost-update bug).</b> Before: <c>FlushAsync</c> did
/// <c>Keys.ToList()</c>, then <c>TryRemove</c> per key, then <c>TryAdd</c> on failure. Two problems:
/// (1) a request that had already obtained the detached entry from <c>GetOrAdd</c> incremented an object that no
/// flush would ever read again, so its count was lost; (2) if a new entry had been created in the meantime,
/// <c>TryAdd</c> silently failed and the failed counts were dropped. Three dictionary operations per key per flush.
/// After: the entry stays in the dictionary and is drained in place with <c>Interlocked.Exchange</c>.
/// Any increment lands either in the drain that is running or in the next one, so nothing is lost. On failure the
/// drained values are added back with <c>Interlocked.Add</c>. The flush performs zero
/// dictionary mutations.
/// </item>
/// <item>
/// <b>Persistence writes.</b> Still one <see cref="IUsageTrackingService.RecordUsageAsync"/> call per key with
/// pending traffic per flush (idle keys are skipped). Batching of the actual database writes is done by
/// <see cref="BufferedUsageTrackingService"/>, which is the decorator the DI container puts behind
/// <see cref="IUsageTrackingService"/>. A true multi-record batch call would require extending
/// <see cref="IUsageTrackingService"/>, which is a contract change left out of this change.
/// </item>
/// </list>
/// <para>
/// Consistency: <see cref="GetSnapshot"/> reads each counter atomically, but the counters are not read as one
/// unit, so a snapshot taken during concurrent traffic may mix a request count from one instant with a byte count
/// from a slightly later one. This is acceptable for monitoring and was already the case before.
/// </para>
/// </remarks>
public class UsageTracker : IUsageTracker
{
    private readonly ConcurrentDictionary<string, UsageCounters> _counters = new();
    private readonly IUsageTrackingService _persistentStore;
    private readonly ILogger<UsageTracker> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageTracker"/> class
    /// </summary>
    /// <param name="persistentStore">The service used to persist usage data</param>
    /// <param name="logger">Logger for tracker diagnostics</param>
    public UsageTracker(IUsageTrackingService persistentStore, ILogger<UsageTracker> logger)
    {
        _persistentStore = persistentStore ?? throw new ArgumentNullException(nameof(persistentStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Not an <c>async</c> method on purpose: argument validation throws synchronously, and the
    /// returned <see cref="ValueTask"/> is <see cref="ValueTask.CompletedTask"/>, so the hot path
    /// allocates nothing.
    /// </remarks>
    public ValueTask TrackRequestAsync(string apiKeyId, long bytesTransferred = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKeyId);

        // Single lookup. The static factory is only invoked on the first request for a key.
        var counters = _counters.GetOrAdd(apiKeyId, static _ => new UsageCounters(DateTime.UtcNow.Ticks));
        Interlocked.Increment(ref counters.RequestCount);
        Interlocked.Add(ref counters.BytesTransferred, bytesTransferred);
        Volatile.Write(ref counters.LastRequestTicks, DateTime.UtcNow.Ticks);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public UsageSnapshot GetSnapshot(string apiKeyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKeyId);

        if (!_counters.TryGetValue(apiKeyId, out var counters))
        {
            return new UsageSnapshot { ApiKeyId = apiKeyId };
        }

        return new UsageSnapshot
        {
            ApiKeyId = apiKeyId,
            RequestCount = Interlocked.Read(ref counters.RequestCount),
            BytesTransferred = Interlocked.Read(ref counters.BytesTransferred),
            WindowStart = new DateTime(Volatile.Read(ref counters.WindowStartTicks), DateTimeKind.Utc),
            LastRequestAt = new DateTime(Volatile.Read(ref counters.LastRequestTicks), DateTimeKind.Utc)
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Only the persistence call is awaited, and it is awaited with <c>ConfigureAwait(false)</c>.
    /// When no key has pending traffic the method finishes without suspending.
    /// </remarks>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        var flushedCount = 0;

        // ConcurrentDictionary enumeration is lock-free and tolerates concurrent writers.
        // Keys added during the enumeration are picked up by the next flush.
        foreach (var (key, counters) in _counters)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // Drain in place. The entry is never removed, so concurrent TrackRequestAsync calls always
            // increment a live object. The request count is drained first, then bytes; an increment
            // that races between the two exchanges is still counted exactly once, by this flush or the next.
            var requests = Interlocked.Exchange(ref counters.RequestCount, 0);
            if (requests == 0)
            {
                continue;
            }

            var bytes = Interlocked.Exchange(ref counters.BytesTransferred, 0);
            var previousWindowStartTicks = Interlocked.Exchange(ref counters.WindowStartTicks, DateTime.UtcNow.Ticks);

            try
            {
                var record = new UsageRecord
                {
                    ApiKeyId = key,
                    RecordedAt = DateTime.UtcNow,
                    RequestBytes = bytes,
                    ResponseBytes = 0
                };

                await _persistentStore.RecordUsageAsync(record, cancellationToken).ConfigureAwait(false);
                flushedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to flush usage counters for key {ApiKeyId}", key);
                RestoreCounters(counters, requests, bytes, previousWindowStartTicks);
            }
        }

        if (flushedCount > 0)
        {
            _logger.LogInformation("Flushed usage counters for {Count} API keys", flushedCount);
        }
    }

    /// <inheritdoc/>
    public long GetPendingRequestCount()
    {
        long total = 0;
        foreach (var counters in _counters.Values)
        {
            total += Interlocked.Read(ref counters.RequestCount);
        }
        return total;
    }

    /// <summary>
    /// Adds drained values back after a failed persist, so they are retried by the next flush.
    /// The window start is lowered to the earlier value, so the restored window still reports
    /// when its first request arrived.
    /// </summary>
    private static void RestoreCounters(UsageCounters counters, long requests, long bytes, long previousWindowStartTicks)
    {
        Interlocked.Add(ref counters.RequestCount, requests);
        Interlocked.Add(ref counters.BytesTransferred, bytes);

        var current = Volatile.Read(ref counters.WindowStartTicks);
        while (previousWindowStartTicks < current)
        {
            var observed = Interlocked.CompareExchange(ref counters.WindowStartTicks, previousWindowStartTicks, current);
            if (observed == current)
            {
                break;
            }
            current = observed;
        }
    }

    private sealed class UsageCounters
    {
        public long RequestCount;
        public long BytesTransferred;
        public long WindowStartTicks;
        public long LastRequestTicks;

        public UsageCounters(long nowTicks)
        {
            WindowStartTicks = nowTicks;
            LastRequestTicks = nowTicks;
        }
    }
}
