using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace MyAgents.Core;

/// <summary>
/// Pipeline orchestrator that evaluates tool approvals against session memory, persistent stores,
/// policies, and interactive gates, producing audit and trace telemetry.
/// </summary>
public static class ToolApprovalEvaluator
{
    /// <summary>
    /// Computes a stable, deterministic approval ID for a given session, tool name, arguments JSON, and optional call ID.
    /// </summary>
    public static string CreateApprovalId(string sessionId, string toolName, string argumentsJson, string? callId = null)
    {
        // Provider call IDs are not globally unique. Bind them to the complete request
        // using length-prefixed components so field boundaries cannot collide.
        // Keep the historical argument-hash format for callers without a call ID.
        var raw = string.IsNullOrWhiteSpace(callId)
            ? $"{sessionId}\n{toolName}\n{argumentsJson}"
            : FormattableString.Invariant($"{sessionId.Length}:{sessionId}{toolName.Length}:{toolName}{argumentsJson.Length}:{argumentsJson}{callId.Length}:{callId}");
        return "approval-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..24];
    }

    /// <summary>
    /// Evaluates a tool approval request through the full policy gate pipeline using agent turn services.
    /// </summary>
    public static ValueTask<ToolApprovalDecision> EvaluateAsync(
        ToolApprovalRequest request,
        AgentTurnServices services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return EvaluateAsync(
            request,
            services.GetService<ISessionApprovalMemory>(),
            services.GetService<IToolApprovalStore>(),
            services.GetService<IToolApprovalPolicy>(),
            services.GetService<IToolApprovalGate>(),
            services.GetService<IToolApprovalAuditSink>(),
            cancellationToken);
    }

    /// <summary>
    /// Evaluates a tool approval request through the full policy gate pipeline using an <see cref="IServiceProvider"/>.
    /// </summary>
    public static ValueTask<ToolApprovalDecision> EvaluateAsync(
        ToolApprovalRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return EvaluateAsync(
            request,
            services.GetService<ISessionApprovalMemory>(),
            services.GetService<IToolApprovalStore>(),
            services.GetService<IToolApprovalPolicy>(),
            services.GetService<IToolApprovalGate>(),
            services.GetService<IToolApprovalAuditSink>(),
            cancellationToken);
    }

