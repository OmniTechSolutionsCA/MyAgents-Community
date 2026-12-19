using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;

namespace MyAgents.AspNetCore;

/// <summary>
/// ASP.NET Core Minimal API endpoint extensions for exposing the MyAgents durable run control plane.
/// </summary>
public static class MyAgentsControlPlaneEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps tenant-isolated Minimal API endpoints for submitting, inspecting, cancelling, resuming, and replaying durable agent runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every request is bound to a tenant resolved by <see cref="MyAgentsControlPlaneEndpointOptions.TenantResolver"/> or,
    /// failing that, the ambient <see cref="IAgentTenantContextAccessor"/>. Operations then run through a fail-closed
    /// <see cref="TenantScopedRunBackend"/>: other tenants' runs are reported as <c>404 Not Found</c>, and an explicit
    /// scope that differs from the caller's tenant is rejected with <c>403 Forbidden</c>.
    /// </para>
    /// <para>
    /// Requests that resolve no tenant are rejected with <c>403 Forbidden</c> unless
    /// <see cref="MyAgentsControlPlaneEndpointOptions.AllowUnscopedAccess"/> is enabled. Authentication is not applied by
    /// this method; compose it on the returned group (for example <c>.RequireAuthorization()</c>).
    /// </para>
    /// </remarks>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="prefix">Route prefix (defaults to <c>"/myagents"</c>).</param>
    /// <param name="configure">Optional tenant-isolation configuration.</param>
    /// <returns>The <see cref="RouteGroupBuilder"/> so hosts can attach authorization, rate limiting, or OpenAPI metadata.</returns>
    public static RouteGroupBuilder MapMyAgentsControlPlane(
        this IEndpointRouteBuilder endpoints,
        string prefix = "/myagents",
        Action<MyAgentsControlPlaneEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        var options = new MyAgentsControlPlaneEndpointOptions();
        configure?.Invoke(options);

        var location = prefix.TrimEnd('/');
        var group = endpoints.MapGroup(prefix);

        group.MapPost("/runs", (
            AgentRunRequest request,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                var submission = await scope.Backend.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
                return Results.Accepted($"{location}/runs/{submission.RunId}", submission);
            }));

        group.MapGet("/runs/{runId}", (
            string runId,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                var record = await scope.Backend.GetAsync(runId, cancellationToken).ConfigureAwait(false);
                return record is null ? Results.NotFound() : Results.Ok(record);
            }));

        group.MapGet("/runs", (
            string? scopeKey,
            string? handlerId,
            AgentRunStatus? status,
            int? limit,
            DateTimeOffset? createdBefore,
            string? createdBeforeRunId,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                if (ScopeMismatch(scope, scopeKey) is { } forbidden)
                    return forbidden;
                if (UndefinedStatus(status) is { } invalidStatus)
                    return invalidStatus;

                var query = new AgentRunQuery(
                    ScopeKey: scopeKey,
                    HandlerId: handlerId,
                    Status: status,
                    Limit: limit ?? 100,
                    CreatedBefore: createdBefore,
                    CreatedBeforeRunId: createdBeforeRunId);
                query.Validate();
                var runs = await scope.RequireControlPlane().ListRunsAsync(query, cancellationToken).ConfigureAwait(false);
                return Results.Ok(runs);
            }));

        group.MapGet("/runs/depths", (
            string? scopeKey,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                if (ScopeMismatch(scope, scopeKey) is { } forbidden)
                    return forbidden;

                var depths = await scope.RequireControlPlane().GetQueueDepthsAsync(scopeKey, cancellationToken).ConfigureAwait(false);
                return Results.Ok(depths);
            }));

        group.MapPost("/runs/{runId}/replay", (
            string runId,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                var submission = await scope.RequireControlPlane().ReplayAsync(runId, cancellationToken).ConfigureAwait(false);
                return submission is null
                    ? Results.NotFound()
                    : Results.Accepted($"{location}/runs/{submission.RunId}", submission);
            }));

        group.MapPost("/runs/replay-batch", (
            AgentRunQuery filter,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                if (ScopeMismatch(scope, filter.ScopeKey) is { } forbidden)
                    return forbidden;
                if (UndefinedStatus(filter.Status) is { } invalidStatus)
                    return invalidStatus;

                filter.Validate();
                var result = await scope.RequireControlPlane().ReplayBatchAsync(filter, cancellationToken).ConfigureAwait(false);
                // Admission stops the batch without losing what was already replayed: 429 still carries the result.
                return result.AdmissionRejection is null
                    ? Results.Accepted(value: result)
                    : Results.Json(result, statusCode: StatusCodes.Status429TooManyRequests);
            }));

        group.MapPost("/runs/{runId}/cancel", (
            string runId,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                var cancelled = await scope.Backend.CancelAsync(runId, cancellationToken).ConfigureAwait(false);
                return cancelled ? Results.Ok() : Results.NotFound();
            }));

        group.MapPost("/runs/{runId}/resume", (
            string runId,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
            ExecuteAsync(httpContext, options, async scope =>
            {
                using var reader = new StreamReader(httpContext.Request.Body);
                var resumeJson = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(resumeJson))
                    return Results.BadRequest("Resume payload must be non-empty JSON.");

                // H2: a malformed payload is the caller's error, not a run that burns its retry attempts.
                try
                {
                    using var _ = System.Text.Json.JsonDocument.Parse(resumeJson);
                }
                catch (System.Text.Json.JsonException exception)
                {
                    return Results.Problem(
                        title: "Invalid request",
                        detail: $"Resume payload is not valid JSON: {exception.Message}",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var resumed = await scope.Backend.ResumeAsync(runId, resumeJson, cancellationToken).ConfigureAwait(false);
                return resumed ? Results.Ok() : Results.NotFound();
            }));

        return group;
    }

    private static async Task<IResult> ExecuteAsync(
        HttpContext httpContext,
        MyAgentsControlPlaneEndpointOptions options,
        Func<ControlPlaneScope, Task<IResult>> action)
    {
        ControlPlaneScope? scope;
        try
        {
            // H1: tenant resolution (including a throwing TenantResolver) is part of the guarded region, so an invalid
            // tenant is a 400/403 instead of an unhandled 500 on every endpoint.
            scope = ResolveScope(httpContext, options);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                title: "Invalid tenant",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return ControlPlaneNotSupported(ex);
        }

        if (scope is null)
        {
            return Forbidden(
                "No tenant could be resolved for this request. Configure MyAgentsControlPlaneEndpointOptions.TenantResolver " +
                "or an ambient IAgentTenantContextAccessor scope, or enable AllowUnscopedAccess for trusted admin hosts.");
        }

        try
        {
            return await action(scope).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            return ControlPlaneNotSupported(ex);
        }
        catch (AgentRunAdmissionRejectedException ex)
        {
            return Results.Problem(
                title: "Run admission rejected",
                detail: ex.Message,
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (AgentRunIdempotencyConflictException ex)
        {
            return Results.Problem(
                title: "Idempotency key conflict",
                detail: ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                title: "Invalid request",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static ControlPlaneScope? ResolveScope(HttpContext httpContext, MyAgentsControlPlaneEndpointOptions options)
    {
        var services = httpContext.RequestServices;
        var backend = services.GetRequiredService<IAgentRunBackend>();

        var tenantId = options.TenantResolver?.Invoke(httpContext);
        if (string.IsNullOrWhiteSpace(tenantId))
            tenantId = services.GetService<IAgentTenantContextAccessor>()?.Current?.TenantId;

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            var scoped = new TenantScopedRunBackend(backend, tenantId);
            return new ControlPlaneScope(scoped, scoped, tenantId);
        }

        if (!options.AllowUnscopedAccess)
            return null;

        return new ControlPlaneScope(
            backend,
            services.GetService<IAgentRunControlPlane>(),
            TenantId: null);
    }

    /// <summary>H4: <c>status=42</c> binds to an undefined enum; report it as a bad request.</summary>
    private static IResult? UndefinedStatus(AgentRunStatus? status) =>
        status is { } value && !Enum.IsDefined(value)
            ? Results.Problem(
                title: "Invalid request",
                detail: $"Status '{System.Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)}' is not a valid AgentRunStatus.",
                statusCode: StatusCodes.Status400BadRequest)
            : null;

    private static IResult? ScopeMismatch(ControlPlaneScope scope, string? requestedScopeKey) =>
        scope.TenantId is not null &&
        requestedScopeKey is not null &&
        !string.Equals(requestedScopeKey, scope.TenantId, StringComparison.Ordinal)
            ? Forbidden($"Scope '{requestedScopeKey}' does not match the caller's tenant.")
            : null;

    /// <summary>H3: a backend without a control plane cannot list, report depths or replay.</summary>
    private static IResult ControlPlaneNotSupported(Exception exception) =>
        Results.Problem(
            title: "Control plane not supported",
            detail: exception.Message,
            statusCode: StatusCodes.Status501NotImplemented);

    private static IResult Forbidden(string detail) =>
        Results.Problem(
            title: "Tenant access denied",
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden);

    private sealed record ControlPlaneScope(
        IAgentRunBackend Backend,
        IAgentRunControlPlane? ControlPlane,
        string? TenantId)
    {
        // Resolved lazily so backend-only routes (submit, get, cancel, resume) work when
        // AllowUnscopedAccess is on and only IAgentRunBackend is registered.
        public IAgentRunControlPlane RequireControlPlane() => ControlPlane ?? throw new NotSupportedException(
            $"The registered IAgentRunBackend ('{Backend.GetType().Name}') does not implement " +
            $"{nameof(IAgentRunControlPlane)}, so run listing, queue depths and replay are unavailable.");
    }
}
