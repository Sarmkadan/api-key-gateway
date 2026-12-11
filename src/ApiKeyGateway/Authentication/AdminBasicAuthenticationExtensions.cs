// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace ApiKeyGateway.Authentication;

/// <summary>
/// Registration helpers for the administrative HTTP Basic authentication scheme.
/// </summary>
public static class AdminBasicAuthenticationExtensions
{
    /// <summary>
    /// Registers the <see cref="AdminBasicAuthenticationHandler"/> scheme, its bound credentials,
    /// the startup credentials check, and authorization services.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configuration">Configuration containing the <c>Gateway:AdminCredentials</c> section.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddAdminBasicAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<AdminCredentialsOptions>()
            .Bind(configuration.GetSection(AdminCredentialsOptions.SectionName));
        services.AddHostedService<AdminCredentialsStartupCheck>();

        services.AddAuthentication(AdminBasicAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AdminBasicAuthenticationHandler>(
                AdminBasicAuthenticationHandler.SchemeName,
                _ => { });
        services.AddAuthorization();

        return services;
    }
}
