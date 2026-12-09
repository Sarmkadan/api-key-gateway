// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Utilities;
using FluentAssertions;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for <see cref="AdminAuditRedactor"/>: secret-bearing fields are redacted before admin
/// action arguments reach logs or the audit store, while identifiers are kept.
/// </summary>
public class AdminAuditRedactorTests
{
    private sealed class NestedSecrets
    {
        public string Policy { get; init; } = string.Empty;
        public string? Password { get; init; }
    }

    private sealed class ActionBody
    {
        public string Policy { get; init; } = string.Empty;
        public string ApiKey { get; init; } = string.Empty;
        public int RequestsPerUnit { get; init; }
        public NestedSecrets? Nested { get; init; }
    }

    [Theory]
    [InlineData("password")]
    [InlineData("clientSecret")]
    [InlineData("accessToken")]
    [InlineData("apiKey")]
    [InlineData("api_key")]
    [InlineData("X-Api-Key")]
    [InlineData("keyHash")]
    [InlineData("Authorization")]
    [InlineData("cookie")]
    public void IsSensitiveField_ReturnsTrue_ForSecretBearingNames(string fieldName)
    {
        // Act
        var result = AdminAuditRedactor.IsSensitiveField(fieldName);

        // Assert
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("apiKeyId")]
    [InlineData("api_key_id")]
    [InlineData("resourceId")]
    [InlineData("policy")]
    [InlineData("format")]
    [InlineData("keyboard")]
    [InlineData("requestsPerUnit")]
    [InlineData("")]
    [InlineData(null)]
    public void IsSensitiveField_ReturnsFalse_ForIdentifiersAndPlainFields(string? fieldName)
    {
        // Act
        var result = AdminAuditRedactor.IsSensitiveField(fieldName);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Sanitize_RedactsValue_WhenFieldNameIsSensitive()
    {
        // Act
        var result = AdminAuditRedactor.Sanitize("apiKey", "sk-live-very-secret");

        // Assert
        result.Should().Be(AdminAuditRedactor.RedactedValue);
    }

    [Fact]
    public void Sanitize_KeepsNull_WhenSensitiveFieldIsNull()
    {
        // Act
        var result = AdminAuditRedactor.Sanitize("password", null);

        // Assert
        result.Should().BeNull();
    }

    [Theory]
    [InlineData("Bearer abc.def.ghi")]
    [InlineData("basic dXNlcjpwYXNz")]
    [InlineData("  Token 12345")]
    public void Sanitize_RedactsStringValue_WhenItIsAnAuthorizationValue(string value)
    {
        // Act
        var result = AdminAuditRedactor.Sanitize("note", value);

        // Assert
        result.Should().Be(AdminAuditRedactor.RedactedValue);
    }

    [Fact]
    public void Sanitize_TruncatesLongString_WhenLongerThanLimit()
    {
        // Arrange
        var longValue = new string('a', 1000);

        // Act
        var result = AdminAuditRedactor.Sanitize("note", longValue).Should().BeOfType<string>().Subject;

        // Assert
        result.Should().StartWith(new string('a', 256));
        result.Should().EndWith("...[truncated]");
        result.Length.Should().BeLessThan(longValue.Length);
    }

    [Fact]
    public void Sanitize_KeepsPrimitiveValues_Unchanged()
    {
        // Act & Assert
        AdminAuditRedactor.Sanitize("requestsPerUnit", 500).Should().Be(500);
        AdminAuditRedactor.Sanitize("enabled", true).Should().Be(true);
    }

    [Fact]
    public void Sanitize_FlattensObject_AndRedactsNestedSensitiveProperties()
    {
        // Arrange
        var body = new ActionBody
        {
            Policy = "free",
            ApiKey = "sk-live-very-secret",
            RequestsPerUnit = 100,
            Nested = new NestedSecrets { Policy = "nested", Password = "hunter2" }
        };

        // Act
        var result = AdminAuditRedactor.Sanitize("request", body).Should().BeOfType<Dictionary<string, object?>>().Subject;

        // Assert
        result["Policy"].Should().Be("free");
        result["ApiKey"].Should().Be(AdminAuditRedactor.RedactedValue);
        result["RequestsPerUnit"].Should().Be(100);

        var nested = result["Nested"].Should().BeOfType<Dictionary<string, object?>>().Subject;
        nested["Policy"].Should().Be("nested");
        nested["Password"].Should().Be(AdminAuditRedactor.RedactedValue);
    }

    [Fact]
    public void Sanitize_RedactsWholeObject_WhenContainerNameIsSensitive()
    {
        // Act: a "Credentials" container is secret by name, so its contents are not inspected or emitted.
        var result = AdminAuditRedactor.Sanitize("Credentials", new NestedSecrets { Policy = "visible", Password = "hunter2" });

        // Assert
        result.Should().Be(AdminAuditRedactor.RedactedValue);
    }

    [Fact]
    public void Sanitize_SummarizesCollections_WithoutEnumeratingContents()
    {
        // Act
        var result = AdminAuditRedactor.Sanitize("ids", new List<string> { "a", "b" });

        // Assert
        result.Should().Be("[collection:2]");
    }

    [Fact]
    public void SanitizeArguments_RedactsOnlySensitiveNames_AndKeepsIdentifiers()
    {
        // Arrange
        var arguments = new Dictionary<string, object?>
        {
            ["apiKeyId"] = "key-1",
            ["apiKey"] = "sk-live-very-secret",
            ["format"] = "csv",
            ["startDate"] = null
        };

        // Act
        var result = AdminAuditRedactor.SanitizeArguments(arguments);

        // Assert
        result.Should().HaveCount(4);
        result["apiKeyId"].Should().Be("key-1");
        result["apiKey"].Should().Be(AdminAuditRedactor.RedactedValue);
        result["format"].Should().Be("csv");
        result["startDate"].Should().BeNull();
    }

    [Fact]
    public void SanitizeArguments_Throws_WhenArgumentsNull()
    {
        // Act
        var act = () => AdminAuditRedactor.SanitizeArguments(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }
}
