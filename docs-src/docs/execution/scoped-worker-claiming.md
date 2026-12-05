# Handler & Tenant-Scoped Worker Claiming (RFC 0007)

In distributed multi-service deployments, different worker fleets host different `IAgentRunHandler` implementations or serve dedicated enterprise tenants.

## Handler-Scoped Claiming

`AgentRunWorkerService` automatically passes its registered `IAgentRunHandler.HandlerId`s to `IAgentRunBackend.ClaimAsync(workerId, leaseDuration, filter)` via `AgentRunClaimFilter`, so Service A (`"billing-agent"`) never claims runs intended for Service B (`"gpu-vision-agent"`).

## Dedicated Per-Tenant Workers

Set `AgentRunWorkerOptions.ScopeKey` (or wrap the backend with `TenantScopedRunBackend`) to dedicate a worker pool to a single tenant:

```csharp
builder.Services.AddMyAgentsRunWorker(options =>
{
    options.WorkerId = "enterprise-worker-1";
    options.ScopeKey = "acme-corp";
});
```

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Tenant Isolation (RFC 0006)](../governance/tenant-isolation.md)
- [RFC 0007 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0007-scoped-worker-claiming.md)
