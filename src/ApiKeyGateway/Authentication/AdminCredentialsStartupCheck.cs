// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using Microsoft.Extensions.Options;

namespace ApiKeyGateway.Authentication;

/// <summary>
/// Logs a single warning at startup when admin credentials are missing, since every
/// admin request will be rejected in that state.
/// </summary>
public sealed class AdminCredentialsStartupCheck : IHostedService
{
    private readonly IOptions<AdminCredentialsOptions> _options;
    private readonly ILogger<AdminCredentialsStartupCheck> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminCredentialsStartupCheck"/> class.
    /// </summary>
    /// <param name="options">Bound admin credentials.</param>
    /// <param name="logger">Logger for the startup warning.</param>
    public AdminCredentialsStartupCheck(
        IOptions<AdminCredentialsOptions> options,
        ILogger<AdminCredentialsStartupCheck> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Value.IsConfigured)
        {
            _logger.LogWarning(
                "Gateway:AdminCredentials is not configured; all administrative API requests will be rejected");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
