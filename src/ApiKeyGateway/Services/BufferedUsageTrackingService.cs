// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.Channels;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ApiKeyGateway.Services;

/// <summary>
/// Buffered implementation of IUsageTrackingService that accumulates usage records
/// and writes them in batches to reduce database round-trips.
/// </summary>
/// <remarks>
/// This decorator wraps an IUsageTrackingService and buffers RecordUsageAsync calls
/// in memory, flushing them to the underlying repository in configurable batch sizes
/// and intervals to improve performance in high-throughput scenarios.
/// </remarks>
public sealed class BufferedUsageTrackingService : IUsageTrackingService, IAsyncDisposable
{
    private readonly IUsageTrackingService? _innerService;
    private readonly IUsageRepository? _repository;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly BufferedUsageTrackingOptions _options;
    private readonly ILogger<BufferedUsageTrackingService> _logger;
    private readonly CancellationTokenSource _shutdownTokenSource = new();
    private readonly System.Threading.Channels.Channel<UsageRecord> _channel;
    private Task? _flushTask;

    /// <summary>
    /// Configuration options for buffered usage tracking
    /// </summary>
    public sealed class BufferedUsageTrackingOptions
    {
        /// <summary>
        /// Maximum number of records to buffer before flushing to repository
        /// </summary>
        public int MaxBatchSize { get; set; } = 100;

        /// <summary>
        /// Maximum time to wait before flushing buffered records
        /// </summary>
        public TimeSpan MaxFlushInterval { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Channel capacity - controls behavior when buffer is full:
        /// - BoundedChannelFullMode.Wait: blocks when full (default)
        /// - BoundedChannelFullMode.DropNewest: drops newest when full
        /// - BoundedChannelFullMode.DropOldest: drops oldest when full
        /// </summary>
        public BoundedChannelFullMode ChannelFullMode { get; set; } = BoundedChannelFullMode.Wait;

        /// <summary>
        /// Channel capacity - maximum number of records to hold in memory
        /// </summary>
        public int ChannelCapacity { get; set; } = 10000;
    }

    /// <summary>
    /// Initializes a new instance of BufferedUsageTrackingService
    /// </summary>
    /// <param name="innerService">The inner usage tracking service to delegate to</param>
    /// <param name="repository">The repository for batch writes</param>
    /// <param name="options">Configuration options for buffering</param>
    /// <param name="logger">Logger instance</param>
    public BufferedUsageTrackingService(
        IUsageTrackingService innerService,
        IUsageRepository repository,
        BufferedUsageTrackingOptions? options = null,
        ILogger<BufferedUsageTrackingService>? logger = null)
    {
        _innerService = innerService ?? throw new ArgumentNullException(nameof(innerService));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? new BufferedUsageTrackingOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _channel = CreateChannel(_options);

        // Start background flusher task
        _flushTask = StartBackgroundFlusherAsync(_shutdownTokenSource.Token);
    }

    /// <summary>
    /// Initializes a new instance of BufferedUsageTrackingService for dependency injection. The instance
    /// does not hold scoped services: each flush and each delegated call opens a new scope and resolves
    /// <see cref="UsageTrackingService"/> and <see cref="IUsageRepository"/> from it, so it can be a singleton.
    /// </summary>
    /// <param name="scopeFactory">Creates the scopes that supply the inner service and repository</param>
    /// <param name="options">Configuration options for buffering; defaults are used when null</param>
    /// <param name="logger">Logger instance</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="scopeFactory"/> or <paramref name="logger"/> is null</exception>
    public BufferedUsageTrackingService(
        IServiceScopeFactory scopeFactory,
        BufferedUsageTrackingOptions? options,
        ILogger<BufferedUsageTrackingService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options ?? new BufferedUsageTrackingOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _channel = CreateChannel(_options);

        _flushTask = StartBackgroundFlusherAsync(_shutdownTokenSource.Token);
    }

    private static Channel<UsageRecord> CreateChannel(BufferedUsageTrackingOptions options)
        => System.Threading.Channels.Channel.CreateBounded<UsageRecord>(
            new BoundedChannelOptions(options.ChannelCapacity)
            {
                FullMode = options.ChannelFullMode,
                SingleReader = true,
                SingleWriter = false
            });

