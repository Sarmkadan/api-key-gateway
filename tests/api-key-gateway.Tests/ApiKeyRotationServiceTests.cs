// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Contains unit tests for the <see cref="ApiKeyRotationService"/> class.
/// Tests the key rotation functionality including validation, key status checks,
/// and preservation of IP whitelists during rotation.
/// </summary>
public class ApiKeyRotationServiceTests
{
    private readonly Mock<IApiKeyService> _apiKeyServiceMock;
    private readonly Mock<IApiKeyRepository> _repositoryMock;
    private readonly Mock<ILogger<ApiKeyRotationService>> _loggerMock;
    private readonly ApiKeyRotationService _sut;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiKeyRotationServiceTests"/> class.
    /// Sets up mock dependencies for testing key rotation scenarios.
    /// </summary>
    public ApiKeyRotationServiceTests()
    {
        _apiKeyServiceMock = new Mock<IApiKeyService>();
        _repositoryMock = new Mock<IApiKeyRepository>();
        _loggerMock = new Mock<ILogger<ApiKeyRotationService>>();
        _sut = new ApiKeyRotationService(
            _apiKeyServiceMock.Object,
            _repositoryMock.Object,
            _loggerMock.Object);
    }

    /// <summary>
    /// Tests that rotating a non-existent key returns a failure result with appropriate error message.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_KeyNotFound_ReturnsFailureResult()
    {
        _loggerMock.Object.LogInformation("Starting test {TestMethod}", nameof(RotateKeyAsync_KeyNotFound_ReturnsFailureResult));
        // Arrange
        _repositoryMock
            .Setup(r => r.GetByIdAsync("missing"))
            .ReturnsAsync((ApiKey?)null);

        // Act
        var result = await _sut.RotateKeyAsync("missing");

        // Assert
        result.Success.Should().BeFalse();
        result.FailureReason.Should().Be("Key not found");
        _apiKeyServiceMock.Verify(s => s.CreateKeyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()), Times.Never);
        _loggerMock.Object.LogInformation("Finished test {TestMethod}", nameof(RotateKeyAsync_KeyNotFound_ReturnsFailureResult));
    }

    /// <summary>
    /// Tests that rotating an inactive key (e.g., revoked or expired) returns a failure result.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_InactiveKey_ReturnsFailureResult()
    {
        // Arrange
        var key = new ApiKey
        {
            Id = "key-001",
            ConsumerId = "consumer-1",
            Name = "Test Key",
            Status = Domain.Enums.ApiKeyStatus.Revoked
        };
        _repositoryMock.Setup(r => r.GetByIdAsync("key-001")).ReturnsAsync(key);

        // Act
        var result = await _sut.RotateKeyAsync("key-001");

        // Assert
        result.Success.Should().BeFalse();
        result.FailureReason.Should().Contain("not active");
        _apiKeyServiceMock.Verify(s => s.CreateKeyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()), Times.Never);
    }

    /// <summary>
    /// Tests that rotating an active key creates a new key and revokes the old one.
    /// Verifies the success result contains the old and new key IDs and consumer information.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_ActiveKey_CreatesNewKeyAndRevokesOld()
    {
        // Arrange
        var oldKey = new ApiKey
        {
            Id = "old-key",
            ConsumerId = "consumer-1",
            Name = "My Key",
            Status = Domain.Enums.ApiKeyStatus.Active,
            ExpiresAt = DateTime.UtcNow.AddDays(3),
            CreatedAt = DateTime.UtcNow.AddDays(-27)
        };

        var newKey = new ApiKey
        {
            Id = "new-key",
            ConsumerId = "consumer-1",
            Name = "My Key (rotated)",
            Status = Domain.Enums.ApiKeyStatus.Active,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };

        _repositoryMock.Setup(r => r.GetByIdAsync("old-key")).ReturnsAsync(oldKey);
        _repositoryMock.Setup(r => r.UpdateAsync(It.IsAny<ApiKey>())).Returns(Task.CompletedTask);
        _apiKeyServiceMock
            .Setup(s => s.CreateKeyAsync("consumer-1", It.IsAny<string>(), It.IsAny<int?>()))
            .ReturnsAsync(newKey);
        _apiKeyServiceMock
            .Setup(s => s.UpdateKeyMetadataAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(true);
        _apiKeyServiceMock.Setup(s => s.RevokeKeyAsync("old-key")).ReturnsAsync(true);

        // Act
        var result = await _sut.RotateKeyAsync("old-key");

        // Assert
        result.Success.Should().BeTrue();
        result.OldKeyId.Should().Be("old-key");
        result.NewKeyId.Should().Be("new-key");
        result.ConsumerId.Should().Be("consumer-1");
        _apiKeyServiceMock.Verify(s => s.RevokeKeyAsync("old-key"), Times.Once);
        _apiKeyServiceMock.Verify(s => s.CreateKeyAsync("consumer-1", It.IsAny<string>(), It.IsAny<int?>()), Times.Once);
    }

    /// <summary>
    /// Tests that rotating a key preserves the IP whitelist on the new key.
    /// Verifies that the IP whitelist from the old key is copied to the new key.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_PreservesIpWhitelistOnNewKey()
    {
        // Arrange
        var oldKey = new ApiKey
        {
            Id = "key-whitelist",
            ConsumerId = "consumer-2",
            Name = "Whitelisted Key",
            Status = Domain.Enums.ApiKeyStatus.Active,
            IpWhitelist = "10.0.0.1,192.168.1.100"
        };

        var newKey = new ApiKey
        {
            Id = "new-key-2",
            ConsumerId = "consumer-2",
            Name = "Whitelisted Key (rotated)"
        };

        _repositoryMock.Setup(r => r.GetByIdAsync("key-whitelist")).ReturnsAsync(oldKey);
        _repositoryMock.Setup(r => r.UpdateAsync(It.IsAny<ApiKey>())).Returns(Task.CompletedTask);
        _apiKeyServiceMock
            .Setup(s => s.CreateKeyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()))
            .ReturnsAsync(newKey);
        _apiKeyServiceMock.Setup(s => s.RevokeKeyAsync(It.IsAny<string>())).ReturnsAsync(true);

        // Act
        var result = await _sut.RotateKeyAsync("key-whitelist");

        // Assert
        result.Success.Should().BeTrue();
        newKey.IpWhitelist.Should().Be("10.0.0.1,192.168.1.100");
        _repositoryMock.Verify(r => r.UpdateAsync(It.Is<ApiKey>(k => k.IpWhitelist == "10.0.0.1,192.168.1.100")), Times.Once);
    }

    /// <summary>
    /// Tests that rotating expiring keys returns an empty list when no keys are expiring soon.
    /// </summary>
    [Fact]
    public async Task RotateExpiringSoonAsync_NoExpiringKeys_ReturnsEmptyList()
    {
        // Arrange
        _repositoryMock
            .Setup(r => r.GetKeysExpiringBeforeAsync(It.IsAny<DateTime>()))
            .ReturnsAsync([]);

        // Act
        var results = await _sut.RotateExpiringSoonAsync(7);

        // Assert
        results.Should().BeEmpty();
        _apiKeyServiceMock.Verify(s => s.CreateKeyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()), Times.Never);
    }

    /// <summary>
    /// Tests that rotating expiring keys processes each expiring key and creates replacements.
    /// Verifies that all expiring keys are rotated and success results are returned.
    /// </summary>
    [Fact]
    public async Task RotateExpiringSoonAsync_WithExpiringKeys_RotatesEachKey()
    {
        // Arrange
        var keys = new List<ApiKey>
        {
            new() { Id = "key-a", ConsumerId = "c1", Name = "Key A", Status = Domain.Enums.ApiKeyStatus.Active },
            new() { Id = "key-b", ConsumerId = "c2", Name = "Key B", Status = Domain.Enums.ApiKeyStatus.Active }
        };

        _repositoryMock
            .Setup(r => r.GetKeysExpiringBeforeAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(keys);

        foreach (var key in keys)
        {
            var localKey = key;
            _repositoryMock.Setup(r => r.GetByIdAsync(localKey.Id)).ReturnsAsync(localKey);
            var replacement = new ApiKey { Id = $"new-{localKey.Id}", ConsumerId = localKey.ConsumerId };
            _apiKeyServiceMock
                .Setup(s => s.CreateKeyAsync(localKey.ConsumerId, It.IsAny<string>(), It.IsAny<int?>()))
                .ReturnsAsync(replacement);
            _apiKeyServiceMock.Setup(s => s.RevokeKeyAsync(localKey.Id)).ReturnsAsync(true);
        }

        _repositoryMock.Setup(r => r.UpdateAsync(It.IsAny<ApiKey>())).Returns(Task.CompletedTask);

        // Act
        var results = await _sut.RotateExpiringSoonAsync(7);

        // Assert
        results.Should().HaveCount(2);
        results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
    }

    /// <summary>
    /// Tests that rotating a key with empty or null ID throws a validation exception.
    /// </summary>
    /// <param name="keyId">The key ID to test with (empty string or null).</param>
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task RotateKeyAsync_EmptyId_ThrowsValidationException(string? keyId)
    {
        var act = async () => await _sut.RotateKeyAsync(keyId!);
        await act.Should().ThrowAsync<ApiKeyGateway.Domain.Exceptions.ValidationException>();
    }

    /// <summary>
    /// Tests that a positive grace period keeps the old key unrevoked and moves its expiry to now + grace.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_WithGracePeriod_DoesNotRevokeOldKeyAndExpiresItAfterGrace()
    {
        // Arrange
        var oldKey = CreateActiveKey("old-key", expiresInDays: 30);
        SetUpRotation(oldKey, revokeUpdatesStatus: false);

        // Act
        var result = await _sut.RotateKeyAsync("old-key", null, TimeSpan.FromDays(7));

        // Assert
        result.Success.Should().BeTrue();
        _apiKeyServiceMock.Verify(s => s.RevokeKeyAsync(It.IsAny<string>()), Times.Never);
        oldKey.Status.Should().Be(Domain.Enums.ApiKeyStatus.Active);
        oldKey.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));
        result.OldKeyValidUntil.Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));
        _repositoryMock.Verify(r => r.UpdateAsync(It.Is<ApiKey>(k => k.Id == "old-key")), Times.Once);
    }

    /// <summary>
    /// Tests that a grace period does not extend an old key whose expiry is already sooner than the grace end.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_WithGracePeriod_KeepsEarlierExpiryOfOldKey()
    {
        // Arrange
        var oldKey = CreateActiveKey("old-key", expiresInDays: 2);
        var originalExpiry = oldKey.ExpiresAt;
        SetUpRotation(oldKey, revokeUpdatesStatus: false);

        // Act
        var result = await _sut.RotateKeyAsync("old-key", null, TimeSpan.FromDays(7));

        // Assert
        result.Success.Should().BeTrue();
        oldKey.ExpiresAt.Should().Be(originalExpiry);
        result.OldKeyValidUntil.Should().Be(originalExpiry);
        _apiKeyServiceMock.Verify(s => s.RevokeKeyAsync(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// Tests that a zero grace period revokes the old key immediately, as before.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_ZeroGracePeriod_RevokesOldKeyImmediately()
    {
        // Arrange
        var oldKey = CreateActiveKey("old-key", expiresInDays: 30);
        SetUpRotation(oldKey, revokeUpdatesStatus: true);

        // Act
        var result = await _sut.RotateKeyAsync("old-key", null, TimeSpan.Zero);

        // Assert
        result.Success.Should().BeTrue();
        result.OldKeyValidUntil.Should().BeNull();
        _apiKeyServiceMock.Verify(s => s.RevokeKeyAsync("old-key"), Times.Once);
    }

    /// <summary>
    /// Tests that the two-argument overload uses the grace period configured in <c>Gateway:KeyRotation</c>.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_TwoArgumentOverload_UsesConfiguredGracePeriod()
    {
        // Arrange
        var oldKey = CreateActiveKey("old-key", expiresInDays: 30);
        SetUpRotation(oldKey, revokeUpdatesStatus: false);
        var sut = new ApiKeyRotationService(
            _apiKeyServiceMock.Object,
            _repositoryMock.Object,
            _loggerMock.Object,
            Options.Create(new KeyRotationOptions { GracePeriodDays = 7 }));

        // Act
        var result = await sut.RotateKeyAsync("old-key");

        // Assert
        result.Success.Should().BeTrue();
        _apiKeyServiceMock.Verify(s => s.RevokeKeyAsync(It.IsAny<string>()), Times.Never);
        oldKey.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Tests that two parallel rotations of the same key, issued through two service instances, yield exactly one success.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_ParallelCallsOnSameKeyAcrossInstances_OnlyOneSucceeds()
    {
        // Arrange
        var oldKey = CreateActiveKey("old-key", expiresInDays: 30);
        SetUpRotation(oldKey, revokeUpdatesStatus: true);
        var sutA = new ApiKeyRotationService(_apiKeyServiceMock.Object, _repositoryMock.Object, _loggerMock.Object);
        var sutB = new ApiKeyRotationService(_apiKeyServiceMock.Object, _repositoryMock.Object, _loggerMock.Object);

        // Act
        var results = await Task.WhenAll(
            sutA.RotateKeyAsync("old-key", null, null),
            sutB.RotateKeyAsync("old-key", null, null));

        // Assert
        results.Count(r => r.Success).Should().Be(1);
        results.Count(r => !r.Success).Should().Be(1);
        _apiKeyServiceMock.Verify(s => s.CreateKeyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()), Times.Once);
    }

    /// <summary>
    /// Tests that a negative grace period is rejected with a validation exception.
    /// </summary>
    [Fact]
    public async Task RotateKeyAsync_NegativeGracePeriod_ThrowsValidationException()
    {
        var act = async () => await _sut.RotateKeyAsync("old-key", null, TimeSpan.FromDays(-1));
        await act.Should().ThrowAsync<ApiKeyGateway.Domain.Exceptions.ValidationException>();
    }

    private static ApiKey CreateActiveKey(string id, double expiresInDays) => new()
    {
        Id = id,
        ConsumerId = "consumer-1",
        Name = "My Key",
        Status = Domain.Enums.ApiKeyStatus.Active,
        CreatedAt = DateTime.UtcNow.AddDays(-1),
        ExpiresAt = DateTime.UtcNow.AddDays(expiresInDays)
    };

    /// <summary>
    /// Wires the mocks for a rotation of <paramref name="oldKey"/>. When <paramref name="revokeUpdatesStatus"/> is set,
    /// the revoke mock marks the key revoked so later lookups see it as inactive, as the real service does.
    /// </summary>
    private void SetUpRotation(ApiKey oldKey, bool revokeUpdatesStatus)
    {
        _repositoryMock.Setup(r => r.GetByIdAsync(oldKey.Id)).ReturnsAsync(oldKey);
        _repositoryMock.Setup(r => r.UpdateAsync(It.IsAny<ApiKey>())).Returns(Task.CompletedTask);
        _apiKeyServiceMock
            .Setup(s => s.CreateKeyAsync(oldKey.ConsumerId, It.IsAny<string>(), It.IsAny<int?>()))
            .ReturnsAsync(() => new ApiKey { Id = Guid.NewGuid().ToString(), ConsumerId = oldKey.ConsumerId });

        var revoke = _apiKeyServiceMock.Setup(s => s.RevokeKeyAsync(oldKey.Id));
        if (revokeUpdatesStatus)
        {
            revoke.Callback(() => oldKey.Status = Domain.Enums.ApiKeyStatus.Revoked);
        }

        revoke.ReturnsAsync(true);
    }
}
