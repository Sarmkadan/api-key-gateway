// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for <see cref="BufferedUsageTrackingService"/>: shutdown draining, batch-failure fallback,
/// and dependency injection wiring of <see cref="IUsageTrackingService"/>.
/// </summary>
public class BufferedUsageTrackingServiceTests
{
    private readonly Mock<IUsageRepository> _repositoryMock = new();
    private readonly Mock<IUsageTrackingService> _innerMock = new();

    /// <summary>
    /// Tests that every record written just before DisposeAsync reaches IUsageRepository.WriteBatchAsync,
    /// including records that were still in the channel when shutdown started.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_RecordsWrittenBeforeDispose_AreAllPassedToWriteBatch()
    {
        // Arrange
        var written = new List<string>();
        _repositoryMock
            .Setup(r => r.WriteBatchAsync(It.IsAny<IReadOnlyList<UsageRecord>>()))
            .Callback<IReadOnlyList<UsageRecord>>(batch => written.AddRange(batch.Select(r => r.Id)))
            .Returns(Task.CompletedTask);

        var sut = CreateSut();
        var expectedIds = Enumerable.Range(0, 250).Select(i => $"usage-{i:D3}").ToList();

        // Act
        foreach (var id in expectedIds)
        {
            await sut.RecordUsageAsync(new UsageRecord { Id = id, ApiKeyId = "key-1" });
        }
        await sut.DisposeAsync();

        // Assert
        written.Should().HaveCount(expectedIds.Count);
        written.Should().BeEquivalentTo(expectedIds);
        _innerMock.Verify(i => i.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Tests that when a batch write fails, each record in the batch is retried individually
    /// through the inner service's RecordUsageAsync.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_BatchWriteFails_FallsBackToPerRecordRecordUsage()
    {
        // Arrange
        _repositoryMock
            .Setup(r => r.WriteBatchAsync(It.IsAny<IReadOnlyList<UsageRecord>>()))
            .ThrowsAsync(new InvalidOperationException("DB unavailable"));
        _innerMock
            .Setup(i => i.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var sut = CreateSut();
        var records = Enumerable.Range(1, 3)
            .Select(i => new UsageRecord { Id = $"usage-{i}", ApiKeyId = "key-1" })
            .ToList();

        // Act
        foreach (var record in records)
        {
            await sut.RecordUsageAsync(record);
        }
        await sut.DisposeAsync();

        // Assert
        foreach (var record in records)
        {
            _innerMock.Verify(i => i.RecordUsageAsync(record, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    /// <summary>
    /// Tests that a record submitted after DisposeAsync has started is written immediately through the
    /// inner service instead of being lost in the closed channel.
    /// </summary>
    [Fact]
    public async Task RecordUsageAsync_AfterDisposeStarted_WritesThroughInnerService()
    {
        // Arrange
        _innerMock
            .Setup(i => i.RecordUsageAsync(It.IsAny<UsageRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var sut = CreateSut();
        await sut.DisposeAsync();
        var lateRecord = new UsageRecord { Id = "usage-late", ApiKeyId = "key-1" };

        // Act
        await sut.RecordUsageAsync(lateRecord);

        // Assert
        _innerMock.Verify(i => i.RecordUsageAsync(lateRecord, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Tests that the service registered by AddGatewayCoreServices resolves IUsageTrackingService without
    /// recursing into its own factory, is a process-wide singleton, and does not resolve scoped services from the root.
    /// </summary>
    [Fact]
    public async Task AddGatewayCoreServices_ResolveUsageTrackingService_ReturnsSingletonDecorator()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=127.0.0.1;Database=gateway_test;Integrated Security=true;TrustServerCertificate=true",
                ["Gateway:Id"] = "test"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGatewayCoreServices(configuration);

        // ValidateScopes makes resolving a scoped service from the root provider throw, which is what a
        // singleton decorator capturing scoped dependencies would do. ValidateOnBuild is left off because
        // unrelated registrations (e.g. IEventPublisher) are not part of this test's configuration.
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        // Act
        var resolved = provider.GetRequiredService<IUsageTrackingService>();
        using var scope = provider.CreateScope();
        var resolvedInScope = scope.ServiceProvider.GetRequiredService<IUsageTrackingService>();

        // Assert
        resolved.Should().BeOfType<BufferedUsageTrackingService>();
        resolvedInScope.Should().BeSameAs(resolved);
    }

    private BufferedUsageTrackingService CreateSut()
        => new(
            _innerMock.Object,
            _repositoryMock.Object,
            new BufferedUsageTrackingService.BufferedUsageTrackingOptions(),
            NullLogger<BufferedUsageTrackingService>.Instance);
}
