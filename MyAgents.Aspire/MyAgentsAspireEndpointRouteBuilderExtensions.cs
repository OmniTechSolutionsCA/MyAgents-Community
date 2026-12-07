using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MyAgents.Core.Execution;

namespace MyAgents.Aspire;

/// <summary>
/// ASP.NET Core Minimal API endpoint extensions for exposing the MyAgents durable run control plane.
/// </summary>
public static class MyAgentsAspireEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps Minimal API endpoints for submitting, inspecting, cancelling, resuming, and replaying durable agent runs.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="prefix">Route prefix (defaults to <c>"/myagents"</c>).</param>
    /// <returns>The <see cref="RouteGroupBuilder"/> so hosts can attach authorization, rate limiting, or OpenAPI metadata.</returns>
    public static RouteGroupBuilder MapMyAgentsControlPlane(
        this IEndpointRouteBuilder endpoints,
        string prefix = "/myagents")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        var group = endpoints.MapGroup(prefix);

        group.MapPost("/runs", async (
            AgentRunRequest request,
            IAgentRunBackend backend,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var submission = await backend.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
                return Results.Accepted($"{prefix.TrimEnd('/')}/runs/{submission.RunId}", submission);
            }
            catch (AgentRunAdmissionRejectedException ex)
            {
                return Results.Problem(
                    title: "Run admission rejected",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
        });

        group.MapGet("/runs/{runId}", async (
            string runId,
            IAgentRunBackend backend,
            CancellationToken cancellationToken) =>
        {
            var record = await backend.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            return record is null ? Results.NotFound() : Results.Ok(record);
        });

        group.MapGet("/runs", async (
            string? scopeKey,
            string? handlerId,
            AgentRunStatus? status,
            int? limit,
            DateTimeOffset? createdBefore,
            IAgentRunControlPlane controlPlane,
            CancellationToken cancellationToken) =>
        {
            var query = new AgentRunQuery(
                ScopeKey: scopeKey,
                HandlerId: handlerId,
                Status: status,
                Limit: limit ?? 100,
                CreatedBefore: createdBefore);
            var runs = await controlPlane.ListRunsAsync(query, cancellationToken).ConfigureAwait(false);
            return Results.Ok(runs);
        });

        group.MapGet("/runs/depths", async (
            string? scopeKey,
            IAgentRunControlPlane controlPlane,
            CancellationToken cancellationToken) =>
        {
            var depths = await controlPlane.GetQueueDepthsAsync(scopeKey, cancellationToken).ConfigureAwait(false);
            return Results.Ok(depths);
        });

        group.MapPost("/runs/{runId}/replay", async (
            string runId,
            IAgentRunControlPlane controlPlane,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var submission = await controlPlane.ReplayAsync(runId, cancellationToken).ConfigureAwait(false);
                return submission is null
                    ? Results.NotFound()
                    : Results.Accepted($"{prefix.TrimEnd('/')}/runs/{submission.RunId}", submission);
            }
            catch (AgentRunAdmissionRejectedException ex)
            {
                return Results.Problem(
                    title: "Run admission rejected",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
        });

        group.MapPost("/runs/replay-batch", async (
            AgentRunQuery filter,
            IAgentRunControlPlane controlPlane,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var submissions = await controlPlane.ReplayBatchAsync(filter, cancellationToken).ConfigureAwait(false);
                return Results.Accepted(value: submissions);
            }
            catch (AgentRunAdmissionRejectedException ex)
            {
                return Results.Problem(
                    title: "Run admission rejected",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
        });

        group.MapPost("/runs/{runId}/cancel", async (
            string runId,
            IAgentRunBackend backend,
            CancellationToken cancellationToken) =>
        {
            var cancelled = await backend.CancelAsync(runId, cancellationToken).ConfigureAwait(false);
            return cancelled ? Results.Ok() : Results.NotFound();
        });

        group.MapPost("/runs/{runId}/resume", async (
            string runId,
            HttpRequest httpRequest,
            IAgentRunBackend backend,
            CancellationToken cancellationToken) =>
        {
            using var reader = new StreamReader(httpRequest.Body);
            var resumeJson = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resumeJson))
                return Results.BadRequest("Resume payload must be non-empty JSON.");

            var resumed = await backend.ResumeAsync(runId, resumeJson, cancellationToken).ConfigureAwait(false);
            return resumed ? Results.Ok() : Results.NotFound();
        });

        return group;
    }
}
