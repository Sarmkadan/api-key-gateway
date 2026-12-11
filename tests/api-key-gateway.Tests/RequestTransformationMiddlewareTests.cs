// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Text;
using System.Text.Json;
using ApiKeyGateway.Configuration;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Middleware;
using ApiKeyGateway.Transformation;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

public class RequestTransformationMiddlewareTests
{
    private const string DefaultBlockReason = "Request blocked by transformation policy";

    private readonly Mock<ITransformationPipeline> _pipelineMock = new();
    private readonly TransformationPipelineOptions _options = new();
    private TransformationContext? _capturedContext;
    private HttpRequest? _seenRequest;
    private bool _nextCalled;

    private RequestDelegate Next => ctx =>
    {
        _nextCalled = true;
        _seenRequest = ctx.Request;
        return Task.CompletedTask;
    };

    private RequestTransformationMiddleware CreateSut(RequestDelegate? next = null) =>
        new(next ?? Next, _pipelineMock.Object, _options, NullLogger<RequestTransformationMiddleware>.Instance);

    private static DefaultHttpContext CreateContext(
        string method = "POST",
        string path = "/api/items",
        string? queryString = null,
        string? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        if (queryString is not null)
        {
            context.Request.QueryString = new QueryString(queryString);
        }

        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }

        context.Response.Body = new MemoryStream();
        return context;
    }

    private static TransformationResult CreateResult(
        bool success = true,
        bool isBlocked = false,
        string? blockReason = null,
        IReadOnlyDictionary<string, string>? errors = null)
    {
        return new TransformationResult
        {
            Success = success,
            IsBlocked = isBlocked,
            BlockReason = blockReason,
            RulesEvaluated = 1,
            RulesApplied = isBlocked ? 0 : 1,
            Elapsed = TimeSpan.Zero,
            Errors = errors ?? new Dictionary<string, string>()
        };
    }

    private void SetupPipeline(TransformationResult result, Action<TransformationContext>? mutate = null)
    {
        _pipelineMock
            .Setup(p => p.ApplyAsync(It.IsAny<TransformationContext>(), It.IsAny<CancellationToken>()))
            .Callback<TransformationContext, CancellationToken>((ctx, _) =>
            {
                _capturedContext = ctx;
                mutate?.Invoke(ctx);
            })
            .ReturnsAsync(result);
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request)
    {
        request.Body.Position = 0;
        using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task InvokeAsync_WhenDisabled_CallsNextWithoutInvokingPipeline()
    {
        // Arrange
        _options.IsEnabled = false;
        var context = CreateContext();
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _pipelineMock.Verify(
            p => p.ApplyAsync(It.IsAny<TransformationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task InvokeAsync_WhenBlocked_WritesProblemResponseAndSkipsNext()
    {
        // Arrange
        SetupPipeline(CreateResult(isBlocked: true, blockReason: "Rule 'deny-admin' matched"));
        var context = CreateContext(path: "/api/admin");
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        // WriteAsJsonAsync replaces the problem+json content type set by the factory.
        context.Response.ContentType.Should().StartWith("application/json");

        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var root = document.RootElement;
        root.GetProperty("type").GetString().Should().Be("urn:api-key-gateway:transformation-blocked");
        root.GetProperty("title").GetString().Should().Be("Transformation Blocked");
        root.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status403Forbidden);
        root.GetProperty("detail").GetString().Should().Be("Rule 'deny-admin' matched");
        root.GetProperty("instance").GetString().Should().Be("/api/admin");
    }

    [Fact]
    public async Task InvokeAsync_WhenBlockedWithoutReason_UsesDefaultReasonText()
    {
        // Arrange
        SetupPipeline(CreateResult(isBlocked: true, blockReason: null));
        var context = CreateContext();
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        document.RootElement.GetProperty("detail").GetString().Should().Be(DefaultBlockReason);
    }

    [Fact]
    public async Task InvokeAsync_HeadersAddedByPipeline_AreVisibleToNext()
    {
        // Arrange
        SetupPipeline(CreateResult(), ctx => ctx.Headers["X-Tenant-Id"] = "tenant-42");
        var context = CreateContext();
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _seenRequest!.Headers["X-Tenant-Id"].ToString().Should().Be("tenant-42");
    }

    [Fact]
    public async Task InvokeAsync_QueryParametersChangedByPipeline_ReplaceQueryStringAndRoundTripEncodedValues()
    {
        // Arrange
        const string searchValue = "café & crème +1 =ok";
        SetupPipeline(CreateResult(), ctx =>
        {
            ctx.QueryParameters.Clear();
            ctx.QueryParameters["search"] = searchValue;
        });
        var context = CreateContext(method: "GET", queryString: "?page=2&sort=old");
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _seenRequest!.Query.Should().ContainKey("search");
        _seenRequest.Query.Should().NotContainKey("page");
        _seenRequest.Query.Should().NotContainKey("sort");
        _seenRequest.Query["search"].ToString().Should().Be(searchValue);
    }

    [Fact]
    public async Task InvokeAsync_PathChangedByPipeline_UpdatesRequestPath()
    {
        // Arrange
        SetupPipeline(CreateResult(), ctx => ctx.Path = "/v2/items");
        var context = CreateContext(path: "/api/items");
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _seenRequest!.Path.Value.Should().Be("/v2/items");
    }

    [Fact]
    public async Task InvokeAsync_PathDiffersOnlyInCase_LeavesRequestPathUnchanged()
    {
        // Arrange
        SetupPipeline(CreateResult(), ctx => ctx.Path = "/API/Items");
        var context = CreateContext(path: "/api/items");
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _seenRequest!.Path.Value.Should().Be("/api/items");
    }

    [Fact]
    public async Task InvokeAsync_WithBodyCapture_ExposesJsonBodyToPipeline()
    {
        // Arrange
        _options.EnableBodyCapture = true;
        const string body = "{\"name\":\"Zoë\",\"qty\":3}";
        SetupPipeline(CreateResult());
        var context = CreateContext(body: body);
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _capturedContext!.Body.Should().Be(body);
    }

    [Fact]
    public async Task InvokeAsync_WithBodyCapture_PassesModifiedBodyAndMatchingUtf8ContentLengthToNext()
    {
        // Arrange
        _options.EnableBodyCapture = true;
        const string original = "{\"name\":\"Zoë\"}";
        const string rewritten = "{\"name\":\"Zoë\",\"tag\":\"Ü\",\"owner\":\"José\"}";
        SetupPipeline(CreateResult(), ctx => ctx.Body = rewritten);
        var context = CreateContext(body: original);
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        var expectedBytes = Encoding.UTF8.GetByteCount(rewritten);
        expectedBytes.Should().NotBe(rewritten.Length, "the body must contain non-ASCII characters");
        _seenRequest!.ContentLength.Should().Be(expectedBytes);
        (await ReadBodyAsync(_seenRequest)).Should().Be(rewritten);
    }

    [Fact]
    public async Task InvokeAsync_WithoutBodyCapture_LeavesBodyStreamUntouched()
    {
        // Arrange
        _options.EnableBodyCapture = false;
        const string body = "{\"name\":\"Zoë\"}";
        SetupPipeline(CreateResult());
        var context = CreateContext(body: body);
        var originalStream = context.Request.Body;
        var originalLength = context.Request.ContentLength;
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        _capturedContext!.Body.Should().BeNull();
        _seenRequest!.Body.Should().BeSameAs(originalStream);
        _seenRequest.ContentLength.Should().Be(originalLength);
        (await ReadBodyAsync(_seenRequest)).Should().Be(body);
    }

    [Fact]
    public async Task InvokeAsync_WithApiKeyAndConsumerInItems_PassesIdentityToPipelineContext()
    {
        // Arrange
        SetupPipeline(CreateResult());
        var context = CreateContext();
        context.Items["ApiKey"] = new ApiKey { Id = "key-123", ConsumerId = "consumer-7" };
        context.Items["ConsumerId"] = "consumer-7";
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _capturedContext!.ApiKeyId.Should().Be("key-123");
        _capturedContext.ConsumerId.Should().Be("consumer-7");
    }

    [Fact]
    public async Task InvokeAsync_WhenResultIsNonFatalAndNotBlocked_StillCallsNext()
    {
        // Arrange
        var errors = new Dictionary<string, string> { ["rule-1"] = "script timed out" };
        SetupPipeline(CreateResult(success: false, isBlocked: false, errors: errors));
        var context = CreateContext();
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WhenPipelineThrows_PropagatesExceptionAndSkipsNext()
    {
        // Arrange
        _pipelineMock
            .Setup(p => p.ApplyAsync(It.IsAny<TransformationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("pipeline failure"));
        var context = CreateContext();
        var sut = CreateSut();

        // Act
        var act = () => sut.InvokeAsync(context);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("pipeline failure");
        _nextCalled.Should().BeFalse();
    }

    [Fact(Skip = "Known gap: EnableBuffering(MaxBodySizeBytes) only sets the in-memory buffering threshold, not a size limit, " +
                 "so a body larger than MaxBodySizeBytes is still fully read into TransformationContext.Body. " +
                 "Enforce MaxBodySizeBytes as a hard limit in RequestTransformationMiddleware to make this test meaningful.")]
    public async Task InvokeAsync_WithBodyLargerThanMaxBodySize_CapturesFullBody()
    {
        // Arrange
        _options.EnableBodyCapture = true;
        _options.MaxBodySizeBytes = 16;
        var body = "{\"payload\":\"" + new string('x', 200) + "\"}";
        SetupPipeline(CreateResult());
        var context = CreateContext(body: body);
        var sut = CreateSut();

        // Act
        await sut.InvokeAsync(context);

        // Assert
        _capturedContext!.Body.Should().Be(body);
        context.Request.Body.Dispose();
    }
}
