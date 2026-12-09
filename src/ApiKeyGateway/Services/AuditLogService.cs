// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// Manages audit logging for compliance and security monitoring
// =============================================================================

using System.Threading.Channels;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Repositories;
using ApiKeyGateway.Utilities;

namespace ApiKeyGateway.Services;

/// <summary>
/// Manages audit logging for compliance and security monitoring
/// </summary>
public interface IAuditLogService : IDisposable
{
    /// <summary>
    /// Logs an audit event
    /// </summary>
    /// <param name="log">The audit log entry to record.</param>
    Task LogAsync(AuditLog log);

    /// <summary>
    /// Retrieves audit logs for a specific resource
    /// </summary>
    /// <param name="resourceId">ID of the resource to get logs for.</param>
    /// <param name="limit">Maximum number of logs to return.</param>
    /// <returns>List of audit logs for the resource.</returns>
    Task<List<AuditLog>> GetLogsAsync(string resourceId, int limit = 100);

    /// <summary>
    /// Retrieves audit logs for a time period
    /// </summary>
    /// <param name="startDate">Start of the time period.</param>
    /// <param name="endDate">End of the time period.</param>
    /// <returns>List of audit logs within the time period.</returns>
    Task<List<AuditLog>> GetLogsForPeriodAsync(DateTime startDate, DateTime endDate);

    /// <summary>
    /// Retrieves audit logs for a specific resource and exports them as XML
    /// </summary>
    /// <param name="resourceId">ID of the resource to get logs for.</param>
    /// <param name="limit">Maximum number of logs to return.</param>
    /// <returns>XML representation of audit logs for the resource.</returns>
    Task<string> ExportLogsToXmlAsync(string resourceId, int limit = 100);

    /// <summary>
    /// Retrieves audit logs for a time period and exports them as XML
    /// </summary>
    /// <param name="startDate">Start of the time period.</param>
    /// <param name="endDate">End of the time period.</param>
    /// <returns>XML representation of audit logs within the time period.</returns>
    Task<string> ExportLogsForPeriodToXmlAsync(DateTime startDate, DateTime endDate);

    /// <summary>
    /// Removes old audit logs based on retention policy
    /// </summary>
    /// <param name="retentionDays">Number of days to retain logs.</param>
    Task CleanupOldLogsAsync(int retentionDays);
}

/// <summary>
/// Default implementation of <see cref="IAuditLogService"/> that hands audit events to a
/// bounded channel and persists them in batches on a background flusher task.
/// </summary>
/// <remarks>
/// Entries are never dropped. When the channel is full, <see cref="LogAsync"/> waits for
/// capacity (backpressure). Entries whose write fails stay buffered and are retried.
/// <see cref="Dispose()"/> completes the channel, drains it, and makes one final write attempt;
/// anything still unsaved after that is reported as an error.
/// </remarks>
public class AuditLogService : IAuditLogService
{
    private const int ChannelCapacity = 10_000;
    private const int BatchSize = 50;

    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    private readonly IAuditLogRepository _repository;
    private readonly ILogger<AuditLogService> _logger;
    private readonly Channel<AuditLog> _channel;
    private readonly CancellationTokenSource _shutdownTokenSource = new CancellationTokenSource();

    // Entries taken from the channel that are not yet persisted (failed writes and the current batch).
    // Reused across flushes to avoid per-flush allocation. Guarded by _flushLock.
    private readonly List<AuditLog> _pending = new List<AuditLog>(BatchSize);
    private readonly SemaphoreSlim _flushLock = new SemaphoreSlim(1, 1);

