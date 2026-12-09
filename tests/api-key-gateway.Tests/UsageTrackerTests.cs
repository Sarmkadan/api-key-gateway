// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for <see cref="UsageTracker"/>: counter accumulation, drain-on-flush,
/// restore-on-failure, synchronous completion of the hot path, and the no-lost-updates
/// guarantee under concurrent tracking.
/// </summary>
public class UsageTrackerTests
{
    private readonly Mock<IUsageTrackingService> _persistentStoreMock;
    private readonly UsageTracker _sut;

    public UsageTrackerTests()
    {
        _persistentStoreMock = new Mock<IUsageTrackingService>();
        _persistentStoreMock
            .Setup(s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _sut = new UsageTracker(_persistentStoreMock.Object, NullLogger<UsageTracker>.Instance);
    }

    [Fact]
    public void Constructor_NullPersistentStore_ThrowsArgumentNullException()
    {
        // Arrange / Act
        var act = () => new UsageTracker(null!, NullLogger<UsageTracker>.Instance);

        // Assert
        act.Should().Throw<ArgumentNullException>().WithParameterName("persistentStore");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TrackRequestAsync_NullOrWhitespaceKey_ThrowsArgumentException(string? apiKeyId)
    {
        // Arrange
        var act = async () => await _sut.TrackRequestAsync(apiKeyId!);

        // Act / Assert
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void TrackRequestAsync_HotPath_CompletesSynchronously()
    {
        // Arrange / Act
        var pending = _sut.TrackRequestAsync("key-1", 10);

        // Assert: no allocation-backed Task and no suspension on the request path
        pending.IsCompletedSuccessfully.Should().BeTrue();
        _sut.GetSnapshot("key-1").RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task TrackRequestAsync_MultipleCalls_AccumulatesRequestsAndBytes()
    {
        // Arrange
        const string keyId = "key-1";

        // Act
        await _sut.TrackRequestAsync(keyId, 100);
        await _sut.TrackRequestAsync(keyId, 250);
        await _sut.TrackRequestAsync(keyId);

        // Assert
        var snapshot = _sut.GetSnapshot(keyId);
        snapshot.RequestCount.Should().Be(3);
        snapshot.BytesTransferred.Should().Be(350);
        snapshot.LastRequestAt.Should().BeOnOrAfter(snapshot.WindowStart);
        snapshot.LastRequestAt.Kind.Should().Be(DateTimeKind.Utc);
        _sut.GetPendingRequestCount().Should().Be(3);
    }

    [Fact]
    public void GetSnapshot_UnknownKey_ReturnsZeroCounters()
    {
        // Arrange / Act
        var snapshot = _sut.GetSnapshot("never-tracked");

        // Assert
        snapshot.ApiKeyId.Should().Be("never-tracked");
        snapshot.RequestCount.Should().Be(0);
        snapshot.BytesTransferred.Should().Be(0);
    }

    [Fact]
    public async Task FlushAsync_WithPendingTraffic_PersistsSummedBytesAndDrainsCounters()
    {
        // Arrange
        await _sut.TrackRequestAsync("key-1", 100);
        await _sut.TrackRequestAsync("key-1", 50);
        await _sut.TrackRequestAsync("key-2", 10);

        // Act
        await _sut.FlushAsync();

        // Assert
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(
                It.Is<UsageRecord>(r => r.ApiKeyId == "key-1" && r.RequestBytes == 150),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(
                It.Is<UsageRecord>(r => r.ApiKeyId == "key-2" && r.RequestBytes == 10),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.GetPendingRequestCount().Should().Be(0);
        _sut.GetSnapshot("key-1").BytesTransferred.Should().Be(0);
    }

    [Fact]
    public async Task FlushAsync_NoPendingTraffic_DoesNotPersistAndCompletesSynchronously()
    {
        // Arrange / Act
        var flush = _sut.FlushAsync();

        // Assert
        flush.IsCompletedSuccessfully.Should().BeTrue();
        await flush;
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FlushAsync_AfterDrain_NewTrafficIsCountedInNextFlush()
    {
        // Arrange
        await _sut.TrackRequestAsync("key-1", 100);
        await _sut.FlushAsync();

        // Act
        await _sut.TrackRequestAsync("key-1", 40);
        await _sut.FlushAsync();

        // Assert
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(
                It.Is<UsageRecord>(r => r.ApiKeyId == "key-1" && r.RequestBytes == 40),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FlushAsync_PersistenceFails_RestoresCountersForNextFlush()
    {
        // Arrange
        _persistentStoreMock
            .SetupSequence(s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"))
            .Returns(Task.CompletedTask);

        await _sut.TrackRequestAsync("key-1", 100);
        await _sut.TrackRequestAsync("key-1", 25);

        // Act
        await _sut.FlushAsync();   // fails, counters must come back
        var pendingAfterFailure = _sut.GetPendingRequestCount();
        await _sut.FlushAsync();   // succeeds, persists everything

        // Assert: both attempts (the failed one and the retry) carried the full 125 bytes
        pendingAfterFailure.Should().Be(2);
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(
                It.Is<UsageRecord>(r => r.ApiKeyId == "key-1" && r.RequestBytes == 125),
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _sut.GetPendingRequestCount().Should().Be(0);
    }

    [Fact]
    public async Task FlushAsync_PersistenceFailsWhileTrafficArrives_NoCountIsLost()
    {
        // Arrange: the store will call back into the tracker while the flush is in progress,
        // which is the interleaving that used to lose counts with remove + re-add.
        var persisted = new List<UsageRecord>();
        var failFirst = true;
        _persistentStoreMock
            .Setup(s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .Returns<UsageRecord, CancellationToken>(async (record, _) =>
            {
                if (failFirst)
                {
                    failFirst = false;
                    await _sut.TrackRequestAsync("key-1", 7);
                    throw new InvalidOperationException("db down");
                }
                persisted.Add(record);
            });

        await _sut.TrackRequestAsync("key-1", 100);

        // Act
        await _sut.FlushAsync();
        await _sut.FlushAsync();

        // Assert
        persisted.Sum(r => r.RequestBytes).Should().Be(107);
        _sut.GetPendingRequestCount().Should().Be(0);
    }

    [Fact]
    public async Task FlushAsync_ConcurrentTracking_NoRequestsAreLost()
    {
        // Arrange
        const int producers = 4;
        const int requestsPerProducer = 5000;
        long persistedBytes = 0;

        _persistentStoreMock
            .Setup(s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .Returns<UsageRecord, CancellationToken>((record, _) =>
            {
                Interlocked.Add(ref persistedBytes, record.RequestBytes);
                return Task.CompletedTask;
            });

        using var stop = new CancellationTokenSource();
        var producerTasks = Enumerable.Range(0, producers)
            .Select(_ => Task.Run(async () =>
            {
                for (var i = 0; i < requestsPerProducer; i++)
                {
                    await _sut.TrackRequestAsync("key-1", 1);
                }
            }))
            .ToArray();

        var flusher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await _sut.FlushAsync();
            }
        });

        // Act
        await Task.WhenAll(producerTasks);
        stop.Cancel();
        await flusher;
        await _sut.FlushAsync(); // drain whatever the last producer wrote

        // Assert
        var expected = producers * requestsPerProducer;
        Interlocked.Read(ref persistedBytes).Should().Be(expected);
        _sut.GetPendingRequestCount().Should().Be(0);
    }

    [Fact]
    public async Task FlushAsync_CancelledBeforeStart_PersistsNothingAndKeepsCounters()
    {
        // Arrange
        await _sut.TrackRequestAsync("key-1", 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        await _sut.FlushAsync(cts.Token);

        // Assert
        _persistentStoreMock.Verify(
            s => s.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _sut.GetPendingRequestCount().Should().Be(1);
    }
}
