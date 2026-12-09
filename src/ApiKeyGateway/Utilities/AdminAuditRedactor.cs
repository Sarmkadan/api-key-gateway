// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;

namespace ApiKeyGateway.Utilities;

/// <summary>
/// Converts admin action arguments into loggable, redacted values. Secret-bearing fields
/// (passwords, tokens, API key material, authorization headers) are replaced with
/// <see cref="RedactedValue"/> before they reach logs or the audit store.
/// </summary>
public static class AdminAuditRedactor
{
    /// <summary>Placeholder written in place of any redacted value.</summary>
    public const string RedactedValue = "[REDACTED]";

    private const int MaxStringLength = 256;
    private const int MaxDepth = 3;
    private const string TruncatedSuffix = "...[truncated]";

    private static readonly Regex SecretNamePattern = new(
        @"(password|passwd|secret|token|credential|authorization|cookie|signature|private|connection)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex KeyNamePattern = new(
        @"(api[-_]?key|apikey|key[-_]?hash|^key$|[-_]key$|keymaterial|key[-_]?value)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex IdentifierSuffixPattern = new(
        @"(id|ids)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AuthSchemeValuePattern = new(
        @"^\s*(bearer|basic|digest|token)\s+\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Returns <see langword="true"/> when a field name denotes secret material that must never be logged.
    /// Identifier fields such as <c>apiKeyId</c> or <c>api_key_id</c> are not secret and are kept.
    /// </summary>
    /// <param name="fieldName">The field, property, or argument name.</param>
    /// <returns><see langword="true"/> if the value stored under this name must be redacted.</returns>
    public static bool IsSensitiveField(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        if (SecretNamePattern.IsMatch(fieldName))
        {
            return true;
        }

        return KeyNamePattern.IsMatch(fieldName) && !IdentifierSuffixPattern.IsMatch(fieldName);
    }

    /// <summary>
    /// Converts an argument value into a loggable representation. Sensitive named fields are
    /// redacted, strings are length-capped, authorization-style values are redacted, and
    /// complex objects are flattened into dictionaries of their public properties.
    /// </summary>
    /// <param name="fieldName">Name of the field the value belongs to (used for redaction).</param>
    /// <param name="value">The value to sanitize.</param>
    /// <returns>A sanitized value that is safe to log and store.</returns>
    public static object? Sanitize(string? fieldName, object? value)
    {
        return SanitizeInternal(fieldName, value, depth: 0);
    }

    /// <summary>
    /// Sanitizes a set of named arguments, redacting sensitive names.
    /// </summary>
    /// <param name="arguments">The named arguments to sanitize.</param>
    /// <returns>A new dictionary with sanitized values, keyed by the original names.</returns>
    public static Dictionary<string, object?> SanitizeArguments(IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            // Request cancellation tokens are infrastructure, not admin input; skip them so the
            // audit trail does not reflect over CancellationToken members.
            if (value is CancellationToken)
            {
                continue;
            }

            result[name] = Sanitize(name, value);
        }

        return result;
    }

    private static object? SanitizeInternal(string? fieldName, object? value, int depth)
    {
        if (IsSensitiveField(fieldName))
        {
            return value is null ? null : RedactedValue;
        }

        switch (value)
        {
            case null:
                return null;

            case string text:
                return SanitizeString(text);

            case bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                return value;

            case DateTime or DateTimeOffset or Guid or Enum:
                return value;

            case IDictionary dictionary:
                return SanitizeDictionary(dictionary, depth);

            case IEnumerable enumerable:
                return $"[collection:{CountItems(enumerable)}]";
        }

        if (depth >= MaxDepth)
        {
            return "[object]";
        }

        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            object? propertyValue;
            try
            {
                propertyValue = property.GetValue(value);
            }
            catch (TargetInvocationException)
            {
                continue;
            }

            properties[property.Name] = SanitizeInternal(property.Name, propertyValue, depth + 1);
        }

        return properties;
    }

    private static Dictionary<string, object?> SanitizeDictionary(IDictionary dictionary, int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            var name = entry.Key?.ToString() ?? string.Empty;
            result[name] = depth >= MaxDepth
                ? "[object]"
                : SanitizeInternal(name, entry.Value, depth + 1);
        }

        return result;
    }

    private static string SanitizeString(string text)
    {
        if (AuthSchemeValuePattern.IsMatch(text))
        {
            return RedactedValue;
        }

        return text.Length <= MaxStringLength
            ? text
            : string.Concat(text.AsSpan(0, MaxStringLength), TruncatedSuffix);
    }

    private static int CountItems(IEnumerable enumerable)
    {
        var count = 0;
        foreach (var _ in enumerable)
        {
            count++;
        }

        return count;
    }
}
