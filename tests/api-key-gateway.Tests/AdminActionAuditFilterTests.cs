// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using System.Security.Claims;
using ApiKeyGateway.Controllers;
using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using ApiKeyGateway.Utilities;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Tests for <see cref="AdminActionAuditFilter"/>: each annotated admin request produces one
/// structured log event (in a correlation-scoped logging scope) and one queued audit entry with
/// the actor, target, outcome and redacted arguments.
/// </summary>
public class AdminActionAuditFilterTests
{
    private const string CorrelationId = "corr-123";
    private const string AdminUserId = "admin-1";
    private const string KeyId = "key-1";

    private readonly Mock<IAuditLogService> _auditMock = new();
    private readonly CapturingLogger<AdminActionAuditFilter> _logger = new();
    private readonly List<AuditLog> _queued = new();

    public AdminActionAuditFilterTests()
    {
        _auditMock
            .Setup(s => s.LogAsync(It.IsAny<AuditLog>()))
            .Callback<AuditLog>(_queued.Add)
            .Returns(Task.CompletedTask);
    }

    /// <summary>Minimal logger that records scopes and messages for assertions.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<IReadOnlyDictionary<string, object>> Scopes { get; } = new();
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IReadOnlyDictionary<string, object> scope)
            {
                Scopes.Add(scope);
            }

            return new NoopScope();
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }

        private sealed class NoopScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private static DefaultHttpContext CreateHttpContext(bool authenticated = true)
    {
        var httpContext = new DefaultHttpContext { TraceIdentifier = "trace-1" };
        httpContext.Items["CorrelationId"] = CorrelationId;
        if (authenticated)
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, AdminUserId) }, "test"));
        }

        return httpContext;
    }

    private static ActionContext CreateActionContext(HttpContext httpContext, string methodName, Type? owner = null)
    {
        var type = owner ?? typeof(AdminController);
        var descriptor = new ControllerActionDescriptor
        {
            ControllerTypeInfo = type.GetTypeInfo(),
            MethodInfo = type.GetMethod(methodName)!,
            ActionName = methodName
        };

        return new ActionContext(httpContext, new RouteData(), descriptor);
    }

    private static ActionExecutingContext CreateExecuting(ActionContext actionContext, IDictionary<string, object?> arguments) =>
        new(actionContext, new List<IFilterMetadata>(), arguments, new object());

    private static ActionExecutedContext CreateExecuted(ActionContext actionContext) =>
        new(actionContext, new List<IFilterMetadata>(), new object());

    private AdminActionAuditFilter CreateFilter() => new(_auditMock.Object, _logger);

    private async Task<ActionExecutedContext> RunAsync(
        string methodName,
        IDictionary<string, object?> arguments,
        Func<ActionExecutedContext, ActionExecutedContext>? configure = null,
        HttpContext? httpContext = null,
        Type? owner = null)
    {
        var context = httpContext ?? CreateHttpContext();
        var actionContext = CreateActionContext(context, methodName, owner);
        var executing = CreateExecuting(actionContext, arguments);
        var executed = CreateExecuted(actionContext);
        executed.Result = new OkObjectResult(new { ok = true });
        if (configure is not null)
        {
            executed = configure(executed);
        }

        var nextCalled = false;
        await CreateFilter().OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            return Task.FromResult(executed);
        });

        nextCalled.Should().BeTrue();
        return executed;
    }

    [Fact]
    public async Task OnActionExecutionAsync_QueuesSucceededAuditEntry_WithActorTargetAndStatus()
    {
        // Arrange
        var arguments = new Dictionary<string, object?> { ["apiKeyId"] = KeyId, ["request"] = null };

        // Act
        await RunAsync(nameof(AdminController.SetRateLimitOverride), arguments);

        // Assert
        _queued.Should().ContainSingle();
        var audit = _queued[0];
        audit.Action.Should().Be(AuditAction.RateLimitOverrideUpdated);
        audit.ResourceId.Should().Be(KeyId);
        audit.ResourceType.Should().Be("AdminController");
        audit.PerformedBy.Should().Be(AdminUserId);
        audit.HttpStatusCode.Should().Be(200);
        audit.IsSuccess.Should().BeTrue();
        audit.ErrorMessage.Should().BeNull();
        audit.Reason.Should().Contain($"correlation={CorrelationId}").And.Contain("outcome=Succeeded");
    }

    [Fact]
    public async Task OnActionExecutionAsync_RecordsRejectedOutcome_WhenResultIsBadRequest()
    {
        // Act
        await RunAsync(
            nameof(AdminController.SetRateLimitOverride),
            new Dictionary<string, object?> { ["apiKeyId"] = KeyId },
            executed =>
            {
                executed.Result = new BadRequestObjectResult(new { error = "bad" });
                return executed;
            });

        // Assert
        var audit = _queued.Should().ContainSingle().Subject;
        audit.IsSuccess.Should().BeFalse();
        audit.HttpStatusCode.Should().Be(400);
        audit.ErrorMessage.Should().Be("HTTP 400");
        audit.Reason.Should().Contain("outcome=Rejected");
        _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task OnActionExecutionAsync_RecordsFailedOutcome_WhenActionThrows()
    {
        // Act
        var executed = await RunAsync(
            nameof(AdminController.RunDiagnostics),
            new Dictionary<string, object?>(),
            ctx =>
            {
                ctx.Result = null;
                ctx.Exception = new InvalidOperationException("database password is hunter2");
                return ctx;
            });

        // Assert
        executed.ExceptionHandled.Should().BeFalse("the exception must still propagate to ErrorHandlingMiddleware");

        var audit = _queued.Should().ContainSingle().Subject;
        audit.IsSuccess.Should().BeFalse();
        audit.HttpStatusCode.Should().Be(500);
        audit.ErrorMessage.Should().Be("InvalidOperationException");
        audit.ErrorMessage.Should().NotContain("hunter2");
    }

    [Fact]
    public async Task OnActionExecutionAsync_RedactsSensitiveArguments_InAuditChanges()
    {
        // Arrange
        var arguments = new Dictionary<string, object?>
        {
            ["format"] = "csv",
            ["apiKey"] = "sk-live-very-secret",
            ["startDate"] = null
        };

        // Act
        await RunAsync(nameof(AdminController.ExportUsageData), arguments);

        // Assert
        var audit = _queued.Should().ContainSingle().Subject;
        audit.ResourceId.Should().Be("usage-export");
        audit.Changes.Should().ContainKeys("format", "apiKey", "startDate");
        audit.Changes["format"].ToString().Should().Contain("csv");
        audit.Changes["apiKey"].ToString().Should().Contain(AdminAuditRedactor.RedactedValue);
        string.Join("|", audit.Changes.Values).Should().NotContain("sk-live-very-secret");
    }

    [Fact]
    public async Task OnActionExecutionAsync_OmitsCancellationToken_FromAuditChanges()
    {
        // Arrange
        var arguments = new Dictionary<string, object?>
        {
            ["format"] = "csv",
            ["cancellationToken"] = CancellationToken.None
        };

        // Act
        await RunAsync(nameof(AdminController.ExportUsageData), arguments);

        // Assert
        var audit = _queued.Should().ContainSingle().Subject;
        audit.Changes.Should().ContainKey("format");
        audit.Changes.Should().NotContainKey("cancellationToken");
    }

    [Fact]
    public async Task OnActionExecutionAsync_EmitsStructuredScope_WithCorrelationAndActorFields()
    {
        // Act
        await RunAsync(nameof(AdminController.SetRateLimitOverride), new Dictionary<string, object?> { ["apiKeyId"] = KeyId });

        // Assert
        var scope = _logger.Scopes.Should().ContainSingle().Subject;
        scope["CorrelationId"].Should().Be(CorrelationId);
        scope["RequestId"].Should().Be("trace-1");
        scope["AdminAction"].Should().Be(nameof(AuditAction.RateLimitOverrideUpdated));
        scope["ActorId"].Should().Be(AdminUserId);
        scope["TargetId"].Should().Be(KeyId);
        scope["Outcome"].Should().Be("Succeeded");
        scope["StatusCode"].Should().Be(200);
    }

    [Fact]
    public async Task OnActionExecutionAsync_UsesRequestId_AsCorrelationId_WhenCorrelationMissing()
    {
        // Arrange
        var httpContext = CreateHttpContext();
        httpContext.Items.Remove("CorrelationId");

        // Act
        await RunAsync(nameof(AdminController.GetStats), new Dictionary<string, object?>(), httpContext: httpContext);

        // Assert
        _logger.Scopes.Should().ContainSingle().Subject["CorrelationId"].Should().Be("trace-1");
    }

    [Fact]
    public async Task OnActionExecutionAsync_UsesApiKeyId_AsActor_WhenClaimsMissing()
    {
        // Arrange
        var httpContext = CreateHttpContext(authenticated: false);
        httpContext.Items["ApiKey"] = new ApiKey { Id = "consumer-key-id", KeyHash = "super-secret-hash" };

        // Act
        await RunAsync(nameof(AdminController.GetConfiguration), new Dictionary<string, object?>(), httpContext: httpContext);

        // Assert
        var audit = _queued.Should().ContainSingle().Subject;
        audit.PerformedBy.Should().Be("consumer-key-id");
        audit.Reason.Should().NotContain("super-secret-hash");
    }

    [Fact]
    public async Task OnActionExecutionAsync_UsesUnknownActor_WhenNoIdentityAvailable()
    {
        // Arrange
        var httpContext = CreateHttpContext(authenticated: false);

        // Act
        await RunAsync(nameof(AdminController.GetStats), new Dictionary<string, object?>(), httpContext: httpContext);

        // Assert
        _queued.Should().ContainSingle().Subject.PerformedBy.Should().Be("unknown");
    }

    [Fact]
    public async Task OnActionExecutionAsync_UsesFixedResourceId_WhenNoTargetArgument()
    {
        // Act
        await RunAsync(nameof(AdminController.ResetRateLimits), new Dictionary<string, object?>());

        // Assert
        var audit = _queued.Should().ContainSingle().Subject;
        audit.ResourceId.Should().Be("rate-limits");
        audit.Action.Should().Be(AuditAction.RateLimitsReset);
    }

    [Fact]
    public async Task OnActionExecutionAsync_UsesSystemTarget_WhenAttributeHasNoResourceIdOrTarget()
    {
        // Arrange: attribute without ResourceId or TargetArgument, on a method outside AdminController.
        // Act
        await RunAsync(
            nameof(UnannotatedTarget.Targeted),
            new Dictionary<string, object?>(),
            owner: typeof(UnannotatedTarget));

        // Assert
        _queued.Should().ContainSingle().Subject.ResourceId.Should().Be("system");
    }

    [Fact]
    public async Task OnActionExecutionAsync_DoesNotQueueAudit_WhenActionHasNoAdminAuditAttribute()
    {
        // Arrange
        var httpContext = CreateHttpContext();
        var actionContext = CreateActionContext(httpContext, nameof(UnannotatedTarget.Plain), typeof(UnannotatedTarget));
        var executing = CreateExecuting(actionContext, new Dictionary<string, object?>());
        var executed = CreateExecuted(actionContext);
        var nextCalled = false;

        // Act
        await CreateFilter().OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            return Task.FromResult(executed);
        });

        // Assert
        nextCalled.Should().BeTrue();
        _queued.Should().BeEmpty();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task OnActionExecutionAsync_KeepsResponse_WhenAuditQueueingFails()
    {
        // Arrange
        _auditMock
            .Setup(s => s.LogAsync(It.IsAny<AuditLog>()))
            .ThrowsAsync(new InvalidOperationException("audit store down"));

        // Act
        var executed = await RunAsync(nameof(AdminController.GetStats), new Dictionary<string, object?>());

        // Assert
        executed.Result.Should().BeOfType<OkObjectResult>();
        _logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void Constructor_Throws_WhenAuditServiceNull()
    {
        // Act
        var act = () => new AdminActionAuditFilter(null!, _logger);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    /// <summary>Controller-shaped type used to exercise the filter without an annotated AdminController action.</summary>
    private sealed class UnannotatedTarget
    {
        [AdminAudit(AuditAction.StatsViewed)]
        public void Targeted()
        {
        }

        public void Plain()
        {
        }
    }
}
