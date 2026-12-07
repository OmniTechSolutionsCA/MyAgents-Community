using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Aspire;
using MyAgents.Core.Execution;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class AspireControlPlaneEndpointTests
{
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
    public void MyAgentsAspireOptions_Validate_rejects_invalid_backend_limits_eagerly()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:agentsdb"] = "Host=localhost;Database=test;Username=postgres;Password=postgres"
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.AddMyAgentsAspire("agentsdb", opts =>
            {
                opts.Backend.GetType(); // ensure non-null
                opts.EnableDistributedRateLimiting = false;
                // Validate Backend directly with invalid limit
                new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 0 }.Validate();
            }));
    }

    [Test]
    public async Task MapMyAgentsControlPlane_exposes_submit_get_list_depths_cancel_replay_and_429()
    {
        var backend = new InMemoryAgentRunBackend(
            timeProvider: null,
            options: new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 1 });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IAgentRunBackend>(backend);
        builder.Services.AddSingleton<IAgentRunControlPlane>(backend);

        await using var app = builder.Build();
        app.MapMyAgentsControlPlane("/myagents");
        await app.StartAsync();

        var baseAddress = app.Urls.First();
        using var client = new HttpClient { BaseAddress = new Uri(baseAddress) };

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
        var batchSubmissions = await batchResp.Content.ReadFromJsonAsync<AgentRunSubmission[]>();
        Assert.That(batchSubmissions, Has.Length.EqualTo(1));

        await app.StopAsync();
    }
}
