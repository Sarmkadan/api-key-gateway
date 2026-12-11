// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Text.Json;
using ApiKeyGateway.Controllers;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Contains tests for <see cref="ApiKeysController"/> verifying that the plaintext key is returned only by the create endpoint.
/// </summary>
public class ApiKeysControllerTests
{
    private const string PlaintextKey = "sk_AbCdEfGhIjKlMnOpQrStUvWxYz012345";

    private readonly Mock<IApiKeyService> _apiKeyServiceMock;
    private readonly ApiKeysController _sut;

    /// <summary>
    /// Initializes the controller under test with a mocked <see cref="IApiKeyService"/> and an HTTP context for response headers.
    /// </summary>
    public ApiKeysControllerTests()
    {
        _apiKeyServiceMock = new Mock<IApiKeyService>();
        _sut = new ApiKeysController(
            _apiKeyServiceMock.Object,
            new Mock<IApiKeyRotationService>().Object,
            NullLogger<ApiKeysController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static ApiKey CreateStoredKey() => new()
    {
        Id = "key-1",
        ConsumerId = "consumer-1",
        Name = "Test Key",
        KeyHash = "stored-hash",
        Prefix = PlaintextKey[..8],
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>
    /// Tests that <see cref="ApiKeysController.CreateKey"/> includes the plaintext key in the response body
    /// and sets <c>Cache-Control: no-store</c> so intermediaries do not cache it.
    /// </summary>
    [Fact]
    public async Task CreateKey_ValidRequest_ReturnsPlaintextKeyAndNoStoreHeader()
    {
        // Arrange
        _apiKeyServiceMock
            .Setup(s => s.CreateKeyWithSecretAsync("consumer-1", "Test Key", null))
            .ReturnsAsync(new CreatedApiKey(CreateStoredKey(), PlaintextKey));

        // Act
        var result = await _sut.CreateKey(new CreateKeyRequest { ConsumerId = "consumer-1", Name = "Test Key" });

        // Assert
        var created = result.Result.Should().BeOfType<CreatedAtActionResult>().Subject;
        var body = created.Value.Should().BeOfType<CreateKeyResponse>().Subject;
        body.Key.Should().Be(PlaintextKey);
        _sut.Response.Headers["Cache-Control"].ToString().Should().Be("no-store");
    }

    /// <summary>
    /// Tests that <see cref="ApiKeysController.GetKeyById"/> does not include the plaintext key or a key property in its response body.
    /// </summary>
    [Fact]
    public async Task GetKeyById_ExistingKey_BodyDoesNotContainPlaintextKey()
    {
        // Arrange
        _apiKeyServiceMock
            .Setup(s => s.GetByIdAsync("key-1"))
            .ReturnsAsync(CreateStoredKey());

        // Act
        var result = await _sut.GetKeyById("key-1");

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var json = JsonSerializer.Serialize(ok.Value);
        json.Should().NotContain(PlaintextKey);
        json.Should().NotContain("\"Key\"");
    }

    /// <summary>
    /// Tests that <see cref="ApiKeysController.GetConsumerKeys"/> does not include the plaintext key in any item of its response body.
    /// </summary>
    [Fact]
    public async Task GetConsumerKeys_ExistingKeys_BodyDoesNotContainPlaintextKey()
    {
        // Arrange
        _apiKeyServiceMock
            .Setup(s => s.GetConsumerKeysAsync("consumer-1"))
            .ReturnsAsync(new List<ApiKey> { CreateStoredKey() });

        // Act
        var result = await _sut.GetConsumerKeys("consumer-1");

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var json = JsonSerializer.Serialize(ok.Value);
        json.Should().NotContain(PlaintextKey);
        json.Should().NotContain("\"Key\"");
    }
}
