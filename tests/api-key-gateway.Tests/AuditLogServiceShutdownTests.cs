// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Repositories;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for the channel-based write path of <see cref="AuditLogService"/>: shutdown draining,
/// retry of failed writes, and post-disposal behaviour.
/// </summary>
public class AuditLogServiceShutdownTests
{
    private static AuditLog CreateLog(int index) => new()
    {
        Id = $"log-{index}",
        ResourceId = $"key-{index}",
        ResourceType = "ApiKey",
        Action = AuditAction.KeyUsed,
        IsSuccess = true
    };

    /// <summary>
    /// Tests that <see cref="AuditLogService.Dispose()"/> persists entries that were logged but never flushed explicitly.
    /// Verifies that no audit entry is lost on graceful shutdown.
    /// </summary>
    [Fact]
    public async Task Dispose_EntriesNotYetFlushed_PersistsAllEntries()
    {
        // Arrange
        var repositoryMock = new Mock<IAuditLogRepository>();
        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<AuditLog>()))
            .Returns(Task.CompletedTask);
        var sut = new AuditLogService(repositoryMock.Object, new Mock<ILogger<AuditLogService>>().Object);

        // Act
        for (var i = 0; i < 120; i++)
        {
            await sut.LogAsync(CreateLog(i));
        }

        sut.Dispose();

        // Assert
        repositoryMock.Verify(r => r.CreateAsync(It.IsAny<AuditLog>()), Times.Exactly(120));
    }

    /// <summary>
    /// Tests that <see cref="AuditLogService.LogAsync(AuditLog)"/> persists an entry directly when called after disposal.
    /// Verifies that entries arriving during or after shutdown are not silently discarded.
    /// </summary>
    [Fact]
    public async Task LogAsync_AfterDispose_PersistsEntryDirectly()
    {
        // Arrange
        var repositoryMock = new Mock<IAuditLogRepository>();
        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<AuditLog>()))
            .Returns(Task.CompletedTask);
        var sut = new AuditLogService(repositoryMock.Object, new Mock<ILogger<AuditLogService>>().Object);
        sut.Dispose();

        // Act
        await sut.LogAsync(CreateLog(1));

        // Assert
        repositoryMock.Verify(r => r.CreateAsync(It.Is<AuditLog>(l => l.Id == "log-1")), Times.Once);
    }

    /// <summary>
    /// Tests that a failed write keeps the entry buffered so the next flush persists it.
    /// Verifies that transient store failures do not drop audit entries.
    /// </summary>
    [Fact]
    public async Task FlushAsync_WriteFailsOnce_EntryIsRetriedOnNextFlush()
    {
        // Arrange
        var repositoryMock = new Mock<IAuditLogRepository>();
        var attempts = 0;
        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<AuditLog>()))
            .Returns<AuditLog>(_ => ++attempts == 1
                ? Task.FromException(new InvalidOperationException("transient failure"))
                : Task.CompletedTask);

        using var sut = new AuditLogService(repositoryMock.Object, new Mock<ILogger<AuditLogService>>().Object);
        await sut.LogAsync(CreateLog(1));

        // Act
        await sut.FlushAsync();
        await sut.FlushAsync();

        // Assert
        repositoryMock.Verify(r => r.CreateAsync(It.IsAny<AuditLog>()), Times.Exactly(2));
        attempts.Should().Be(2);
    }

    /// <summary>
    /// Tests that more entries than one batch are all persisted by a single <see cref="AuditLogService.FlushAsync"/> call.
    /// Verifies that buffered flushing writes in batches of 50 without losing entries beyond the first batch.
    /// </summary>
    [Fact]
    public async Task FlushAsync_MoreThanOneBatchQueued_PersistsEverything()
    {
        // Arrange
        var repositoryMock = new Mock<IAuditLogRepository>();
        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<AuditLog>()))
            .Returns(Task.CompletedTask);

        using var sut = new AuditLogService(repositoryMock.Object, new Mock<ILogger<AuditLogService>>().Object);
        for (var i = 0; i < 175; i++)
        {
            await sut.LogAsync(CreateLog(i));
        }

        // Act
        await sut.FlushAsync();

        // Assert
        repositoryMock.Verify(r => r.CreateAsync(It.IsAny<AuditLog>()), Times.Exactly(175));
    }

    /// <summary>
    /// Tests that disposing a service that never logged anything completes without starting a flusher or writing.
    /// Verifies the lazy-start path allocates no background work for idle instances.
    /// </summary>
    [Fact]
    public void Dispose_NeverLogged_DoesNotWriteToRepository()
    {
        // Arrange
        var repositoryMock = new Mock<IAuditLogRepository>();
        var sut = new AuditLogService(repositoryMock.Object, new Mock<ILogger<AuditLogService>>().Object);

        // Act
        var act = () => sut.Dispose();

        // Assert
        act.Should().NotThrow();
        repositoryMock.Verify(r => r.CreateAsync(It.IsAny<AuditLog>()), Times.Never);
    }
}
