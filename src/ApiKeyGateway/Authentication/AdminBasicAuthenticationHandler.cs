// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using ApiKeyGateway.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace ApiKeyGateway.Authentication;

/// <summary>
/// Authenticates administrative requests with HTTP Basic credentials compared against
/// <see cref="AdminCredentialsOptions"/>. Fails closed: when no credentials are configured,
/// every attempt is rejected. Successful requests receive a principal with role <c>Admin</c>.
/// The supplied header and password are never logged.
/// </summary>
public sealed class AdminBasicAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>Authentication scheme name used by <c>[Authorize(AuthenticationSchemes = ...)]</c>.</summary>
    public const string SchemeName = "AdminBasic";

    /// <summary>Role assigned to authenticated administrators.</summary>
    public const string AdminRole = "Admin";

    private const string BasicPrefix = "Basic ";
    private const string Realm = "ApiKeyGateway";

    private readonly IOptionsMonitor<AdminCredentialsOptions> _credentials;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminBasicAuthenticationHandler"/> class.
    /// </summary>
    /// <param name="options">Scheme options monitor.</param>
    /// <param name="logger">Logger factory for the authentication handler.</param>
    /// <param name="encoder">URL encoder required by the base handler.</param>
    /// <param name="credentials">Monitor for the configured admin credentials.</param>
    public AdminBasicAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptionsMonitor<AdminCredentialsOptions> credentials)
        : base(options, logger, encoder)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    }

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authorization) ||
            !authorization.StartsWith(BasicPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var expected = _credentials.CurrentValue;
        if (!expected.IsConfigured)
        {
            return Task.FromResult(AuthenticateResult.Fail("Admin credentials are not configured."));
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(authorization[BasicPrefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return Task.FromResult(AuthenticateResult.Fail("Malformed Basic credentials."));
        }

        // RFC 7617: the user-id cannot contain a colon, so split at the first one; the password may contain colons.
        var separator = Array.IndexOf(decoded, (byte)':');
        if (separator < 0)
        {
            return Task.FromResult(AuthenticateResult.Fail("Malformed Basic credentials."));
        }

        var suppliedUser = decoded[..separator];
        var suppliedPassword = decoded[(separator + 1)..];

        // Both comparisons run unconditionally so timing does not reveal which part matched.
        var userMatches = CryptographicOperations.FixedTimeEquals(suppliedUser, Encoding.UTF8.GetBytes(expected.Username!));
        var passwordMatches = CryptographicOperations.FixedTimeEquals(suppliedPassword, Encoding.UTF8.GetBytes(expected.Password!));
        if (!(userMatches & passwordMatches))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid admin credentials."));
        }

        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimsIdentity.DefaultNameClaimType, expected.Username!),
                new Claim(ClaimsIdentity.DefaultRoleClaimType, AdminRole)
            },
            SchemeName);

        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    /// <inheritdoc />
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Basic realm=\"{Realm}\"";
        return Task.CompletedTask;
    }
}
