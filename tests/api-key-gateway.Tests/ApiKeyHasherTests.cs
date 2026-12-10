using System;
using System.Text;
using ApiKeyGateway.Utilities;
using Xunit;

namespace api_key_gateway.Tests;

public class ApiKeyHasherTests
{
    private readonly IApiKeyHasher _hasher = ApiKeyHasherFactory.Create();

    [Fact]
    public void Hash_ProducesSameOutputForSameInput_DeterministicAndVerifySucceeds()
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";

        // Act
        string hash1 = _hasher.Hash(apiKey);
        string hash2 = _hasher.Hash(apiKey);

        // Assert
        Assert.Equal(hash1, hash2);
        Assert.True(_hasher.Verify(apiKey, hash1));
        Assert.True(_hasher.Verify(apiKey, hash2));
    }

    [Fact]
    public void Hash_IsStableAcrossInstances()
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";
        IApiKeyHasher first = ApiKeyHasherFactory.Create();
        IApiKeyHasher second = ApiKeyHasherFactory.Create();

        // Act
        string hashFromFirst = first.Hash(apiKey);
        string hashFromSecond = second.Hash(apiKey);

        // Assert
        Assert.Equal(hashFromFirst, hashFromSecond);
        Assert.True(second.Verify(apiKey, hashFromFirst));
    }

    [Fact]
    public void Hash_ProducesV2Sha256Digest_ForKnownInput()
    {
        // Arrange: base64(SHA-256("abc"))
        const string expected = "v2$ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=";

        // Act
        string hash = _hasher.Hash("abc");

        // Assert
        Assert.Equal(expected, hash);
        Assert.Equal("v2", _hasher.GetHashVersion(hash));
    }

    [Fact]
    public void Verify_ReturnsTrueForHashOfSameKey()
    {
        // Arrange
        string apiKey = "AbCdEfGh0123456789AbCdEfGh012345";

        // Act
        bool result = _hasher.Verify(apiKey, _hasher.Hash(apiKey));

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void Verify_ReturnsFalseForWrongKeyAgainstV2Hash()
    {
        // Arrange
        string storedHash = _hasher.Hash("correct-key-value");

        // Act
        bool result = _hasher.Verify("wrong-key-value", storedHash);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Verify_ReturnsTrueForSaltedV1Hash()
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";
        string v1Hash = _hasher.HashWithVersion(apiKey, "v1");

        // Act
        bool matches = _hasher.Verify(apiKey, v1Hash);
        bool wrongKeyMatches = _hasher.Verify("wrong-key-456$%^", v1Hash);

        // Assert
        Assert.True(matches);
        Assert.False(wrongKeyMatches);
    }

    [Theory]
    [InlineData("legacyhashwithoutversion")]
    [InlineData("v2$")]
    [InlineData("v2$AAAA")]
    [InlineData("v2$not base64 !!")]
    [InlineData("v9$abc")]
    [InlineData("v1$onlytwoparts")]
    [InlineData("v1$a$b$c")]
    [InlineData("v1$!!!$!!!")]
    public void Verify_ReturnsFalseForMalformedStoredHash(string storedHash)
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";

        // Act
        bool result = _hasher.Verify(apiKey, storedHash);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Verify_ReturnsFalseForWrongKeyAndTamperedHash()
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";
        string wrongKey = "wrong-key-456$%^";
        string correctHash = _hasher.Hash(apiKey);

        // Act & Assert
        // Wrong key
        Assert.False(_hasher.Verify(wrongKey, correctHash));

        // Tampered hash
        string tamperedHash = correctHash.Substring(0, correctHash.Length - 1) + "x";
        Assert.False(_hasher.Verify(apiKey, tamperedHash));
    }

    [Fact]
    public void Hash_ThrowsArgumentException_OnNullOrEmptyInput()
    {
        // Arrange
        IApiKeyHasher hasher = ApiKeyHasherFactory.Create();

        // Act & Assert
        Assert.ThrowsAny<ArgumentException>(() => hasher.Hash(null!));
        Assert.ThrowsAny<ArgumentException>(() => hasher.Hash(string.Empty));
    }

    [Fact]
    public void Verify_ThrowsArgumentException_OnNullOrEmptyInputs()
    {
        // Arrange
        IApiKeyHasher hasher = ApiKeyHasherFactory.Create();
        string validHash = _hasher.Hash("valid-key");

        // Act & Assert
        Assert.ThrowsAny<ArgumentException>(() => hasher.Verify(null!, validHash));
        Assert.ThrowsAny<ArgumentException>(() => hasher.Verify(string.Empty, validHash));
        Assert.ThrowsAny<ArgumentException>(() => hasher.Verify("valid-key", null!));
        Assert.ThrowsAny<ArgumentException>(() => hasher.Verify("valid-key", string.Empty));
    }

    [Fact]
    public void GetHashVersion_ThrowsArgumentException_OnNullOrEmptyInput()
    {
        // Arrange
        IApiKeyHasher hasher = ApiKeyHasherFactory.Create();

        // Act & Assert
        Assert.ThrowsAny<ArgumentException>(() => hasher.GetHashVersion(null!));
        Assert.ThrowsAny<ArgumentException>(() => hasher.GetHashVersion(string.Empty));
    }

    [Fact]
    public void GetHashVersion_ReturnsVersionPrefixForVersionedHash_AndEmptyStringForUnversioned()
    {
        // Arrange
        IApiKeyHasher hasher = ApiKeyHasherFactory.Create();
        string versionedHash = _hasher.HashWithVersion("test-key", "v2");
        string unversionedHash = "legacyhashwithoutversion"; // Simulate legacy format

        // Act
        string versionFromVersioned = hasher.GetHashVersion(versionedHash);
        string versionFromUnversioned = hasher.GetHashVersion(unversionedHash);

        // Assert
        Assert.Equal("v2", versionFromVersioned);
        Assert.Empty(versionFromUnversioned);
    }

    [Fact]
    public void HashWithVersion_ThrowsArgumentException_OnNullOrEmptyInputs()
    {
        // Arrange
        IApiKeyHasher hasher = ApiKeyHasherFactory.Create();

        // Act & Assert
        Assert.ThrowsAny<ArgumentException>(() => hasher.HashWithVersion(null!, "v1"));
        Assert.ThrowsAny<ArgumentException>(() => hasher.HashWithVersion(string.Empty, "v1"));
        Assert.ThrowsAny<ArgumentException>(() => hasher.HashWithVersion("test-key", null!));
        Assert.ThrowsAny<ArgumentException>(() => hasher.HashWithVersion("test-key", string.Empty));
    }

    [Fact]
    public void HashWithVersion_RoundTripsThroughVerify()
    {
        // Arrange
        string apiKey = "test-api-key-123!@#";
        string version = "v3";

        // Act
        string hashed = _hasher.HashWithVersion(apiKey, version);
        bool verifyResult = _hasher.Verify(apiKey, hashed);

        // Assert
        Assert.True(verifyResult);
        Assert.Equal(version, _hasher.GetHashVersion(hashed));
    }
}