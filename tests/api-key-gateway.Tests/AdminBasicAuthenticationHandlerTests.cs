// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ApiKeyGateway.Authentication;
using ApiKeyGateway.Middleware;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for HTTP Basic admin authentication on a minimal TestHost.
/// </summary>
public class AdminBasicAuthenticationHandlerTests
{
    private const string AdminUser = "admin";
    private const string AdminPassword = "test-only-password";
    private const string ProtectedPath = "/admin/ping";

    [Fact]
    public async Task Request_WithoutAuthorizationHeader_Returns401WithBasicChallenge()
    {
        // Arrange
        await using var app = await StartHostAsync(ConfiguredSettings());
        using var client = app.GetTestClient();

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().ContainSingle()
            .Which.ToString().Should().Be("Basic realm=\"ApiKeyGateway\"");
    }

    [Fact]
    public async Task Request_WithWrongPassword_Returns401()
    {
        // Arrange
        await using var app = await StartHostAsync(ConfiguredSettings());
        using var client = app.GetTestClient();
        SetBasicHeader(client, AdminUser, "not-the-password");

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Request_WithCorrectCredentials_Returns200()
    {
        // Arrange
        await using var app = await StartHostAsync(ConfiguredSettings());
        using var client = app.GetTestClient();
        SetBasicHeader(client, AdminUser, AdminPassword);

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Request_WithMalformedBase64_Returns401()
    {
        // Arrange
        await using var app = await StartHostAsync(ConfiguredSettings());
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "%%%not-base64%%%");

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Request_WhenCredentialsNotConfigured_Returns401EvenWithAnyCredentials()
    {
        // Arrange
        await using var app = await StartHostAsync(new Dictionary<string, string?>());
        using var client = app.GetTestClient();
        SetBasicHeader(client, AdminUser, AdminPassword);

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ApiKeyMiddleware_WithBasicAuthorization_DoesNotTreatCredentialsAsApiKey()
    {
        // Arrange
        var authenticationService = new Mock<IAuthenticationService>(MockBehavior.Loose);
        await using var app = await StartApiKeyHostAsync(authenticationService);
        using var client = app.GetTestClient();
        SetBasicHeader(client, AdminUser, AdminPassword);

        // Act
        var response = await client.GetAsync(ProtectedPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        authenticationService.Verify(
            a => a.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string?>()),
            Times.Never);
    }

    private static Dictionary<string, string?> ConfiguredSettings() => new()
    {
        ["Gateway:AdminCredentials:Username"] = AdminUser,
        ["Gateway:AdminCredentials:Password"] = AdminPassword
    };

    private static void SetBasicHeader(HttpClient client, string user, string password)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", encoded);
    }

    private static async Task<WebApplication> StartHostAsync(IDictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAdminBasicAuthentication(configuration);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet(ProtectedPath, () => Results.Ok("pong"))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = AdminBasicAuthenticationHandler.SchemeName
            });

        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartApiKeyHostAsync(Mock<IAuthenticationService> authenticationService)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(authenticationService.Object);
        builder.Services.AddScoped(_ => new Mock<IUsageTrackingService>().Object);
        builder.Services.AddScoped(_ => new Mock<IRateLimitingService>().Object);
        builder.Services.AddScoped(_ => new Mock<IUsageQuotaService>().Object);
        builder.Services.AddScoped(_ => new Mock<IQuotaAlertEvaluator>().Object);

        var app = builder.Build();
        app.UseMiddleware<ApiKeyAuthenticationMiddleware>();
        app.MapGet(ProtectedPath, () => Results.Ok("pong"));

        await app.StartAsync();
        return app;
    }
}
