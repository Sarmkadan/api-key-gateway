// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Domain.Enums;

namespace ApiKeyGateway.Controllers;

/// <summary>
/// Declares that an admin action must be audited. The <see cref="AdminActionAuditFilter"/>
/// reads this attribute and records one audit entry (plus one structured log event) per request.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class AdminAuditAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AdminAuditAttribute"/> class.
    /// </summary>
    /// <param name="action">The audit action recorded for this endpoint.</param>
    public AdminAuditAttribute(AuditAction action)
    {
        Action = action;
    }

    /// <summary>The audit action recorded for this endpoint.</summary>
    public AuditAction Action { get; }

    /// <summary>
    /// Fixed target identifier recorded as the audit resource ID (for example <c>system</c>).
    /// Used when <see cref="TargetArgument"/> is not set or the argument is absent.
    /// </summary>
    public string? ResourceId { get; init; }

    /// <summary>
    /// Name of the action argument (usually a route value such as <c>apiKeyId</c>) whose value
    /// identifies the target of the action. Takes precedence over <see cref="ResourceId"/>.
    /// </summary>
    public string? TargetArgument { get; init; }
}
