using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.AspNetCore;
using MyAgents.Aspire;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class AspireControlPlaneEndpointTests
{
    private const string TenantHeader = "X-Tenant-Id";

    [Test]
    public void MyAgentsAspireOptions_Validate_rejects_invalid_rate_limit_eagerly()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres"
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.AddMyAgentsAspire("agentsdb", opts =>
            {
                opts.EnableDistributedRateLimiting = true;
                opts.DistributedRateLimitRequestsPerMinute = 0;
            }));
    }

    [Test]
    public void AddMyAgentsAspire_rejects_invalid_backend_limits_eagerly()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres"
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.AddMyAgentsAspire("agentsdb", opts =>
                opts.Backend = new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 0 }));
    }

    /// <summary>A1: an unparsable configuration value fails startup instead of silently keeping the default.</summary>
    [Test]
    public void AddMyAgentsAspire_rejects_unparsable_configuration_values()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres",
            ["MyAgents:Aspire:EnableWorker"] = "yes",
        });

        var exception = Assert.Throws<InvalidOperationException>(() => builder.AddMyAgentsAspire("agentsdb"));

        Assert.That(exception!.Message, Does.Contain("EnableWorker"));
    }

    /// <summary>A1: the configure callback can move the configuration section, and it is then bound from there.</summary>
    [Test]
    public void AddMyAgentsAspire_binds_the_section_named_by_configure()
    {
        var configureCalls = 0;
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres",
            ["Custom:Agents:EnableWorker"] = "false",
            ["MyAgents:Aspire:EnableWorker"] = "true",
        });

        builder.AddMyAgentsAspire("agentsdb", options =>
        {
            configureCalls++;
            options.ConfigurationSectionName = "Custom:Agents";
        });

        var workerRegistered = builder.Services.Any(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType?.Name.Contains("AgentRunWorker", StringComparison.Ordinal) == true);

        Assert.Multiple(() =>
        {
            Assert.That(configureCalls, Is.EqualTo(2), "The delegate re-runs only because it moved the section.");
            Assert.That(workerRegistered, Is.False, "The custom section disables the worker.");
        });
    }

    /// <summary>A1: calling the method twice must not duplicate registrations or create a second data source.</summary>
    [Test]
    public void AddMyAgentsAspire_is_idempotent()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres",
        });

        builder.AddMyAgentsAspire("agentsdb");
        var afterFirst = builder.Services.Count;
        builder.AddMyAgentsAspire("agentsdb");

        Assert.Multiple(() =>
        {
            Assert.That(builder.Services.Count, Is.EqualTo(afterFirst),
                "A repeated call must not add registrations.");
            Assert.That(
                builder.Services.Count(descriptor => descriptor.ServiceType == typeof(IAgentRunBackend)),
                Is.EqualTo(1));
            Assert.That(
                builder.Services.Count(descriptor => descriptor.ServiceType == typeof(Npgsql.NpgsqlDataSource)),
                Is.EqualTo(1));
        });
    }

    [Test]
    public void AddMyAgentsAspire_applies_configured_backend_limits()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres"
        });
        var configured = new AgentRunBackendOptions { MaxLeasedRunsPerScope = 4, MaxOutstandingRunsPerScope = 100 };
        MyAgentsAspireOptions? captured = null;

        builder.AddMyAgentsAspire("agentsdb", opts =>
        {
            opts.Backend = configured;
            captured = opts;
        });

        Assert.That(captured!.Backend, Is.SameAs(configured));
        Assert.Throws<ArgumentNullException>(() => captured.Backend = null!);
    }

    [Test]
    public async Task MapMyAgentsControlPlane_exposes_submit_get_list_depths_cancel_replay_and_429()
    {
        var backend = new InMemoryAgentRunBackend(
            timeProvider: null,
            options: new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 1 });

        // Trusted admin host: unscoped access is an explicit opt-in.
        await using var host = await ControlPlaneHost.StartAsync(backend, opts => opts.AllowUnscopedAccess = true);
        var client = host.Client;

        // Submit run -> 202 Accepted
        var submitResp = await client.PostAsJsonAsync(
            "/myagents/runs",
            new AgentRunRequest("echo", "{\"x\":1}", ScopeKey: "acme"));
        Assert.That(submitResp.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var submission = await submitResp.Content.ReadFromJsonAsync<AgentRunSubmission>();
        Assert.That(submission, Is.Not.Null);

        // Second run for same scope exceeds MaxOutstandingRunsPerScope -> 429
        var rejectedResp = await client.PostAsJsonAsync(
            "/myagents/runs",
            new AgentRunRequest("echo", "{\"x\":2}", ScopeKey: "acme"));
        Assert.That(rejectedResp.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));

        // Get run -> 200 OK
        var record = await client.GetFromJsonAsync<AgentRunRecord>($"/myagents/runs/{submission!.RunId}");
        Assert.That(record?.RunId, Is.EqualTo(submission.RunId));

        // List runs -> 200 OK
        var list = await client.GetFromJsonAsync<AgentRunRecord[]>("/myagents/runs?scopeKey=acme");
        Assert.That(list, Has.Length.EqualTo(1));

        // Queue depths -> 200 OK
        var depths = await client.GetFromJsonAsync<AgentScopeQueueDepth[]>("/myagents/runs/depths?scopeKey=acme");
        Assert.That(depths, Has.Length.EqualTo(1));
        Assert.That(depths![0].QueuedCount, Is.EqualTo(1));

        // Cancel run -> 200 OK
        var cancelResp = await client.PostAsync($"/myagents/runs/{submission.RunId}/cancel", content: null);
        Assert.That(cancelResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Replay cancelled run -> 202 Accepted with new RunId
        var replayResp = await client.PostAsync($"/myagents/runs/{submission.RunId}/replay", content: null);
        Assert.That(replayResp.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var replayed = await replayResp.Content.ReadFromJsonAsync<AgentRunSubmission>();
        Assert.That(replayed?.RunId, Is.Not.EqualTo(submission.RunId));

        // 404 NotFound paths for unknown run IDs and non-terminal replay
        Assert.That((await client.GetAsync("/myagents/runs/does-not-exist")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await client.PostAsync("/myagents/runs/does-not-exist/cancel", null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await client.PostAsync("/myagents/runs/does-not-exist/replay", null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await client.PostAsync($"/myagents/runs/{replayed!.RunId}/replay", null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // Resume endpoint: empty body -> 400, unknown run -> 404, waiting run -> 200
        using var emptyContent = new StringContent("");
        Assert.That((await client.PostAsync($"/myagents/runs/{replayed.RunId}/resume", emptyContent)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var unknownResumeContent = new StringContent("{\"approved\":true}");
        Assert.That((await client.PostAsync("/myagents/runs/does-not-exist/resume", unknownResumeContent)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var lease = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        Assert.That(lease, Is.Not.Null);
        await backend.WaitForInputAsync(lease!, "{}", "approval required");
        using var validResumeContent = new StringContent("{\"approved\":true}");
        Assert.That((await client.PostAsync($"/myagents/runs/{replayed.RunId}/resume", validResumeContent)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Replay-batch endpoint -> 202 Accepted (Limit: 1 stays within MaxOutstandingRunsPerScope = 1)
        await backend.CancelAsync(replayed.RunId);
        var batchResp = await client.PostAsJsonAsync(
            "/myagents/runs/replay-batch",
            new AgentRunQuery(ScopeKey: "acme", Status: AgentRunStatus.Cancelled, Limit: 1));
        Assert.That(batchResp.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var batchResult = await batchResp.Content.ReadFromJsonAsync<AgentRunReplayBatchResult>();
        Assert.That(batchResult!.Replayed, Has.Count.EqualTo(1));
    }

    // ---------------------------------------------------------------------------------------------
    // RFC 0010 §5.3 (R3): tenant isolation
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task Default_options_reject_every_endpoint_with_403_when_no_tenant_is_resolved()
    {
        var backend = new InMemoryAgentRunBackend();
        var existing = await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "b"));

        await using var host = await ControlPlaneHost.StartAsync(backend, configure: null);

        var responses = new[]
        {
            await host.SendAsync(HttpMethod.Post, "/myagents/runs", tenant: null, JsonContent.Create(new AgentRunRequest("h", "{}"))),
            await host.SendAsync(HttpMethod.Get, $"/myagents/runs/{existing.RunId}", tenant: null),
            await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null),
            await host.SendAsync(HttpMethod.Get, "/myagents/runs/depths", tenant: null),
            await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{existing.RunId}/replay", tenant: null),
            await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", tenant: null, JsonContent.Create(new AgentRunQuery())),
            await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{existing.RunId}/cancel", tenant: null),
            await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{existing.RunId}/resume", tenant: null, new StringContent("{}")),
        };

        await Assert.MultipleAsync(async () =>
        {
            foreach (var response in responses)
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), response.RequestMessage?.RequestUri?.ToString());

            var all = await backend.ListRunsAsync(new AgentRunQuery());
            Assert.That(all, Has.Count.EqualTo(1), "No run may be submitted without a tenant.");
            Assert.That(all[0].Status, Is.EqualTo(AgentRunStatus.Queued), "No run may be cancelled without a tenant.");
        });
    }

    [Test]
    public async Task Tenant_cannot_get_cancel_resume_or_replay_another_tenants_runs()
    {
        var backend = new InMemoryAgentRunBackend();
        var failedB = await SubmitAndFailAsync(backend, "b");
        var queuedB = await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "b"));

        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That((await host.SendAsync(HttpMethod.Get, $"/myagents/runs/{queuedB.RunId}", "a")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{queuedB.RunId}/cancel", "a")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{queuedB.RunId}/resume", "a", new StringContent("{\"ok\":true}"))).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{failedB}/replay", "a")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            Assert.That((await backend.GetAsync(queuedB.RunId))!.Status, Is.EqualTo(AgentRunStatus.Queued), "Tenant b's run must not be cancelled by tenant a.");
            Assert.That(await backend.ListRunsAsync(new AgentRunQuery()), Has.Count.EqualTo(2), "Tenant b's failed run must not be replayed by tenant a.");

            // Tenant b still has full access to its own runs.
            Assert.That((await host.SendAsync(HttpMethod.Get, $"/myagents/runs/{queuedB.RunId}", "b")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [Test]
    public async Task Mismatched_scope_on_submit_list_depths_and_replay_batch_returns_403()
    {
        var backend = new InMemoryAgentRunBackend();
        await SubmitAndFailAsync(backend, "b");

        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var submit = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "a", JsonContent.Create(new AgentRunRequest("h", "{}", ScopeKey: "b")));
        var list = await host.SendAsync(HttpMethod.Get, "/myagents/runs?scopeKey=b", "a");
        var depths = await host.SendAsync(HttpMethod.Get, "/myagents/runs/depths?scopeKey=b", "a");
        var replayBatch = await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a", JsonContent.Create(new AgentRunQuery(ScopeKey: "b")));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(depths.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(replayBatch.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await backend.ListRunsAsync(new AgentRunQuery()), Has.Count.EqualTo(1), "Nothing may be submitted or replayed into tenant b.");
        });
    }

    [Test]
    public async Task Own_tenant_submit_list_depths_and_replay_batch_are_scoped_to_the_caller()
    {
        var backend = new InMemoryAgentRunBackend();
        var failedA = await SubmitAndFailAsync(backend, "a");
        var failedB = await SubmitAndFailAsync(backend, "b");

        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        // A null ScopeKey is stamped with the caller's tenant.
        var submit = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "a", JsonContent.Create(new AgentRunRequest("h", "{}")));
        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var submission = await submit.Content.ReadFromJsonAsync<AgentRunSubmission>();
        Assert.That((await backend.GetAsync(submission!.RunId))!.Request.ScopeKey, Is.EqualTo("a"));

        // Explicit own scope is allowed.
        var ownScopeList = await host.SendAsync(HttpMethod.Get, "/myagents/runs?scopeKey=a", "a");
        Assert.That(ownScopeList.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var list = await (await host.SendAsync(HttpMethod.Get, "/myagents/runs", "a")).Content.ReadFromJsonAsync<AgentRunRecord[]>();
        var depths = await (await host.SendAsync(HttpMethod.Get, "/myagents/runs/depths", "a")).Content.ReadFromJsonAsync<AgentScopeQueueDepth[]>();

        var replayBatch = await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a", JsonContent.Create(new AgentRunQuery(Status: AgentRunStatus.Failed)));
        var replayed = (await replayBatch.Content.ReadFromJsonAsync<AgentRunReplayBatchResult>())!.Replayed;

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(list!.Select(r => r.Request.ScopeKey), Is.All.EqualTo("a"));
            Assert.That(list!.Select(r => r.RunId), Does.Contain(failedA).And.Not.Contain(failedB));
            Assert.That(depths!.Select(d => d.ScopeKey), Is.All.EqualTo("a"));

            Assert.That(replayBatch.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { failedA }));
            Assert.That((await backend.GetAsync(replayed[0].Submission.RunId))!.Request.ScopeKey, Is.EqualTo("a"));
            var bRuns = await backend.ListRunsAsync(new AgentRunQuery(ScopeKey: "b"));
            Assert.That(bRuns, Has.Count.EqualTo(1), "Tenant b's failed run must not be replayed.");
        });
    }

    /// <summary>RFC 0010 §6.10 (R14): a reused idempotency key with a different request is 409, not a 500 or a dedup.</summary>
    [Test]
    public async Task Submit_returns_409_when_an_idempotency_key_is_reused_for_a_different_request()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var first = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "a",
            JsonContent.Create(new AgentRunRequest("h", "{\"n\":1}", IdempotencyKey: "k")));
        var repeat = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "a",
            JsonContent.Create(new AgentRunRequest("h", "{\"n\":1}", IdempotencyKey: "k")));
        var conflict = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "a",
            JsonContent.Create(new AgentRunRequest("h", "{\"n\":2}", IdempotencyKey: "k")));
        var otherTenant = await host.SendAsync(HttpMethod.Post, "/myagents/runs", "b",
            JsonContent.Create(new AgentRunRequest("h", "{\"n\":2}", IdempotencyKey: "k")));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That((await repeat.Content.ReadFromJsonAsync<AgentRunSubmission>())!.WasDeduplicated, Is.True);
            Assert.That(conflict.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(conflict.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
            Assert.That(otherTenant.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), "keys are per tenant");
        });
    }

    [Test]
    public async Task Ambient_tenant_context_is_used_when_no_resolver_is_configured()
    {
        var backend = new InMemoryAgentRunBackend();
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "a"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "b"));

        await using var host = await ControlPlaneHost.StartAsync(
            backend,
            configure: null,
            useAmbientTenantMiddleware: true);

        var scoped = await host.SendAsync(HttpMethod.Get, "/myagents/runs", "a");
        var unscoped = await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(scoped.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var runs = await scoped.Content.ReadFromJsonAsync<AgentRunRecord[]>();
            Assert.That(runs!.Select(r => r.Request.ScopeKey), Is.EqualTo(new[] { "a" }));
            Assert.That(unscoped.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });
    }

    [Test]
    public async Task AllowUnscopedAccess_still_scopes_requests_that_resolve_a_tenant()
    {
        var backend = new InMemoryAgentRunBackend();
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "a"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "b"));

        await using var host = await ControlPlaneHost.StartAsync(backend, opts =>
        {
            HeaderTenantResolver(opts);
            opts.AllowUnscopedAccess = true;
        });

        var admin = await (await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null)).Content.ReadFromJsonAsync<AgentRunRecord[]>();
        var tenantA = await (await host.SendAsync(HttpMethod.Get, "/myagents/runs", "a")).Content.ReadFromJsonAsync<AgentRunRecord[]>();

        Assert.Multiple(() =>
        {
            Assert.That(admin, Has.Length.EqualTo(2));
            Assert.That(tenantA!.Select(r => r.Request.ScopeKey), Is.EqualTo(new[] { "a" }));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // RFC 0010 §5.4 (R4): lossless HTTP cursor pagination + 400 on invalid queries
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task List_endpoint_pages_losslessly_over_runs_sharing_CreatedAt()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var backend = new InMemoryAgentRunBackend(timeProvider: clock);
        var submitted = new List<string>();
        for (var i = 0; i < 5; i++)
            submitted.Add((await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "a"))).RunId);

        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var seen = new List<string>();
        string url = "/myagents/runs?limit=2";
        for (var pages = 0; pages < 10; pages++)
        {
            var page = await (await host.SendAsync(HttpMethod.Get, url, "a")).Content.ReadFromJsonAsync<AgentRunRecord[]>();
            seen.AddRange(page!.Select(r => r.RunId));
            if (page!.Length < 2)
                break;

            var last = page[^1];
            url = $"/myagents/runs?limit=2&createdBefore={Uri.EscapeDataString(last.CreatedAt.ToString("O"))}&createdBeforeRunId={Uri.EscapeDataString(last.RunId)}";
        }

        Assert.That(seen, Is.EquivalentTo(submitted));
        Assert.That(seen, Is.Unique);
    }

    [TestCase("/myagents/runs?limit=0")]
    [TestCase("/myagents/runs?createdBeforeRunId=abc")]
    public async Task List_endpoint_returns_400_for_invalid_queries(string url)
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var response = await host.SendAsync(HttpMethod.Get, url, "a");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Replay_batch_endpoint_returns_400_for_invalid_filter()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var response = await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a", JsonContent.Create(new AgentRunQuery(Limit: 0)));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Replay_batch_endpoint_rejects_limit_above_MaxLimit_with_400()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);

        var response = await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a",
            JsonContent.Create(new AgentRunQuery(Limit: AgentRunQuery.MaxLimit + 1)));
        var list = await host.SendAsync(HttpMethod.Get, $"/myagents/runs?limit={AgentRunQuery.MaxLimit + 1}", "a");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Replay_batch_endpoint_is_idempotent_across_calls()
    {
        var backend = new InMemoryAgentRunBackend();
        var failed = await SubmitAndFailAsync(backend, "a");
        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);
        var filter = JsonContent.Create(new AgentRunQuery(Status: AgentRunStatus.Failed));

        var first = await (await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a", filter)).Content.ReadFromJsonAsync<AgentRunReplayBatchResult>();
        var second = await (await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a", JsonContent.Create(new AgentRunQuery(Status: AgentRunStatus.Failed)))).Content.ReadFromJsonAsync<AgentRunReplayBatchResult>();

        Assert.Multiple(() =>
        {
            Assert.That(first!.Replayed.Single().SourceRunId, Is.EqualTo(failed));
            Assert.That(first.Replayed.Single().Submission.WasDeduplicated, Is.False);
            Assert.That(second!.Replayed.Single().Submission.RunId, Is.EqualTo(first.Replayed.Single().Submission.RunId));
            Assert.That(second.Replayed.Single().Submission.WasDeduplicated, Is.True);
        });
    }

    [Test]
    public async Task Replay_batch_endpoint_returns_429_with_partial_result_when_admission_stops_it()
    {
        // Seed three failed runs with no limit, then cap the scope at one outstanding run.
        var quotas = new MutableQuotaProvider();
        var backend = new InMemoryAgentRunBackend(timeProvider: null, options: new AgentRunBackendOptions { QuotaProvider = quotas });
        var failed = new List<string>();
        for (var i = 0; i < 3; i++)
            failed.Add(await SubmitAndFailAsync(backend, "a"));
        quotas.MaxOutstanding = 1;

        await using var host = await ControlPlaneHost.StartAsync(backend, HeaderTenantResolver);
        var response = await host.SendAsync(HttpMethod.Post, "/myagents/runs/replay-batch", "a",
            JsonContent.Create(new AgentRunQuery(Status: AgentRunStatus.Failed)));
        var result = await response.Content.ReadFromJsonAsync<AgentRunReplayBatchResult>();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(result!.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { failed[2] }), "Newest source first; one admitted.");
            Assert.That(result.AdmissionRejection, Is.Not.Null.And.Not.Empty);
            Assert.That(result.NextPage, Is.Not.Null);
            Assert.That(result.NextPage!.ScopeKey, Is.EqualTo("a"));
        });
    }

    private static void HeaderTenantResolver(MyAgentsControlPlaneEndpointOptions options) =>
        options.TenantResolver = ctx => ctx.Request.Headers[TenantHeader].FirstOrDefault();

    private static async Task<string> SubmitAndFailAsync(InMemoryAgentRunBackend backend, string scope)
    {
        var submission = await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: scope));
        var lease = await backend.ClaimAsync("seed-worker", TimeSpan.FromMinutes(1));
        Assert.That(lease?.RunId, Is.EqualTo(submission.RunId), "Seed precondition: only one queued run at a time.");
        await backend.FailAsync(lease!, new AgentRunFailure("seed", "seeded failure", Retryable: false));
        return submission.RunId;
    }

    private sealed class MutableQuotaProvider : IAgentTenantQuotaProvider
    {
        public int? MaxOutstanding { get; set; }

        public ValueTask<AgentTenantQuota?> GetQuotaAsync(string scopeKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AgentTenantQuota?>(new AgentTenantQuota(MaxOutstandingRuns: MaxOutstanding));
    }

    /// <summary>H1: a tenant ID the context rejects is a 400, not an unhandled 500 on every endpoint.</summary>
    [Test]
    public async Task Invalid_tenant_id_returns_400_instead_of_500()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, opts => opts.TenantResolver = _ => "bad:tenant");

        var response = await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    /// <summary>H1: a throwing tenant resolver is reported as a request error, not an unhandled 500.</summary>
    [Test]
    public async Task Throwing_tenant_resolver_returns_400_instead_of_500()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(backend, opts =>
            opts.TenantResolver = _ => throw new ArgumentException("The tenant header is malformed.", "X-Tenant-Id"));

        var response = await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    /// <summary>H2: a malformed resume payload is a 400 and never reaches the run.</summary>
    [Test]
    public async Task Malformed_resume_payload_returns_400_and_leaves_the_run_waiting()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "a"));
        var lease = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        Assert.That(lease, Is.Not.Null);
        Assert.That(await backend.WaitForInputAsync(lease!, "{}", "approval required"), Is.True);

        await using var host = await ControlPlaneHost.StartAsync(
            backend,
            opts => opts.TenantResolver = context => context.Request.Headers[TenantHeader].FirstOrDefault());

        using var malformed = new StringContent("{not json");
        var response = await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{submission.RunId}/resume", "a", malformed);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(backend.GetAsync(submission.RunId).AsTask().Result!.Status,
                Is.EqualTo(AgentRunStatus.WaitingForInput));
        });
    }

    /// <summary>H4: <c>status=42</c> is a bad request, not an undefined enum.</summary>
    [Test]
    public async Task Undefined_status_filter_returns_400()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartAsync(
            backend,
            opts => opts.TenantResolver = context => context.Request.Headers[TenantHeader].FirstOrDefault());

        var response = await host.SendAsync(HttpMethod.Get, "/myagents/runs?status=42", "a");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    /// <summary>H3: a backend without a control plane answers 501 instead of throwing a 500.</summary>
    [Test]
    public async Task Backend_without_a_control_plane_returns_501()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartBackendOnlyAsync(
            backend,
            opts => opts.AllowUnscopedAccess = true);

        var response = await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented));
    }

    [Test]
    public async Task Backend_only_unscoped_host_serves_backend_routes_and_keeps_control_plane_routes_501()
    {
        var backend = new InMemoryAgentRunBackend();
        await using var host = await ControlPlaneHost.StartBackendOnlyAsync(
            backend,
            opts => opts.AllowUnscopedAccess = true);

        var submitResp = await host.SendAsync(
            HttpMethod.Post,
            "/myagents/runs",
            tenant: null,
            JsonContent.Create(new AgentRunRequest("h", "{}")));
        Assert.That(submitResp.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var submission = await submitResp.Content.ReadFromJsonAsync<AgentRunSubmission>();
        Assert.That(submission, Is.Not.Null);

        var getResp = await host.SendAsync(HttpMethod.Get, $"/myagents/runs/{submission!.RunId}", tenant: null);
        var cancelResp = await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{submission.RunId}/cancel", tenant: null);
        var listResp = await host.SendAsync(HttpMethod.Get, "/myagents/runs", tenant: null);
        var depthsResp = await host.SendAsync(HttpMethod.Get, "/myagents/runs/depths", tenant: null);
        var replayResp = await host.SendAsync(HttpMethod.Post, $"/myagents/runs/{submission.RunId}/replay", tenant: null);
        var replayBatchResp = await host.SendAsync(
            HttpMethod.Post,
            "/myagents/runs/replay-batch",
            tenant: null,
            JsonContent.Create(new AgentRunQuery()));

        Assert.Multiple(() =>
        {
            Assert.That(getResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(cancelResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(listResp.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented));
            Assert.That(depthsResp.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented));
            Assert.That(replayResp.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented));
            Assert.That(replayBatchResp.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented));
        });
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class ControlPlaneHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private ControlPlaneHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<ControlPlaneHost> StartAsync(
            InMemoryAgentRunBackend backend,
            Action<MyAgentsControlPlaneEndpointOptions>? configure,
            bool useAmbientTenantMiddleware = false)
            => await StartCoreAsync(backend, configure, useAmbientTenantMiddleware, registerControlPlane: true);

        /// <summary>Starts a host whose backend has no <see cref="IAgentRunControlPlane"/> (H3).</summary>
        public static async Task<ControlPlaneHost> StartBackendOnlyAsync(
            IAgentRunBackend backend,
            Action<MyAgentsControlPlaneEndpointOptions>? configure)
            => await StartCoreAsync(backend, configure, useAmbientTenantMiddleware: false, registerControlPlane: false);

        private static async Task<ControlPlaneHost> StartCoreAsync(
            IAgentRunBackend backend,
            Action<MyAgentsControlPlaneEndpointOptions>? configure,
            bool useAmbientTenantMiddleware,
            bool registerControlPlane)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(backend);
            if (registerControlPlane)
                builder.Services.AddSingleton(backend as IAgentRunControlPlane ?? throw new InvalidOperationException("The test backend must implement the control plane."));
            builder.Services.AddSingleton<IAgentTenantContextAccessor, AsyncLocalAgentTenantContextAccessor>();

            var app = builder.Build();
            if (useAmbientTenantMiddleware)
            {
                app.Use(async (context, next) =>
                {
                    var tenant = context.Request.Headers[TenantHeader].FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(tenant))
                    {
                        await next(context);
                        return;
                    }

                    var accessor = context.RequestServices.GetRequiredService<IAgentTenantContextAccessor>();
                    using (accessor.BeginScope(new AgentTenantContext(tenant)))
                        await next(context);
                });
            }

            app.MapMyAgentsControlPlane("/myagents", configure);
            await app.StartAsync();

            var client = app.GetTestClient();
            return new ControlPlaneHost(app, client);
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? tenant, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            if (tenant is not null)
                request.Headers.Add(TenantHeader, tenant);

            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