    /// <summary>
    /// Evaluates a tool approval request with explicit pipeline components.
    /// </summary>
    public static async ValueTask<ToolApprovalDecision> EvaluateAsync(
        ToolApprovalRequest request,
        ISessionApprovalMemory? sessionMemory,
        IToolApprovalStore? approvalStore,
        IToolApprovalPolicy? policy,
        IToolApprovalGate? gate,
        IToolApprovalAuditSink? auditSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();

        // 1. Check Session Approval Memory (e.g. "always allow in session")
        if (sessionMemory is not null)
        {
            var granted = await sessionMemory.TryGetGrantedDecisionAsync(request, cancellationToken).ConfigureAwait(false);
            if (granted is not null)
            {
                await RecordAuditAsync(auditSink, request, granted, stopwatch.Elapsed, "SessionApprovalMemory", cancellationToken).ConfigureAwait(false);
                return granted;
            }
        }

        // 2. Check Persistent IToolApprovalStore. A matching lookup key is not itself an authorization.
        var occupiedByDifferentRequest = false;
        if (approvalStore is not null)
        {
            var stored = await approvalStore.GetAsync(request.ApprovalId, cancellationToken).ConfigureAwait(false);
            if (stored is not null)
            {
                occupiedByDifferentRequest = !IsExactRequest(stored.Request, request);
                if (!CanReuseStoredDecision(stored, request))
                    stored = null;
            }
            else if (!string.IsNullOrWhiteSpace(request.CallId) &&
                !string.Equals(request.ApprovalId, request.CallId, StringComparison.Ordinal))
            {
                // An existing approval may have been written before call IDs were scoped.
                // Only the exact original invocation may recover such a decision.
                var legacy = await approvalStore.GetAsync(request.CallId, cancellationToken).ConfigureAwait(false);
                if (legacy is not null && IsExactRequest(legacy.Request, request) && CanReuseStoredDecision(legacy, request))
                    stored = legacy;
            }
            else if (string.IsNullOrWhiteSpace(request.CallId))
            {
                var sessionApprovals = await approvalStore.ListBySessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
                stored = sessionApprovals.LastOrDefault(item =>
                    string.Equals(item.Request.ToolName, request.ToolName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(item.Request.ArgumentsJson, request.ArgumentsJson, StringComparison.Ordinal) &&
                    CanReuseStoredDecision(item, request));
            }

            if (stored is not null)
            {
                await RecordAuditAsync(auditSink, request, stored.Decision, stopwatch.Elapsed, "ToolApprovalStore", cancellationToken).ConfigureAwait(false);
                return stored.Decision;
            }
        }

        // 3. Evaluate Policy
        var decision = policy is null
            ? ToolApprovalDecision.Approve("default-allow")
            : await policy.DecideAsync(request, cancellationToken).ConfigureAwait(false);

        string? gateTypeName = null;

        // 4. If Pending, consult Interactive IToolApprovalGate
        if (decision.Status == ToolApprovalStatus.Pending && gate is not null)
        {
            gateTypeName = gate.GetType().Name;
            decision = await gate.EvaluateOrPromptAsync(request, decision, cancellationToken).ConfigureAwait(false);
        }

        // 5. Update Session Approval Memory if Approved with session scope
        if (decision.Status == ToolApprovalStatus.Approved &&
            decision.Scope != ApprovalScope.Once &&
            sessionMemory is not null)
        {
            await sessionMemory.RecordDecisionAsync(request, decision, cancellationToken).ConfigureAwait(false);
        }

        // 6. Update Persistent Store. A caller-supplied colliding approval ID must not overwrite
        // a record for another invocation. The configured policy/gate still decides this request.
        if (approvalStore is not null && !occupiedByDifferentRequest)
        {
            await approvalStore.SaveAsync(new PendingToolApproval(request.ApprovalId, request, decision), cancellationToken).ConfigureAwait(false);
        }

        // 7. Record Audit Sink
        await RecordAuditAsync(auditSink, request, decision, stopwatch.Elapsed, gateTypeName ?? policy?.GetType().Name, cancellationToken).ConfigureAwait(false);

        return decision;
    }

    private static bool IsExactRequest(ToolApprovalRequest stored, ToolApprovalRequest current)
    {
        var sameInvocation = string.IsNullOrWhiteSpace(current.CallId)
            ? string.IsNullOrWhiteSpace(stored.CallId) && string.Equals(stored.ApprovalId, current.ApprovalId, StringComparison.Ordinal)
            : string.Equals(stored.CallId, current.CallId, StringComparison.Ordinal);

        return sameInvocation &&
            string.Equals(stored.SessionId, current.SessionId, StringComparison.Ordinal) &&
            string.Equals(stored.ToolName, current.ToolName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(stored.ArgumentsJson, current.ArgumentsJson, StringComparison.Ordinal) &&
            string.Equals(stored.WorkflowId, current.WorkflowId, StringComparison.Ordinal) &&
            string.Equals(stored.AgentName, current.AgentName, StringComparison.Ordinal);
    }

    private static bool CanReuseStoredDecision(PendingToolApproval stored, ToolApprovalRequest current)
    {
        if (!string.Equals(stored.ApprovalId, stored.Request.ApprovalId, StringComparison.Ordinal))
            return false;

        if (stored.Decision.Status == ToolApprovalStatus.Rejected)
            return IsExactRequest(stored.Request, current);

        if (stored.Decision.Status != ToolApprovalStatus.Approved ||
            !string.Equals(stored.Request.SessionId, current.SessionId, StringComparison.Ordinal))
            return false;

        var sameTool = string.Equals(stored.Request.ToolName, current.ToolName, StringComparison.OrdinalIgnoreCase);
        var sameArguments = string.Equals(stored.Request.ArgumentsJson, current.ArgumentsJson, StringComparison.Ordinal);
        // Edited arguments were approved for the original tool and payload; never substitute them into an unrelated request.
        if (stored.Decision.ModifiedArgumentsJson is not null && (!sameTool || !sameArguments))
            return false;

        return stored.Decision.Scope switch
        {
            ApprovalScope.Once => IsExactRequest(stored.Request, current),
            ApprovalScope.SessionCall => sameTool && sameArguments,
            ApprovalScope.SessionTool => sameTool,
            ApprovalScope.SessionAlways => true,
            _ => false,
        };
    }

    private static async ValueTask RecordAuditAsync(
        IToolApprovalAuditSink? auditSink,
        ToolApprovalRequest request,
        ToolApprovalDecision decision,
        TimeSpan duration,
        string? gateType,
        CancellationToken cancellationToken)
    {
        if (auditSink is null)
            return;

        var auditRecord = new ToolApprovalAuditRecord(
            AuditId: Guid.NewGuid().ToString("N"),
            ApprovalId: request.ApprovalId,
            SessionId: request.SessionId,
            ToolName: request.ToolName,
            ArgumentsJson: request.ArgumentsJson,
            Decision: decision,
            Timestamp: DateTimeOffset.UtcNow,
            Duration: duration,
            GateType: gateType);

        await auditSink.RecordAsync(auditRecord, cancellationToken).ConfigureAwait(false);
    }
}