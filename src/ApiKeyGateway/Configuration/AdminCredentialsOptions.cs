// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace ApiKeyGateway.Configuration;

/// <summary>
/// Credentials for HTTP Basic authentication of the administrative API.
/// Bound from the <c>Gateway:AdminCredentials</c> configuration section.
/// </summary>
public sealed class AdminCredentialsOptions
{
    /// <summary>Configuration section name the options are bound from.</summary>
    public const string SectionName = "Gateway:AdminCredentials";

    /// <summary>
    /// Expected admin user name, compared byte-for-byte as UTF-8. Null or empty
    /// disables admin access entirely (every attempt is rejected).
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Expected admin password, compared byte-for-byte as UTF-8. Null or empty
    /// disables admin access entirely (every attempt is rejected).
    /// </summary>
    public string? Password { get; set; }

    /// <summary>
    /// Gets a value indicating whether both <see cref="Username"/> and <see cref="Password"/> are set.
    /// </summary>
    public bool IsConfigured => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}
