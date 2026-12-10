// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Security.Cryptography;
using System.Text;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Events;
using ApiKeyGateway.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for <see cref="WebhookHandler"/> delivery, retry and signing behaviour.
/// Uses a stub <see cref="HttpMessageHandler"/> so no network calls are made.
/// </summary>
public class WebhookHandlerTests
{
    private const string Url = "https://hooks.example.com/ingest";
    private const string Secret = "test-signing-secret";

    /// <summary>
    /// Creates a handler whose deliveries go through the given stub, with retries but no delay.
    /// </summary>
    private static WebhookHandler CreateHandler(StubHttpMessageHandler stub)
    {
        var config = new GatewayConfiguration
        {
            WebhookMaxRetries = 3,
            WebhookBaseDelayMs = 0,
            WebhookMaxDelayMs = 0
        };

        return new WebhookHandler(
            NullLogger<WebhookHandler>.Instance,
            config,
            () => new HttpClient(stub, disposeHandler: true));
    }

    private static ApiKeyCreatedEvent CreateEvent() =>
        new() { ApiKeyId = "key-1", Name = "test-key", CreatedBy = "tester" };

    private static string ExpectedSignature(string body, string secret)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Tests that a 503 followed by a 200 is retried: two sends, attempt headers 1 and 2, identical signature.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeliverWebhookAsync_503ThenSuccess_SendsTwiceWithAttemptHeadersAndSameSignature()
    {
        // Arrange
        var stub = new StubHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.OK));
        var sut = CreateHandler(stub);
        await sut.RegisterWebhookAsync(Url, new[] { nameof(ApiKeyCreatedEvent) }, Secret);

        // Act
        await sut.DeliverWebhookAsync(CreateEvent());

        // Assert
        stub.Sent.Should().HaveCount(2);
        stub.Sent[0].Attempt.Should().Be("1");
        stub.Sent[1].Attempt.Should().Be("2");
        stub.Sent[0].Signature.Should().NotBeNullOrEmpty();
        stub.Sent[1].Signature.Should().Be(stub.Sent[0].Signature);
        stub.Sent[1].Body.Should().Be(stub.Sent[0].Body);
    }

    /// <summary>
    /// Tests that a transport failure (HttpRequestException) followed by a 200 is retried.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeliverWebhookAsync_HttpRequestExceptionThenSuccess_IsRetried()
    {
        // Arrange
        var stub = new StubHttpMessageHandler(
            _ => throw new HttpRequestException("connection reset"),
            _ => new HttpResponseMessage(HttpStatusCode.OK));
        var sut = CreateHandler(stub);
        await sut.RegisterWebhookAsync(Url, new[] { nameof(ApiKeyCreatedEvent) });

        // Act
        await sut.DeliverWebhookAsync(CreateEvent());

        // Assert
        stub.Sent.Should().HaveCount(2);
        stub.Sent[1].Attempt.Should().Be("2");
    }

    /// <summary>
    /// Tests that a 400 response is a final failure and is not retried.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeliverWebhookAsync_BadRequest_IsNotRetried()
    {
        // Arrange
        var stub = new StubHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest));
        var sut = CreateHandler(stub);
        await sut.RegisterWebhookAsync(Url, new[] { nameof(ApiKeyCreatedEvent) });

        // Act
        await sut.DeliverWebhookAsync(CreateEvent());

        // Assert
        stub.Sent.Should().ContainSingle();
        stub.Sent[0].Attempt.Should().Be("1");
    }

    /// <summary>
    /// Tests that an http:// URL is rejected with a ValidationException at registration.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RegisterWebhookAsync_HttpUrl_ThrowsValidationException()
    {
        // Arrange
        var sut = CreateHandler(new StubHttpMessageHandler());

        // Act
        Func<Task> act = () => sut.RegisterWebhookAsync("http://hooks.example.com/ingest", new[] { "ApiKeyCreatedEvent" });

        // Assert
        await act.Should().ThrowAsync<ValidationException>();
    }

    /// <summary>
    /// Tests that the signature header is "sha256=" followed by the lower-case hex HMAC-SHA256 of the payload.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeliverWebhookAsync_WithSecret_SignatureIsPrefixedLowerHexHmacSha256OfPayload()
    {
        // Arrange
        var stub = new StubHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK));
        var sut = CreateHandler(stub);
        await sut.RegisterWebhookAsync(Url, new[] { nameof(ApiKeyCreatedEvent) }, Secret);

        // Act
        await sut.DeliverWebhookAsync(CreateEvent());

        // Assert
        var sent = stub.Sent.Should().ContainSingle().Subject;
        sent.Signature.Should().MatchRegex("^sha256=[0-9a-f]{64}$");
        sent.Signature.Should().Be(ExpectedSignature(sent.Body, Secret));
    }

    /// <summary>
    /// Stub handler that records each request and replays scripted responses in order.
    /// A scripted step may throw to simulate a transport failure.
    /// </summary>
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<int, HttpResponseMessage>> _steps;

        /// <summary>Requests received so far, in order.</summary>
        public List<SentRequest> Sent { get; } = new();

        public StubHttpMessageHandler(params Func<int, HttpResponseMessage>[] steps)
        {
            _steps = new Queue<Func<int, HttpResponseMessage>>(steps);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var attempt = request.Headers.GetValues("X-Delivery-Attempt").Single();
            var signature = request.Headers.TryGetValues("X-Webhook-Signature", out var values)
                ? values.Single()
                : null;

            Sent.Add(new SentRequest(attempt, signature, body));

            var step = _steps.Count > 0
                ? _steps.Dequeue()
                : _ => new HttpResponseMessage(HttpStatusCode.OK);

            return step(Sent.Count);
        }
    }

    /// <summary>
    /// A request observed by <see cref="StubHttpMessageHandler"/>.
    /// </summary>
    /// <param name="Attempt">Value of the X-Delivery-Attempt header.</param>
    /// <param name="Signature">Value of the X-Webhook-Signature header, or null when unsigned.</param>
    /// <param name="Body">The request body as sent.</param>
    private sealed record SentRequest(string Attempt, string? Signature, string Body);
}
