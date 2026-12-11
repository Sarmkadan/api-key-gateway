// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace ApiKeyGateway.Configuration;

/// <summary>
/// Options controlling API key rotation defaults.
/// Bound from the "Gateway:KeyRotation" configuration section.
/// </summary>
public class KeyRotationOptions
{
    /// <summary>Configuration section name the options are bound from.</summary>
    public const string SectionName = "Gateway:KeyRotation";

    /// <summary>
    /// Number of days the old key keeps working after a rotation. Must be zero or greater.
    /// Zero revokes the old key immediately. The default of zero preserves immediate revocation.
    /// </summary>
    public int GracePeriodDays { get; set; }
}
