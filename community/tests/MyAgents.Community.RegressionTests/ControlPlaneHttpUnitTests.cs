using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyAgents.AspNetCore;
using MyAgents.Core.Execution;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// The durable-run control plane over HTTP: a real Kestrel host on a loopback port, the in-memory run backend, and
/// tenant isolation decided by an <c>X-Tenant-Id</c> header. No model is involved.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ControlPlaneHttpUnitTests
{
    private const string TenantHeader = "X-Tenant-Id";
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    private const string Handler = "summarise";

    private WebApplication? _app;
    private readonly List<HttpClient> _clients = [];

    [SetUp]
    public async Task StartHost()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IAgentRunBackend>(new InMemoryAgentRunBackend());

        _app = builder.Build();
        _app.MapMyAgentsControlPlane("/myagents", options =>
        {
            options.TenantResolver = context => context.Request.Headers[TenantHeader].FirstOrDefault();
        });
        await _app.StartAsync(ct);
    }

    [TearDown]
    public async Task StopHost()
    {
        foreach (var client in _clients)
            client.Dispose();
        _clients.Clear();

        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    private Uri BaseAddress =>
        new(_app!.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.First());

    /// <summary>A client that presents a tenant, or no tenant when <paramref name="tenant"/> is null.</summary>
    private HttpClient ClientFor(string? tenant)
    {
        var client = new HttpClient { BaseAddress = BaseAddress };
        if (tenant is not null)
            client.DefaultRequestHeaders.Add(TenantHeader, tenant);
        _clients.Add(client);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static string RunBody(string input = "{\"text\":\"hello\"}", string? idempotencyKey = null) =>
        idempotencyKey is null
            ? JsonSerializer.Serialize(new { handlerId = Handler, inputJson = input })
            : JsonSerializer.Serialize(new { handlerId = Handler, inputJson = input, idempotencyKey });

    /// <summary>Reads a property by name, ignoring the case that the server's JSON naming used.</summary>
    private static JsonElement Prop(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        throw new AssertionException($"No property '{name}' in {element.GetRawText()}");
    }

    /// <summary>Submits a run as the client's tenant and returns its run ID.</summary>
    private static async Task<string> SubmitAsync(HttpClient client, string body, CancellationToken ct)
    {
        using var response = await client.PostAsync("/myagents/runs", Json(body), ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), await response.Content.ReadAsStringAsync(ct));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Prop(doc.RootElement, "runId").GetString()!;
    }

    [Test]
    public async Task SubmitAccepted_AndTheRunCanBeReadBackAtItsLocation()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);

        using var submit = await client.PostAsync("/myagents/runs", Json(RunBody()), ct);
        var submitBody = await submit.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"Submit: {(int)submit.StatusCode} {submitBody}");
        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), submitBody);
        var location = submit.Headers.Location?.ToString();
        Assert.That(location, Does.StartWith("/myagents/runs/"));

        using var doc = JsonDocument.Parse(submitBody);
        var runId = Prop(doc.RootElement, "runId").GetString();
        Assert.That(location, Is.EqualTo($"/myagents/runs/{runId}"));

        using var read = await client.GetAsync(location, ct);
        var readBody = await read.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"Read: {(int)read.StatusCode} {readBody}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), readBody);
        using var record = JsonDocument.Parse(readBody);
        // The record nests the submitted request; the tenant is stamped on it as the scope key.
        var request = Prop(record.RootElement, "request");
        Assert.That(Prop(request, "handlerId").GetString(), Is.EqualTo(Handler));
        Assert.That(Prop(request, "scopeKey").GetString(), Is.EqualTo(TenantA),
            "The run was not stamped with the submitting tenant.");
    }

    [Test]
    public async Task AnotherTenant_CannotSeeChangeOrReplayTheRun()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var owner = ClientFor(TenantA);
        var other = ClientFor(TenantB);
        var runId = await SubmitAsync(owner, RunBody(), ct);

        using var read = await other.GetAsync($"/myagents/runs/{runId}", ct);
        using var cancel = await other.PostAsync($"/myagents/runs/{runId}/cancel", null, ct);
        using var replay = await other.PostAsync($"/myagents/runs/{runId}/replay", null, ct);
        using var list = await other.GetAsync("/myagents/runs", ct);
        var listBody = await list.Content.ReadAsStringAsync(ct);

        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Another tenant could read the run.");
        Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Another tenant could cancel the run.");
        Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Another tenant could replay the run.");
        Assert.That(listBody, Does.Not.Contain(runId), "The run appeared in another tenant's listing.");
    }

    [Test]
    public async Task NoTenant_IsForbiddenFromEveryOperation()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var anonymous = ClientFor(null);

        using var submit = await anonymous.PostAsync("/myagents/runs", Json(RunBody()), ct);
        using var list = await anonymous.GetAsync("/myagents/runs", ct);

        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task ScopeFilter_MustMatchTheCallersTenant()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var runId = await SubmitAsync(client, RunBody(), ct);

        using var sameTenant = await client.GetAsync($"/myagents/runs?scopeKey={TenantA}", ct);
        using var otherTenant = await client.GetAsync($"/myagents/runs?scopeKey={TenantB}", ct);
        var sameBody = await sameTenant.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"Own scope: {sameBody}");

        Assert.That(sameTenant.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(sameBody, Does.Contain(runId), "The caller's own scope did not list its run.");
        Assert.That(otherTenant.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
            "A scope filter naming another tenant was not refused.");
    }

    [Test]
    public async Task UndefinedStatusFilter_IsABadRequest()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);

        using var response = await client.GetAsync("/myagents/runs?status=42", ct);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task IdempotencyKey_ReturnsTheSameRun_ForTheSameInput_AndConflictsForADifferentOne()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var first = await SubmitAsync(client, RunBody("{\"n\":1}", "order-7"), ct);

        var repeat = await SubmitAsync(client, RunBody("{\"n\":1}", "order-7"), ct);

        using var conflict = await client.PostAsync("/myagents/runs", Json(RunBody("{\"n\":2}", "order-7")), ct);
        Assert.That(repeat, Is.EqualTo(first), "The same idempotency key and input created a second run.");
        Assert.That(conflict.StatusCode, Is.EqualTo(HttpStatusCode.Conflict),
            "The same idempotency key with different input was not reported as a conflict.");
    }

    [Test]
    public async Task CancelAQueuedRun_IsOkAndAUnknownRunIsNotFound()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var runId = await SubmitAsync(client, RunBody(), ct);

        using var cancel = await client.PostAsync($"/myagents/runs/{runId}/cancel", null, ct);
        using var unknown = await client.PostAsync("/myagents/runs/no-such-run/cancel", null, ct);

        Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ReplayOfACancelledRun_ProducesANewRun_ButAQueuedRunIsNotReplayable()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var queued = await SubmitAsync(client, RunBody("{\"n\":\"queued\"}"), ct);
        var cancelled = await SubmitAsync(client, RunBody("{\"n\":\"cancelled\"}"), ct);
        using (await client.PostAsync($"/myagents/runs/{cancelled}/cancel", null, ct)) { }

        using var replay = await client.PostAsync($"/myagents/runs/{cancelled}/replay", null, ct);
        using var replayQueued = await client.PostAsync($"/myagents/runs/{queued}/replay", null, ct);
        var replayBody = await replay.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"Replay: {(int)replay.StatusCode} {replayBody}");

        Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), replayBody);
        using (var doc = JsonDocument.Parse(replayBody))
        {
            var newRunId = Prop(doc.RootElement, "runId").GetString();
            Assert.That(newRunId, Is.Not.EqualTo(cancelled), "The replay reused the original run's ID.");
        }

        Assert.That(replayQueued.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "A run that has not finished was replayed.");
    }

    [Test]
    public async Task QueueDepths_CountTheTenantsQueuedRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        await SubmitAsync(client, RunBody("{\"n\":1}"), ct);
        await SubmitAsync(client, RunBody("{\"n\":2}"), ct);

        using var response = await client.GetAsync($"/myagents/runs/depths?scopeKey={TenantA}", ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"Depths: {body}");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        using var doc = JsonDocument.Parse(body);
        var depth = doc.RootElement.EnumerateArray().Single();
        Assert.That(Prop(depth, "queuedCount").GetInt32(), Is.EqualTo(2));
    }

    [Test]
    public async Task Resume_WithAMalformedPayload_IsRejectedBeforeTheRunIsTouched()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var runId = await SubmitAsync(client, RunBody(), ct);

        using var malformed = await client.PostAsync($"/myagents/runs/{runId}/resume", Json("{not json"), ct);
        using var empty = await client.PostAsync($"/myagents/runs/{runId}/resume", Json("   "), ct);

        Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task ListRuns_PagesWithTheLastRecordAsTheCursor_AndReturnsEveryRunOnce()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var client = ClientFor(TenantA);
        var submitted = new List<string>();
        for (var i = 0; i < 5; i++)
            submitted.Add(await SubmitAsync(client, RunBody($"{{\"n\":{i}}}"), ct));
        await SubmitAsync(ClientFor(TenantB), RunBody(), ct);

        var seen = new List<string>();
        var url = "/myagents/runs?limit=2";
        for (var page = 0; page < 10; page++)
        {
            using var response = await client.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            using var doc = JsonDocument.Parse(body);
            var runs = doc.RootElement.EnumerateArray().ToList();
            if (runs.Count == 0)
                break;
            Assert.That(runs, Has.Count.LessThanOrEqualTo(2));
            seen.AddRange(runs.Select(r => Prop(r, "runId").GetString()!));
            var last = runs[^1];
            var createdAt = Uri.EscapeDataString(Prop(last, "createdAt").GetString()!);
            url = $"/myagents/runs?limit=2&createdBefore={createdAt}&createdBeforeRunId={Prop(last, "runId").GetString()}";
        }

        Assert.That(seen, Is.Unique);
        Assert.That(seen, Is.EquivalentTo(submitted), "Paging over HTTP lost or leaked a run.");
    }

    [TestCase("limit=0")]
    [TestCase("limit=1001")]
    [TestCase("createdBeforeRunId=abc")]
    public async Task ListRuns_AnInvalidPageQuery_IsABadRequest(string query)
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        using var response = await ClientFor(TenantA).GetAsync($"/myagents/runs?{query}", ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"{query}: {(int)response.StatusCode} {body}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }
}