    /// <summary>
    /// Records a usage entry by adding it to the buffer
    /// </summary>
    /// <param name="record">The usage record to record</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <exception cref="ArgumentNullException">Thrown if record is null</exception>
    public async Task RecordUsageAsync(UsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            await _channel.Writer.WriteAsync(record, _shutdownTokenSource.Token);
            _logger.LogTrace("Usage record buffered for API key {ApiKeyId}", record.ApiKeyId);
        }
        catch (OperationCanceledException) when (_shutdownTokenSource.IsCancellationRequested)
        {
            // During shutdown, fall back to immediate write
            _logger.LogDebug("Shutdown in progress, falling back to immediate write for API key {ApiKeyId}", record.ApiKeyId);
            await using var lease = OpenLease();
            await lease.Inner.RecordUsageAsync(record, cancellationToken);
        }
        catch (ChannelClosedException)
        {
            // DisposeAsync completes the writer before cancelling, so late records take the same immediate-write path
            _logger.LogDebug("Buffer closed, falling back to immediate write for API key {ApiKeyId}", record.ApiKeyId);
            await using var lease = OpenLease();
            await lease.Inner.RecordUsageAsync(record, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to buffer usage record for API key {ApiKeyId}", record.ApiKeyId);
            throw;
        }
    }

    /// <summary>
    /// Retrieves usage statistics for an API key within a date range
    /// </summary>
    /// <param name="apiKeyId">The API key identifier</param>
    /// <param name="startDate">Start date of the range</param>
    /// <param name="endDate">End date of the range</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <returns>Usage statistics</returns>
    /// <exception cref="ValidationException">Thrown if parameters are invalid</exception>
    public async Task<UsageStatistics> GetUsageStatisticsAsync(string apiKeyId, DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        await using var lease = OpenLease();
        return await lease.Inner.GetUsageStatisticsAsync(apiKeyId, startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Retrieves detailed usage records for an API key
    /// </summary>
    /// <param name="apiKeyId">The API key identifier</param>
    /// <param name="startDate">Start date of the range</param>
    /// <param name="endDate">End date of the range</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <returns>List of usage records</returns>
    /// <exception cref="ValidationException">Thrown if parameters are invalid</exception>
    public async Task<List<UsageRecord>> GetUsageRecordsAsync(string apiKeyId, DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        await using var lease = OpenLease();
        return await lease.Inner.GetUsageRecordsAsync(apiKeyId, startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Calculates total bytes transferred by a consumer
    /// </summary>
    /// <param name="consumerId">The consumer identifier</param>
    /// <param name="startDate">Start date of the range</param>
    /// <param name="endDate">End date of the range</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <returns>Total bytes transferred</returns>
    public async Task<long> GetTotalBytesUsedAsync(string consumerId, DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        await using var lease = OpenLease();
        return await lease.Inner.GetTotalBytesUsedAsync(consumerId, startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Retrieves all usage records across all API keys within a date range
    /// </summary>
    /// <param name="startDate">Start date of the range</param>
    /// <param name="endDate">End date of the range</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <returns>List of usage records</returns>
    /// <exception cref="ValidationException">Thrown if parameters are invalid</exception>
    public async Task<List<UsageRecord>> GetUsageAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        await using var lease = OpenLease();
        return await lease.Inner.GetUsageAsync(startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Starts the background flusher task that processes buffered records
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <returns>Task representing the background flusher</returns>
    private async Task StartBackgroundFlusherAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting buffered usage tracking flusher with batch size {MaxBatchSize} and interval {MaxFlushInterval}",
            _options.MaxBatchSize, _options.MaxFlushInterval);

        try
        {
            while (true)
            {
                // Wait for batch size to be reached
                var batch = await ReadBatchAsync(cancellationToken);

                // An empty batch means cancellation was requested or the channel is completed and empty.
                // Records left in the channel after cancellation are written by DisposeAsync.
                if (batch.Count == 0)
                {
                    break;
                }

                await FlushBatchAsync(batch);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Background flusher shutting down gracefully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background flusher encountered an error");
            throw;
        }
        finally
        {
            _logger.LogInformation("Background flusher stopped");
        }
    }

    /// <summary>
    /// Reads a batch of records from the channel
    /// </summary>
    private async Task<List<UsageRecord>> ReadBatchAsync(CancellationToken cancellationToken)
    {
        var batch = new List<UsageRecord>(_options.MaxBatchSize);
        var readCount = 0;

        while (readCount < _options.MaxBatchSize && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Try to read immediately first
                if (_channel.Reader.TryRead(out var record))
                {
                    batch.Add(record);
                    readCount++;
                }
                else
                {
                    // Wait for more data with timeout to allow periodic flushing
                    var timeoutTask = Task.Delay(_options.MaxFlushInterval, cancellationToken);
                    var waitTask = _channel.Reader.WaitToReadAsync(cancellationToken).AsTask();

                    var completedTask = await Task.WhenAny(timeoutTask, waitTask);

                    // WaitToReadAsync yields false once the writer is completed and the channel is empty;
                    // stop here instead of spinning on a channel that will never produce data again.
                    if (completedTask == waitTask && !await waitTask)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return batch;
    }

    /// <summary>
    /// Flushes a batch of records to the repository
    /// </summary>
    private async Task FlushBatchAsync(List<UsageRecord> batch)
    {
        if (batch.Count == 0)
        {
            return;
        }

        // One scope per flush; the lease also supplies the inner service used by the per-record fallback
        await using var lease = OpenLease();

        try
        {
            _logger.LogDebug("Flushing {Count} buffered usage records to repository", batch.Count);
            await lease.Repository.WriteBatchAsync(batch);
            _logger.LogTrace("Successfully flushed {Count} usage records", batch.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to flush batch of {Count} usage records", batch.Count);

            // Fallback: write each record individually if batch write fails
            foreach (var record in batch)
            {
                try
                {
                    await lease.Inner.RecordUsageAsync(record);
                }
                catch (Exception innerEx)
                {
                    _logger.LogError(innerEx, "Failed to record individual usage for API key {ApiKeyId}", record.ApiKeyId);
                }
            }
        }
    }

    /// <summary>
    /// Stops accepting records, waits for the flusher to stop, and writes every record still buffered
    /// </summary>
    /// <remarks>
    /// Records buffered before this call are written before the returned task completes. Records submitted
    /// after it starts are written immediately through the inner service.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        // Complete the writer first so no new records can be buffered while the flusher stops
        _channel.Writer.TryComplete();
        _shutdownTokenSource.Cancel();

        try
        {
            if (_flushTask != null)
            {
                await _flushTask;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        finally
        {
            // The flusher has stopped, so this is the only reader left. The loop is not cancelled,
            // so nothing that is still buffered is dropped.
            // The token source is left undisposed: RecordUsageAsync still reads its Token after shutdown.
            await DrainChannelAsync();
        }
    }

    /// <summary>
    /// Reads every record left in the channel and flushes them in batches of at most MaxBatchSize
    /// </summary>
    private async Task DrainChannelAsync()
    {
        var batch = new List<UsageRecord>(_options.MaxBatchSize);

        // WaitToReadAsync yields false only once the writer is completed and the channel is empty
        while (await _channel.Reader.WaitToReadAsync())
        {
            while (batch.Count < _options.MaxBatchSize && _channel.Reader.TryRead(out var record))
            {
                batch.Add(record);
            }

            if (batch.Count == _options.MaxBatchSize)
            {
                await FlushBatchAsync(batch);
                batch = new List<UsageRecord>(_options.MaxBatchSize);
            }
        }

        await FlushBatchAsync(batch);
    }

    /// <summary>
    /// Opens the repository and inner service for one unit of work. In scope mode both are resolved
    /// from a new scope that the caller must dispose; otherwise the instances passed to the constructor are used.
    /// </summary>
    private ServiceLease OpenLease()
    {
        if (_scopeFactory == null)
        {
            return new ServiceLease(_repository!, _innerService!, null);
        }

        var scope = _scopeFactory.CreateAsyncScope();
        var provider = scope.ServiceProvider;

        // Resolve the concrete service: the IUsageTrackingService registration is this decorator itself
        return new ServiceLease(
            provider.GetRequiredService<IUsageRepository>(),
            provider.GetRequiredService<UsageTrackingService>(),
            scope);
    }

    /// <summary>
    /// The repository and inner service for one unit of work, plus the DI scope they came from (if any)
    /// </summary>
    private sealed class ServiceLease : IAsyncDisposable
    {
        private readonly AsyncServiceScope? _scope;

        public ServiceLease(IUsageRepository repository, IUsageTrackingService inner, AsyncServiceScope? scope)
        {
            Repository = repository;
            Inner = inner;
            _scope = scope;
        }

        public IUsageRepository Repository { get; }

        public IUsageTrackingService Inner { get; }

        public async ValueTask DisposeAsync()
        {
            if (_scope is { } scope)
            {
                await scope.DisposeAsync();
            }
        }
    }
}