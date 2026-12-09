// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using ApiKeyGateway.Controllers;
using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Repositories;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for the audit search and audit export actions of <see cref="AdminController"/>:
/// they return the expected result shape and forward the request cancellation token to the repository.
/// </summary>
public class AdminControllerAuditExportTests
{
    private static readonly DateTime FromUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ToUtc = new(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ILogger<AdminController>> _loggerMock = new();
    private readonly Mock<IMetricsCollectionService> _metricsMock = new();
    private readonly Mock<IDataExportService> _exportMock = new();
    private readonly Mock<IAuditLogRepository> _auditMock = new();
    private readonly Mock<IRateLimitingService> _rateLimitingMock = new();

    private AdminController CreateController()
    {
        var controller = new AdminController(
            _loggerMock.Object,
            _metricsMock.Object,
            _exportMock.Object,
            _auditMock.Object,
            _rateLimitingMock.Object,
            Options.Create(new RateLimitingOptions()));

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    [Fact]
    public async Task SearchAuditLogs_ForwardsCancellationToken_ToRepository()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var logs = new List<AuditLog>();
        _auditMock
            .Setup(r => r.SearchAsync(AuditAction.RateLimitOverrideUpdated, FromUtc, ToUtc, 25, cts.Token))
            .ReturnsAsync(logs);
        var controller = CreateController();

        // Act
        var result = await controller.SearchAuditLogs(
            nameof(AuditAction.RateLimitOverrideUpdated), FromUtc, ToUtc, 25, cts.Token);

        // Assert
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(logs);
        _auditMock.Verify(r => r.SearchAsync(AuditAction.RateLimitOverrideUpdated, FromUtc, ToUtc, 25, cts.Token), Times.Once);
    }

    [Fact]
    public async Task SearchAuditLogs_ReturnsBadRequest_WhenActionMissing()
    {
        // Arrange
        var controller = CreateController();

        // Act
        var result = await controller.SearchAuditLogs(null, FromUtc, ToUtc);

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
        _auditMock.Verify(
            r => r.SearchAsync(It.IsAny<AuditAction>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExportAuditLogsByResource_ForwardsCancellationToken_ToRepository()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        _auditMock
            .Setup(r => r.ExportByResourceIdToXmlAsync("key-1", 50, cts.Token))
            .ReturnsAsync("<AuditLogs />");
        var controller = CreateController();

        // Act
        var result = await controller.ExportAuditLogsByResource("key-1", 50, cts.Token);

        // Assert
        var file = result.Should().BeOfType<FileContentResult>().Subject;
        file.ContentType.Should().Be("application/xml");
        _auditMock.Verify(r => r.ExportByResourceIdToXmlAsync("key-1", 50, cts.Token), Times.Once);
    }

    [Fact]
    public async Task ExportAuditLogsByPeriod_ForwardsCancellationToken_ToRepository()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        _auditMock
            .Setup(r => r.ExportByDateRangeToXmlAsync(FromUtc, ToUtc, 100, cts.Token))
            .ReturnsAsync("<AuditLogs />");
        var controller = CreateController();

        // Act
        var result = await controller.ExportAuditLogsByPeriod(FromUtc, ToUtc, 100, cts.Token);

        // Assert
        var file = result.Should().BeOfType<FileContentResult>().Subject;
        file.ContentType.Should().Be("application/xml");
        _auditMock.Verify(r => r.ExportByDateRangeToXmlAsync(FromUtc, ToUtc, 100, cts.Token), Times.Once);
    }

    [Fact]
    public async Task ExportAuditLogsByPeriod_ReturnsBadRequest_WhenEndBeforeStart()
    {
        // Arrange
        var controller = CreateController();

        // Act
        var result = await controller.ExportAuditLogsByPeriod(ToUtc, FromUtc);

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
        _auditMock.Verify(
            r => r.ExportByDateRangeToXmlAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetStats_ReturnsOk_WhenCalledAsync()
    {
        // Arrange
        _metricsMock.Setup(m => m.GetSnapshot()).Returns(new MetricsSnapshot());
        var controller = CreateController();

        // Act
        var result = await controller.GetStats();

        // Assert
        result.Should().BeOfType<OkObjectResult>();
    }
}
