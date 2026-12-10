// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// Handles webhook subscriptions and deliveries for domain events.
// When certain events occur (key created, quota exceeded), webhooks
// are delivered to configured endpoints. This enables real-time integrations.
// =============================================================================

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Events;
using ApiKeyGateway.Utilities;

namespace ApiKeyGateway.Integration;

/// <summary>
/// Production webhook handler with retry logic and HMAC signing.
/// Uses exponential backoff for retries to avoid overwhelming target services.
/// Registered as a singleton so subscriptions outlive the request that created them.
/// </summary>
public sealed class WebhookHandler : IWebhookHandler
{
    private readonly ILogger<WebhookHandler> _logger;
    private readonly ConcurrentDictionary<string, WebhookSubscription> _subscriptions = new();
    private readonly GatewayConfiguration _gatewayConfig;
    private readonly Func<HttpClient> _createWebhookClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookHandler"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="gatewayConfig">The gateway configuration providing retry settings.</param>
    /// <param name="webhookClientFactory">
    /// Optional factory creating the client for each delivery; defaults to <see cref="HttpClientFactory.CreateWebhookClient"/>.
    /// Each client is disposed after its delivery completes.
    /// </param>
    public WebhookHandler(
        ILogger<WebhookHandler> logger,
        GatewayConfiguration gatewayConfig,
        Func<HttpClient>? webhookClientFactory = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _gatewayConfig = gatewayConfig ?? throw new ArgumentNullException(nameof(gatewayConfig));
        _createWebhookClient = webhookClientFactory ?? HttpClientFactory.CreateWebhookClient;
    }

    /// <summary>
    /// Registers a webhook subscription for the given event types.
    /// </summary>
    /// <param name="url">The endpoint to deliver webhooks to. Must be an absolute https URL.</param>
    /// <param name="eventTypes">Names of the event types to subscribe to.</param>
    /// <param name="secret">Optional secret used to sign payloads with HMAC-SHA256.</param>
    /// <returns>The ID of the new subscription.</returns>
    /// <exception cref="ValidationException">Thrown when <paramref name="url"/> is not an absolute https URL.</exception>
    public Task<string> RegisterWebhookAsync(string url, string[] eventTypes, string? secret = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("URL cannot be empty", nameof(url));
        }