    // Guards flusher startup and disposal so no flusher starts after Dispose has read the task.
    private readonly object _lifecycleLock = new object();
    private Task? _flushTask;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLogService"/> class. The background
    /// flusher starts lazily on the first <see cref="LogAsync"/>, so instances that never
    /// audit allocate no task.
    /// </summary>
    /// <param name="repository">The repository used to persist audit logs.</param>
    /// <param name="logger">The logger used to record service activity.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="repository"/> or <paramref name="logger"/> is null.</exception>
    public AuditLogService(IAuditLogRepository repository, ILogger<AuditLogService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _channel = Channel.CreateBounded<AuditLog>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false // FlushAsync reads from the channel as well as the flusher
        });
    }

    /// <summary>
    /// Logs an audit event by placing it on the background channel. Returns once the entry is
    /// buffered; it does not wait for storage. If the channel is full, waits for capacity rather
    /// than dropping the entry. If the service is shutting down, persists the entry directly.
    /// Persistence failures are logged and swallowed so a broken audit store never takes down
    /// the request flow being audited.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="log"/> is null.</exception>
    public async Task LogAsync(AuditLog log)
    {
        ArgumentNullException.ThrowIfNull(log);

        EnsureFlusherStarted();

        if (_channel.Writer.TryWrite(log))
        {
            return;
        }

        await EnqueueWaitingForCapacityAsync(log);
    }

    /// <summary>
    /// Starts the background flusher on first use. No flusher is started once disposal has begun.
    /// </summary>
    private void EnsureFlusherStarted()
    {
        if (Volatile.Read(ref _flushTask) is not null)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (_flushTask is null && !_disposed)
            {
                Volatile.Write(ref _flushTask, Task.Run(RunFlusherAsync));
            }
        }
    }

    /// <summary>
    /// Waits for room in a full channel. Falls back to a direct write once the channel has been
    /// completed by <see cref="Dispose(bool)"/>.
    /// </summary>
    private async Task EnqueueWaitingForCapacityAsync(AuditLog log)
    {
        try
        {
            await _channel.Writer.WriteAsync(log).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            _logger.LogDebug("Audit service is shutting down; persisting audit log {AuditLogId} directly", log.Id);
            try
            {
                await _repository.CreateAsync(log).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to persist audit log {AuditLogId} during shutdown", log.Id);
            }
        }
    }

    /// <summary>
    /// Background loop that moves entries from the channel into batches and writes them.
    /// Runs until the channel is completed and drained, or until shutdown is requested while
    /// a write is failing (in which case <see cref="Dispose(bool)"/> makes the final attempt).
    /// </summary>
    private async Task RunFlusherAsync()
    {
        var reader = _channel.Reader;

        while (true)
        {
            try
            {
                if (!await RunFlushCycleAsync(reader).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in audit log flusher");

                if (IsShuttingDown)
                {
                    break;
                }

                await Task.Delay(RetryBackoff).ConfigureAwait(false);
            }
        }

        _logger.LogDebug("Audit log flusher stopped");
    }

    /// <summary>
    /// Performs one flusher iteration. Returns <c>false</c> when the flusher should stop.
    /// </summary>
    private async Task<bool> RunFlushCycleAsync(ChannelReader<AuditLog> reader)
    {
        var buffered = await FillPendingFromChannelAsync(reader, BatchSize).ConfigureAwait(false);

        if (buffered == 0)
        {
            // Nothing buffered: sleep until an entry arrives, or stop when the channel is completed and empty.
            return await reader.WaitToReadAsync().ConfigureAwait(false);
        }

        if (buffered < BatchSize)
        {
            // Let a partial batch fill up. Shutdown cuts this short.
            await DelayUnlessShuttingDownAsync(FlushInterval).ConfigureAwait(false);
            await FillPendingFromChannelAsync(reader, BatchSize).ConfigureAwait(false);
        }

        if (await WritePendingAsync().ConfigureAwait(false) == 0)
        {
            return true;
        }

        if (IsShuttingDown)
        {
            return false; // Dispose makes the final attempt and reports anything still unsaved
        }

        await Task.Delay(RetryBackoff).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Moves entries from the channel into the pending buffer until it holds <paramref name="limit"/> entries.
    /// </summary>
    /// <returns>The number of entries pending after the move.</returns>
    private async Task<int> FillPendingFromChannelAsync(ChannelReader<AuditLog> reader, int limit)
    {
        await _flushLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (_pending.Count < limit && reader.TryRead(out var log))
            {
                _pending.Add(log);
            }

            return _pending.Count;
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>
    /// Writes the pending entries in order. Entries that were written are removed; on failure the
    /// unwritten entries stay pending so they are retried and never silently dropped.
    /// </summary>
    /// <returns>The number of entries still pending. Zero means everything was persisted.</returns>
    private async Task<int> WritePendingAsync()
    {
        await _flushLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pending.Count == 0)
            {
                return 0;
            }

            var written = 0;
            try
            {
                for (; written < _pending.Count; written++)
                {
                    await _repository.CreateAsync(_pending[written]).ConfigureAwait(false);
                }

                _logger.LogDebug("Flushed {Count} audit logs to persistent storage", written);
                _pending.Clear();
                return 0;
            }
            catch (Exception ex)
            {
                _pending.RemoveRange(0, written);
                _logger.LogError(ex, "Failed to flush {Count} audit logs to persistent storage; they will be retried", _pending.Count);
                return _pending.Count;
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>
    /// Writes everything currently queued (in batches of up to 50), returning early if a write fails.
    /// Failed entries stay pending for the background flusher to retry.
    /// </summary>
    public async Task FlushAsync()
    {
        while (true)
        {
            if (await FillPendingFromChannelAsync(_channel.Reader, BatchSize).ConfigureAwait(false) == 0)
            {
                return;
            }

            if (await WritePendingAsync().ConfigureAwait(false) > 0)
            {
                return;
            }
        }
    }

    private bool IsShuttingDown => _shutdownTokenSource.IsCancellationRequested;

    private async Task DelayUnlessShuttingDownAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _shutdownTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown requested: continue without waiting
        }
    }

    /// <summary>
    /// Retrieves audit logs for a specific resource. An empty resource ID cannot
    /// match any log, so it returns an empty list rather than throwing.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <paramref name="limit"/> is not positive.</exception>
    public async Task<List<AuditLog>> GetLogsAsync(string resourceId, int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return [];
        }

        if (limit <= 0)
        {
            throw new ArgumentException("Limit must be positive", nameof(limit));
        }

        return await _repository.GetByResourceIdAsync(resourceId, limit);
    }

    /// <summary>
    /// Retrieves audit logs for a time period
    /// </summary>
    public async Task<List<AuditLog>> GetLogsForPeriodAsync(DateTime startDate, DateTime endDate)
    {
        if (endDate < startDate)
        {
            throw new ArgumentException("End date must be after start date");
        }

        return await _repository.GetByDateRangeAsync(startDate, endDate);
    }

    /// <summary>
    /// Retrieves audit logs for a specific resource and exports them as XML
    /// </summary>
    /// <param name="resourceId">ID of the resource to get logs for.</param>
    /// <param name="limit">Maximum number of logs to return.</param>
    /// <returns>XML representation of audit logs for the resource.</returns>
    public async Task<string> ExportLogsToXmlAsync(string resourceId, int limit = 100)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);

        return await _repository.ExportByResourceIdToXmlAsync(resourceId, limit);
    }

    /// <summary>
    /// Retrieves audit logs for a time period and exports them as XML
    /// </summary>
    /// <param name="startDate">Start of the time period.</param>
    /// <param name="endDate">End of the time period.</param>
    /// <returns>XML representation of audit logs within the time period.</returns>
    public async Task<string> ExportLogsForPeriodToXmlAsync(DateTime startDate, DateTime endDate)
    {
        return await _repository.ExportByDateRangeToXmlAsync(startDate, endDate);
    }

    /// <summary>
    /// Removes old audit logs based on retention policy. Cleanup is best-effort:
    /// repository failures are logged and swallowed so the retention worker keeps
    /// running and retries on its next cycle.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <paramref name="retentionDays"/> is not positive.</exception>
    public async Task CleanupOldLogsAsync(int retentionDays)
    {
        if (retentionDays <= 0)
        {
            throw new ArgumentException("Retention days must be positive", nameof(retentionDays));
        }

        try
        {
            var cutoffDate = DateTime.UtcNow.AddDays(-retentionDays);
            var deletedCount = await _repository.DeleteOlderThanAsync(cutoffDate);
            _logger.LogInformation("Cleaned up {Count} audit logs older than {Date}", deletedCount, cutoffDate);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during audit log cleanup");
        }
    }

    /// <summary>
    /// Disposes the service, flushing any remaining logs and stopping the background flusher
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes resources
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        Task? flushTask;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            flushTask = _flushTask;
        }

        // Stop accepting channel writes: LogAsync calls that arrive from now on persist directly.
        // Entries already in the channel are drained by the flusher.
        _channel.Writer.TryComplete();

        // Cut short any linger or backoff so the flusher drains the channel now.
        _shutdownTokenSource.Cancel();

        try
        {
            if (flushTask is not null && !flushTask.Wait(ShutdownTimeout))
            {
                _logger.LogError("Audit log flusher did not finish within {Timeout}; final flush will be attempted", ShutdownTimeout);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while waiting for audit log flusher to complete");
        }

        try
        {
            // Final attempt for anything the flusher did not persist (store was failing, or flusher timed out).
            var unsaved = PersistRemainingAsync().GetAwaiter().GetResult();
            if (unsaved > 0)
            {
                _logger.LogError("{Count} audit logs could not be persisted during shutdown", unsaved);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during final audit log flush on disposal");
        }

        if (flushTask is null || flushTask.IsCompleted)
        {
            _shutdownTokenSource.Dispose();
        }
    }

    /// <summary>
    /// Moves every entry still in the channel into the pending buffer and attempts one write of them.
    /// </summary>
    /// <returns>The number of entries still pending after the attempt.</returns>
    private async Task<int> PersistRemainingAsync()
    {
        await FillPendingFromChannelAsync(_channel.Reader, int.MaxValue).ConfigureAwait(false);
        return await WritePendingAsync().ConfigureAwait(false);
    }
}
