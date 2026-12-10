// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using System.Net;
using System.Threading.Tasks;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Middleware;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

public class ClientIpResolutionTests
{
    private const string ApiKeyHeader = "X-API-Key";
    private const string ValidLookingKey = "test-key-0123456789abcdef";

    /// <summary>
    /// Runs the middleware for a request from <paramref name="peer"/> and returns the ipAddress
    /// passed to <see cref="IAuthenticationService.AuthenticateAsync"/>.
    /// </summary>
    private static async Task<string?> CaptureClientIpAsync(
        IPAddress peer,
        string? forwardedFor = null,
        params string[] trustedProxies)
    {
        string? capturedIp = null;
        var authMock = new Mock<IAuthenticationService>();
        authMock
            .Setup(a => a.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string?>((_, ip) => capturedIp = ip)
            .ReturnsAsync(AuthenticationResult.FailureResult(AuthenticationFailureReason.ApiKeyNotFound));

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;
        context.Request.Headers[ApiKeyHeader] = ValidLookingKey;
        if (forwardedFor != null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        var config = new ApiKeyGateway.Configuration.GatewayConfiguration();
        config.TrustedProxies.AddRange(trustedProxies);

        var middleware = new ApiKeyAuthenticationMiddleware(
            _ => Task.CompletedTask,
            NullLogger<ApiKeyAuthenticationMiddleware>.Instance,
            config);

        await middleware.InvokeAsync(
            context,
            authMock.Object,
            new Mock<IUsageTrackingService>().Object,
            new Mock<IRateLimitingService>().Object,
            new Mock<IUsageQuotaService>().Object,
            new Mock<IQuotaAlertEvaluator>().Object);

        return capturedIp;
    }

    [Fact]
    public async Task InvokeAsync_IgnoresForwardedFor_WhenPeerIsNotTrustedProxy()
    {
        // Arrange
        var peer = IPAddress.Parse("198.51.100.20");

        // Act
        var ip = await CaptureClientIpAsync(peer, forwardedFor: "10.0.0.5", trustedProxies: "10.0.0.1");

        // Assert
        ip.Should().Be("198.51.100.20");
    }

    [Fact]
    public async Task InvokeAsync_HonoursForwardedFor_WhenPeerIsTrustedProxy()
    {
        // Arrange
        var peer = IPAddress.Parse("10.0.0.1");

        // Act
        var ip = await CaptureClientIpAsync(peer, forwardedFor: "203.0.113.7", trustedProxies: "10.0.0.1");

        // Assert
        ip.Should().Be("203.0.113.7");
    }

    [Fact]
    public async Task InvokeAsync_ReturnsRightmostUntrustedHop_WhenChainPassesThroughMultipleProxies()
    {
        // Arrange: the leftmost entry is client-supplied and must not win over the hop the trusted proxy appended.
        var peer = IPAddress.Parse("10.0.0.1");

        // Act
        var ip = await CaptureClientIpAsync(
            peer,
            forwardedFor: "192.0.2.66, 203.0.113.7, 10.0.0.2",
            trustedProxies: new[] { "10.0.0.1", "10.0.0.0/24" });

        // Assert
        ip.Should().Be("203.0.113.7");
    }

    [Fact]
    public async Task InvokeAsync_NormalisesIPv4MappedPeer_WhenNoProxyIsTrusted()
    {
        // Arrange: dual-stack sockets report IPv4 peers as ::ffff:a.b.c.d.
        var peer = IPAddress.Parse("::ffff:10.0.0.1");

        // Act
        var ip = await CaptureClientIpAsync(peer);

        // Assert
        ip.Should().Be("10.0.0.1");
    }

    [Fact]
    public async Task InvokeAsync_MatchesIPv4MappedPeerAgainstIPv4TrustedProxy()
    {
        // Arrange
        var peer = IPAddress.Parse("::ffff:10.0.0.1");

        // Act
        var ip = await CaptureClientIpAsync(peer, forwardedFor: "203.0.113.7", trustedProxies: "10.0.0.1");

        // Assert
        ip.Should().Be("203.0.113.7");
    }

    [Fact]
    public async Task InvokeAsync_FallsBackToPeer_WhenForwardedForHasNoParsableEntry()
    {
        // Arrange
        var peer = IPAddress.Parse("10.0.0.1");

        // Act
        var ip = await CaptureClientIpAsync(peer, forwardedFor: "not-an-ip, ###", trustedProxies: "10.0.0.1");

        // Assert
        ip.Should().Be("10.0.0.1");
    }
}
