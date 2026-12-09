// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using System.Security.Claims;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using ApiKeyGateway.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace ApiKeyGateway.Controllers;

/// <summary>
/// Request-level audit filter for admin endpoints marked with <see cref="AdminAuditAttribute"/>.
/// After the action runs it:
/// <list type="bullet">
/// <item>resolves the actor (claims, then the authenticated API key), correlation ID and request ID;</item>
/// <item>determines the outcome (<c>Succeeded</c>, <c>Rejected</c> for 4xx, <c>Failed</c> for 5xx or an unhandled exception);</item>
/// <item>emits one structured log event with those fields in a logging scope;</item>
/// <item>queues one <see cref="AuditLog"/> entry through <see cref="IAuditLogService"/>, with action arguments redacted by <see cref="AdminAuditRedactor"/>.</item>
/// </list>
/// Audit failures are logged and never change the response. Unhandled exceptions are re-thrown
/// so <c>ErrorHandlingMiddleware</c> still produces the response.
/// </summary>
public sealed class AdminActionAuditFilter : IAsyncActionFilter
{
    /// <summary>Name of the item the correlation middleware stores the correlation ID under.</summary>
    internal const string CorrelationIdItemKey = "CorrelationId";

    /// <summary>Name of the item the API key middleware stores the authenticated key under.</summary>
    internal const string ApiKeyItemKey = "ApiKey";

    internal const string UnknownActor = "unknown";
    internal const string SystemTarget = "system";
    internal const string AdminResourceType = "AdminController";
    internal const string SucceededOutcome = "Succeeded";
    internal const string RejectedOutcome = "Rejected";
    internal const string FailedOutcome = "Failed";

    private readonly IAuditLogService _auditLogService;
    private readonly ILogger<AdminActionAuditFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminActionAuditFilter"/> class.
    /// </summary>
    /// <param name="auditLogService">Service that queues audit entries for persistence.</param>
    /// <param name="logger">Logger for structured admin request events.</param>
    public AdminActionAuditFilter(IAuditLogService auditLogService, ILogger<AdminActionAuditFilter> logger)
    {
        ArgumentNullException.ThrowIfNull(auditLogService);
        ArgumentNullException.ThrowIfNull(logger);

        _auditLogService = auditLogService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var attribute = context.ActionDescriptor is ControllerActionDescriptor { MethodInfo: { } method }
            ? method.GetCustomAttribute<AdminAuditAttribute>()
            : null;

        if (attribute is null)
        {
            await next();
            return;
        }

        // Snapshot arguments before execution: the action may mutate the bound objects.
        var arguments = AdminAuditRedactor.SanitizeArguments(context.ActionArguments);
        var target = ResolveTarget(attribute, context.ActionArguments);

        var executed = await next();

        var httpContext = context.HttpContext;
        var actor = ResolveActor(httpContext);
        var correlationId = httpContext.Items[CorrelationIdItemKey] as string ?? httpContext.TraceIdentifier;
        var (outcome, statusCode, errorMessage) = DetermineOutcome(executed);

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["RequestId"] = httpContext.TraceIdentifier,
            ["AdminAction"] = attribute.Action.ToString(),
            ["ActorId"] = actor,
            ["TargetId"] = target,
            ["Outcome"] = outcome,
            ["StatusCode"] = statusCode
        }))
        {
            if (outcome == SucceededOutcome)
            {
                _logger.LogInformation(
                    "Admin action {AdminAction} by {ActorId} on {TargetId} {Outcome} with status {StatusCode}",
                    attribute.Action, actor, target, outcome, statusCode);
            }
            else
            {
                _logger.LogWarning(
                    "Admin action {AdminAction} by {ActorId} on {TargetId} {Outcome} with status {StatusCode}: {ErrorMessage}",
                    attribute.Action, actor, target, outcome, statusCode, errorMessage ?? "none");
            }
        }

        await QueueAuditAsync(attribute, actor, target, correlationId, httpContext, arguments, outcome, statusCode, errorMessage);
    }

    private async Task QueueAuditAsync(
        AdminAuditAttribute attribute,
        string actor,
        string target,
        string correlationId,
        HttpContext httpContext,
        IReadOnlyDictionary<string, object?> arguments,
        string outcome,
        int statusCode,
        string? errorMessage)
    {
        try
        {
            var auditLog = new AuditLog
            {
                Id = Guid.NewGuid().ToString(),
                ResourceId = target,
                ResourceType = AdminResourceType,
                Action = attribute.Action,
                PerformedBy = actor,
                PerformedAt = DateTime.UtcNow,
                HttpStatusCode = statusCode,
                SourceIp = RequestContextHelper.GetClientIpAddress(httpContext.Request),
                Reason = $"correlation={correlationId};request={httpContext.TraceIdentifier};outcome={outcome}",
                IsSuccess = outcome == SucceededOutcome,
                ErrorMessage = errorMessage
            };

            foreach (var (name, value) in arguments)
            {
                auditLog.RecordChange(name, null, value);
            }

            await _auditLogService.LogAsync(auditLog);
        }
        catch (Exception ex)
        {
            // Audit is best-effort from the request's point of view; never fail the admin call because of it.
            _logger.LogError(ex, "Failed to queue audit entry for admin action {AdminAction}", attribute.Action);
        }
    }

    /// <summary>
    /// Resolves the actor identifier. Claims are preferred; the authenticated API key's ID
    /// (never its secret value) is the fallback because the authentication middleware does not
    /// populate <c>HttpContext.User</c>.
    /// </summary>
    internal static string ResolveActor(HttpContext httpContext)
    {
        var user = httpContext.User;
        var claimActor = user?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user?.FindFirst("api_key_id")?.Value
            ?? user?.Identity?.Name;

        if (!string.IsNullOrWhiteSpace(claimActor))
        {
            return claimActor;
        }

        return httpContext.Items[ApiKeyItemKey] is ApiKey apiKey && !string.IsNullOrWhiteSpace(apiKey.Id)
            ? apiKey.Id
            : UnknownActor;
    }

    /// <summary>
    /// Resolves the audit target. The attribute's <see cref="AdminAuditAttribute.TargetArgument"/>
    /// wins when its value is present; otherwise the fixed <see cref="AdminAuditAttribute.ResourceId"/>
    /// or <c>system</c> is used.
    /// </summary>
    internal static string ResolveTarget(AdminAuditAttribute attribute, IDictionary<string, object?> arguments)
    {
        if (attribute.TargetArgument is not null
            && arguments.TryGetValue(attribute.TargetArgument, out var value)
            && value is not null
            && !string.IsNullOrWhiteSpace(value.ToString()))
        {
            return value.ToString()!;
        }

        return attribute.ResourceId ?? SystemTarget;
    }

    private static (string Outcome, int StatusCode, string? ErrorMessage) DetermineOutcome(ActionExecutedContext executed)
    {
        if (executed.Exception is not null && !executed.ExceptionHandled)
        {
            return (FailedOutcome, StatusCodes.Status500InternalServerError, executed.Exception.GetType().Name);
        }

        var statusCode = executed.Result is IStatusCodeActionResult { StatusCode: { } code }
            ? code
            : StatusCodes.Status200OK;

        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            return (FailedOutcome, statusCode, $"HTTP {statusCode}");
        }

        if (statusCode >= StatusCodes.Status400BadRequest)
        {
            return (RejectedOutcome, statusCode, $"HTTP {statusCode}");
        }

        return (SucceededOutcome, statusCode, null);
    }
}