        // Validate URL is HTTPS for security (same rules as WebhookManager)
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("Webhook URLs must use HTTPS", nameof(url), url);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            throw new ValidationException("Invalid webhook URL format", nameof(url), url);
        }

        if (eventTypes == null || eventTypes.Length == 0)
        {
            throw new ArgumentException("At least one event type must be specified", nameof(eventTypes));
        }

        var subscription = new WebhookSubscription
        {
            Id = Guid.NewGuid().ToString(),
            Url = url,
            EventTypes = eventTypes,
            Secret = secret,
            RegisteredAt = DateTime.UtcNow,
            IsActive = true
        };

        _subscriptions[subscription.Id] = subscription;
        _logger.LogInformation(
            "Webhook registered: {Id} for events {Events} at {Url}",
            subscription.Id,
            string.Join(",", eventTypes),
            url);

        return Task.FromResult(subscription.Id);
    }

    /// <summary>
    /// Delivers an event to all active subscriptions interested in its event type.
    /// </summary>
    /// <typeparam name="T">The type of event being delivered.</typeparam>
    /// <param name="event">The event to deliver.</param>
    public async Task DeliverWebhookAsync<T>(T @event) where T : ApiKeyEvent
    {
        if (@event == null)
        {
            throw new ArgumentNullException(nameof(@event));
        }

        var eventTypeName = typeof(T).Name;

        // Find all subscriptions interested in this event
        var targetSubscriptions = _subscriptions.Values
            .Where(s => s.IsActive && s.EventTypes.Contains(eventTypeName))
            .ToList();

        if (!targetSubscriptions.Any())
        {
            _logger.LogDebug("No webhook subscriptions for event type {EventType}", eventTypeName);
            return;
        }

        var payload = JsonSerializationHelper.SerializeCompact(@event);
        var tasks = targetSubscriptions
            .Select(s => DeliverToEndpointSafelyAsync(s, payload, @event.EventId))
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Delivers to one endpoint and logs (rather than rethrows) any unexpected failure,
    /// so one bad endpoint cannot fault the delivery to the others.
    /// </summary>
    private async Task DeliverToEndpointSafelyAsync(WebhookSubscription subscription, string payload, Guid eventId)
    {
        try
        {
            await DeliverToEndpointAsync(subscription, payload, eventId);
        }
        catch (Exception ex)
        {
            RecordDelivery(subscription, succeeded: false);
            _logger.LogError(ex, "Unexpected error delivering webhook {SubscriptionId}", subscription.Id);
        }
    }

    private async Task DeliverToEndpointAsync(WebhookSubscription subscription, string payload, Guid eventId)
    {
        if (subscription == null)
        {
            throw new ArgumentNullException(nameof(subscription));
        }

        if (string.IsNullOrWhiteSpace(subscription.Url))
        {
            throw new InvalidOperationException("Webhook subscription has no URL");
        }

        using var client = _createWebhookClient();

        // Build retry policy using configurable settings from GatewayConfiguration.
        // Status-based failures are surfaced as HttpRequestException so the policy retries them.
        var retryPolicy = new RetryPolicyBuilder()
            .WithMaxRetries(_gatewayConfig.WebhookMaxRetries)
            .WithInitialDelay(_gatewayConfig.WebhookBaseDelayMs)
            .WithBackoffMultiplier(_gatewayConfig.WebhookBackoffMultiplier)
            .WithMaxDelay(_gatewayConfig.WebhookMaxDelayMs)
            .RetryOn<HttpRequestException>()
            .RetryOn<TaskCanceledException>()
            .Build<HttpResponseMessage>();

        var attempt = 0;
        HttpResponseMessage response;

        try
        {
            response = await retryPolicy(async () =>
            {
                attempt++;

                // A new request per attempt: HttpRequestMessage cannot be sent twice
                using var request = BuildRequest(subscription, payload, eventId, attempt);
                var result = await client.SendAsync(request);

                if (IsRetryableStatus(result.StatusCode))
                {
                    result.Dispose();
                    throw new HttpRequestException(
                        $"Webhook endpoint responded with retryable status {(int)result.StatusCode}",
                        null,
                        result.StatusCode);
                }

                return result;
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            RecordDelivery(subscription, succeeded: false);
            _logger.LogError(
                ex,
                "Webhook delivery failed after {Attempts} attempts: {SubscriptionId}",
                attempt,
                subscription.Id);
            return;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                RecordDelivery(subscription, succeeded: true);
                _logger.LogInformation(
                    "Webhook delivered successfully: {SubscriptionId} to {Url}",
                    subscription.Id,
                    subscription.Url);
            }
            else
            {
                RecordDelivery(subscription, succeeded: false);
                _logger.LogWarning(
                    "Webhook delivery failed: {SubscriptionId} - Status {StatusCode} after {Attempts} attempt(s)",
                    subscription.Id,
                    response.StatusCode,
                    attempt);
            }
        }
    }

    private static HttpRequestMessage BuildRequest(
        WebhookSubscription subscription,
        string payload,
        Guid eventId,
        int attempt)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
        };

        // Add HMAC signature if secret configured
        if (!string.IsNullOrEmpty(subscription.Secret))
        {
            var signature = ComputeHmacSignature(payload, subscription.Secret);
            request.Headers.Add("X-Webhook-Signature", signature);
        }

        request.Headers.Add("X-Event-Id", eventId.ToString());
        request.Headers.Add("X-Delivery-Attempt", attempt.ToString(CultureInfo.InvariantCulture));

        return request;
    }

    /// <summary>
    /// 5xx and 429 responses are transient and retried; other 4xx responses are final.
    /// </summary>
    private static bool IsRetryableStatus(HttpStatusCode statusCode)
    {
        return (int)statusCode >= 500 || statusCode == HttpStatusCode.TooManyRequests;
    }

    private static void RecordDelivery(WebhookSubscription subscription, bool succeeded)
    {
        // Subscriptions are shared across concurrent deliveries; serialise counter updates.
        lock (subscription)
        {
            if (succeeded)
            {
                subscription.TotalDeliveries++;
                subscription.LastDeliveryAt = DateTime.UtcNow;
            }
            else
            {
                subscription.FailedDeliveries++;
            }
        }
    }

    private static string ComputeHmacSignature(string payload, string secret)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload));
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private record WebhookSubscription
    {
        public string Id { get; set; } = null!;
        public string Url { get; set; } = null!;
        public string[] EventTypes { get; set; } = null!;
        public string? Secret { get; set; }
        public DateTime RegisteredAt { get; set; }
        public bool IsActive { get; set; }
        public DateTime? LastDeliveryAt { get; set; }
        public int TotalDeliveries { get; set; }
        public int FailedDeliveries { get; set; }
    }
}
