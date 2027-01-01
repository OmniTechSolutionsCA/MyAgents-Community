using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyAgents.AspNetCore;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Edge cases for the control plane over HTTP: tenant resolution failures, the ambient tenant, unscoped admin access,
/// request validation, admission limits, replay and replay-batch. Each test starts its own Kestrel host on a loopback
/// port with the in-memory run backend. No model is involved.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ControlPlaneHttpEdgeCaseUnitTests
{
    private const string TenantHeader = "X-Tenant-Id";
    private const string AmbientHeader = "X-Ambient-Tenant";
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    private const string Handler = "summarise";

    private WebApplication? _app;
    private readonly List<HttpClient> _clients = [];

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

    /// <summary>
    /// Starts a host. By default the backend is registered as <see cref="IAgentRunBackend"/> only and the tenant comes
    /// from the <c>X-Tenant-Id</c> header.
    /// </summary>
    private async Task StartAsync(
        Action<IServiceCollection>? services = null,
        Action<MyAgentsControlPlaneEndpointOptions>? configure = null,
        Action<WebApplication>? middleware = null,
        string prefix = "/myagents")
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (services is null)
            builder.Services.AddSingleton<IAgentRunBackend>(new InMemoryAgentRunBackend());
        else
            services(builder.Services);

        _app = builder.Build();
        middleware?.Invoke(_app);
        _app.MapMyAgentsControlPlane(prefix, configure ?? (options =>
            options.TenantResolver = context => context.Request.Headers[TenantHeader].FirstOrDefault()));
        await _app.StartAsync(TestContext.CurrentContext.CancellationToken);
    }

    private Uri BaseAddress =>
        new(_app!.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.First());

    private HttpClient ClientFor(string? tenant, string header = TenantHeader)
    {
        var client = new HttpClient { BaseAddress = BaseAddress };
        if (tenant is not null)
            client.DefaultRequestHeaders.TryAddWithoutValidation(header, tenant);
        _clients.Add(client);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static string RunBody(string input = "{\"text\":\"hello\"}", string? idempotencyKey = null, string handler = Handler) =>
        JsonSerializer.Serialize(new { handlerId = handler, inputJson = input, idempotencyKey });

    private static JsonElement Prop(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        throw new AssertionException($"No property '{name}' in {element.GetRawText()}");
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(Task<HttpResponseMessage> request, CancellationToken ct)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(ct);
        TestContext.Out.WriteLine($"{(int)response.StatusCode} {body}");
        return (response.StatusCode, body);
    }

    private static async Task<string> SubmitAsync(HttpClient client, string body, CancellationToken ct)
    {
        var (status, text) = await SendAsync(client.PostAsync("/myagents/runs", Json(body), ct), ct);
        Assert.That(status, Is.EqualTo(HttpStatusCode.Accepted), text);
        using var doc = JsonDocument.Parse(text);
        return Prop(doc.RootElement, "runId").GetString()!;
    }

    private static async Task CancelAsync(HttpClient client, string runId, CancellationToken ct)
    {
        var (status, text) = await SendAsync(client.PostAsync($"/myagents/runs/{runId}/cancel", null, ct), ct);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), text);
    }

    private static async Task<JsonElement> ReadRunAsync(HttpClient client, string runId, CancellationToken ct)
    {
        var (status, text) = await SendAsync(client.GetAsync($"/myagents/runs/{runId}", ct), ct);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static List<string> RunIds(string listBody)
    {
        using var doc = JsonDocument.Parse(listBody);
        return doc.RootElement.EnumerateArray().Select(r => Prop(r, "runId").GetString()!).ToList();
    }

    private static void BothRegistrations(IServiceCollection services, InMemoryAgentRunBackend backend)
    {
        services.AddSingleton<IAgentRunBackend>(backend);
        services.AddSingleton<IAgentRunControlPlane>(backend);
    }

    // ---------------------------------------------------------------- tenant resolution

    [Test]
    public async Task TenantResolverThrowingArgumentException_IsABadRequest_NotAServerError()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(configure: o => o.TenantResolver = _ => throw new ArgumentException("bad tenant claim"));

        var (status, body) = await SendAsync(ClientFor(null).GetAsync("/myagents/runs", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(body, Does.Contain("bad tenant claim"));
    }

    [Test]
    public async Task TenantResolverThrowingUnauthorizedAccess_IsForbidden()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(configure: o => o.TenantResolver = _ => throw new UnauthorizedAccessException("not yours"));

        var (status, body) = await SendAsync(ClientFor(null).PostAsync("/myagents/runs", Json(RunBody()), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(body, Does.Contain("not yours"));
    }

    [Test]
    public async Task TenantContainingAColon_IsRejectedAsAnInvalidTenant()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor("tenant:a").PostAsync("/myagents/runs", Json(RunBody()), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest),
            "A tenant ID with ':' is refused by AgentTenantContext and should surface as 400.");
    }

    [Test]
    public async Task WhitespaceTenant_IsTreatedAsNoTenant_AndForbidden()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor("   ").GetAsync("/myagents/runs", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task ForbiddenResponse_IsAProblemDocument()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        using var response = await ClientFor(null).GetAsync("/myagents/runs", ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        using var doc = JsonDocument.Parse(body);
        Assert.That(Prop(doc.RootElement, "title").GetString(), Is.EqualTo("Tenant access denied"));
    }

    /// <summary>Registers the async-local accessor and a middleware that enters a tenant scope from a header.</summary>
    private static void AmbientServices(IServiceCollection services)
    {
        services.AddSingleton<IAgentRunBackend>(new InMemoryAgentRunBackend());
        services.AddSingleton<IAgentTenantContextAccessor>(new AsyncLocalAgentTenantContextAccessor());
    }

    private static void AmbientMiddleware(WebApplication app) =>
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            var tenant = context.Request.Headers[AmbientHeader].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(tenant))
            {
                await next(context);
                return;
            }

            var accessor = context.RequestServices.GetRequiredService<IAgentTenantContextAccessor>();
            using (accessor.BeginScope(new AgentTenantContext(tenant)))
                await next(context);
        });

    [Test]
    public async Task AmbientTenant_IsUsed_WhenNoResolverIsConfigured()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(AmbientServices, configure: _ => { }, middleware: AmbientMiddleware);
        var client = ClientFor(TenantA, AmbientHeader);

        var runId = await SubmitAsync(client, RunBody(), ct);
        var record = await ReadRunAsync(client, runId, ct);

        Assert.That(Prop(Prop(record, "request"), "scopeKey").GetString(), Is.EqualTo(TenantA));
    }

    [Test]
    public async Task Resolver_TakesPrecedenceOverTheAmbientTenant()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(
            AmbientServices,
            configure: o => o.TenantResolver = c => c.Request.Headers[TenantHeader].FirstOrDefault(),
            middleware: AmbientMiddleware);
        var client = ClientFor(TenantA);
        client.DefaultRequestHeaders.Add(AmbientHeader, TenantB);

        var runId = await SubmitAsync(client, RunBody(), ct);
        var record = await ReadRunAsync(client, runId, ct);

        Assert.That(Prop(Prop(record, "request"), "scopeKey").GetString(), Is.EqualTo(TenantA));
    }

    // ---------------------------------------------------------------- unscoped access

    [Test]
    public async Task UnscopedAccess_SeesEveryTenantsRuns_WhenTheControlPlaneIsRegistered()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        await StartAsync(
            s => BothRegistrations(s, backend),
            o =>
            {
                o.TenantResolver = c => c.Request.Headers[TenantHeader].FirstOrDefault();
                o.AllowUnscopedAccess = true;
            });
        var a = await SubmitAsync(ClientFor(TenantA), RunBody(), ct);
        var b = await SubmitAsync(ClientFor(TenantB), RunBody(), ct);
        var admin = ClientFor(null);

        var (status, body) = await SendAsync(admin.GetAsync("/myagents/runs", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(RunIds(body), Is.SupersetOf(new[] { a, b }));
    }

    [Test]
    public async Task UnscopedAccess_WithoutAControlPlaneService_ListingIsNotImplemented()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(configure: o => o.AllowUnscopedAccess = true);

        var (status, _) = await SendAsync(ClientFor(null).GetAsync("/myagents/runs", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.NotImplemented));
    }

    [Test]
    public async Task UnscopedAccess_WithoutAControlPlaneService_StillAcceptsASubmission()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(configure: o => o.AllowUnscopedAccess = true);

        // The 501 message says only listing, queue depths and replay are unavailable; submitting needs only the backend.
        var (status, body) = await SendAsync(ClientFor(null).PostAsync("/myagents/runs", Json(RunBody()), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Accepted), body);
    }

    // ---------------------------------------------------------------- submit validation

    [Test]
    public async Task Submit_WithTheCallersOwnScopeKey_IsAccepted_AndAnotherTenantsIsForbidden()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);

        var own = JsonSerializer.Serialize(new { handlerId = Handler, inputJson = "{}", scopeKey = TenantA });
        var other = JsonSerializer.Serialize(new { handlerId = Handler, inputJson = "{}", scopeKey = TenantB });
        var (ownStatus, _) = await SendAsync(client.PostAsync("/myagents/runs", Json(own), ct), ct);
        var (otherStatus, _) = await SendAsync(client.PostAsync("/myagents/runs", Json(other), ct), ct);

        Assert.That(ownStatus, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(otherStatus, Is.EqualTo(HttpStatusCode.Forbidden), "A run was submitted into another tenant's scope.");
    }

    [TestCase("{\"handlerId\":\"\",\"inputJson\":\"{}\"}", TestName = "Submit_BlankHandler_IsABadRequest")]
    [TestCase("{\"handlerId\":\"h\",\"inputJson\":\"{}\",\"maxAttempts\":0}", TestName = "Submit_ZeroMaxAttempts_IsABadRequest")]
    [TestCase("{\"handlerId\":\"h\",\"inputJson\":\"{}\",\"caseId\":\"c1\"}", TestName = "Submit_CaseIdWithoutBatchId_IsABadRequest")]
    [TestCase("{\"handlerId\":\"h\",\"inputJson\":\"{}\",\"idempotencyKey\":\"  \"}", TestName = "Submit_WhitespaceIdempotencyKey_IsABadRequest")]
    [TestCase("{\"handlerId\":\"h\",", TestName = "Submit_MalformedJson_IsABadRequest")]
    public async Task Submit_InvalidRequest_IsABadRequest(string body)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor(TenantA).PostAsync("/myagents/runs", Json(body), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Submit_OverTheOutstandingRunLimit_IsTooManyRequests_UntilARunFinishes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(s => s.AddSingleton<IAgentRunBackend>(
            new InMemoryAgentRunBackend(null, new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 1 })));
        var client = ClientFor(TenantA);
        var first = await SubmitAsync(client, RunBody("{\"n\":1}"), ct);

        var (rejected, _) = await SendAsync(client.PostAsync("/myagents/runs", Json(RunBody("{\"n\":2}")), ct), ct);
        var (otherTenant, _) = await SendAsync(ClientFor(TenantB).PostAsync("/myagents/runs", Json(RunBody()), ct), ct);
        await CancelAsync(client, first, ct);
        var (afterCancel, _) = await SendAsync(client.PostAsync("/myagents/runs", Json(RunBody("{\"n\":3}")), ct), ct);

        Assert.That(rejected, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(otherTenant, Is.EqualTo(HttpStatusCode.Accepted), "One tenant's limit blocked another tenant.");
        Assert.That(afterCancel, Is.EqualTo(HttpStatusCode.Accepted), "A finished run still counted against the limit.");
    }

    [Test]
    public async Task IdempotencyKeys_AreScopedPerTenant()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var a = await SubmitAsync(ClientFor(TenantA), RunBody("{\"n\":1}", "order-1"), ct);
        var b = await SubmitAsync(ClientFor(TenantB), RunBody("{\"n\":2}", "order-1"), ct);

        Assert.That(b, Is.Not.EqualTo(a), "Two tenants using the same idempotency key shared a run.");
    }

    // ---------------------------------------------------------------- reads and filters

    [Test]
    public async Task ListRuns_StatusAndHandlerFilters_ReturnOnlyMatchingRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        var cancelled = await SubmitAsync(client, RunBody("{\"n\":1}"), ct);
        var queued = await SubmitAsync(client, RunBody("{\"n\":2}"), ct);
        var otherHandler = await SubmitAsync(client, RunBody("{\"n\":3}", handler: "translate"), ct);
        await CancelAsync(client, cancelled, ct);

        var (_, byStatus) = await SendAsync(client.GetAsync("/myagents/runs?status=Cancelled", ct), ct);
        var (_, byHandler) = await SendAsync(client.GetAsync("/myagents/runs?handlerId=translate", ct), ct);
        var (_, both) = await SendAsync(client.GetAsync($"/myagents/runs?status=Queued&handlerId={Handler}", ct), ct);

        Assert.That(RunIds(byStatus), Is.EqualTo(new[] { cancelled }));
        Assert.That(RunIds(byHandler), Is.EqualTo(new[] { otherHandler }));
        Assert.That(RunIds(both), Is.EqualTo(new[] { queued }));
    }

    [Test]
    public async Task ScopeFilter_IsCaseSensitive()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor(TenantA).GetAsync("/myagents/runs?scopeKey=TENANT-A", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task QueueDepths_ForAnotherTenant_AreForbidden_AndWithoutAScopeShowOnlyTheCaller()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        await SubmitAsync(client, RunBody(), ct);
        await SubmitAsync(ClientFor(TenantB), RunBody(), ct);

        var (forbidden, _) = await SendAsync(client.GetAsync($"/myagents/runs/depths?scopeKey={TenantB}", ct), ct);
        var (status, body) = await SendAsync(client.GetAsync("/myagents/runs/depths", ct), ct);

        Assert.That(forbidden, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        using var doc = JsonDocument.Parse(body);
        var scopes = doc.RootElement.EnumerateArray().Select(d => Prop(d, "scopeKey").GetString()).ToList();
        Assert.That(scopes, Is.EqualTo(new[] { TenantA }));
    }

    [Test]
    public async Task ListRuns_UnparseableCursorDate_IsABadRequest()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor(TenantA).GetAsync("/myagents/runs?createdBefore=yesterday-ish", ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task CustomPrefixWithATrailingSlash_ProducesAWorkingLocation()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(prefix: "/api/v1/");
        var client = ClientFor(TenantA);

        using var submit = await client.PostAsync("/api/v1/runs", Json(RunBody()), ct);
        var location = submit.Headers.Location?.ToString();
        TestContext.Out.WriteLine($"Location: {location}");
        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(location, Does.StartWith("/api/v1/runs/").And.Not.Contain("//"));

        var (status, _) = await SendAsync(client.GetAsync(location, ct), ct);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
    }

    // ---------------------------------------------------------------- resume and replay

    [Test]
    public async Task Resume_ARunThatIsNotWaitingForInput_IsNotFound_AndLeavesItQueued()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        var runId = await SubmitAsync(client, RunBody(), ct);

        var (status, _) = await SendAsync(client.PostAsync($"/myagents/runs/{runId}/resume", Json("{\"answer\":1}"), ct), ct);
        var record = await ReadRunAsync(client, runId, ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(Prop(record, "status").GetInt32(), Is.EqualTo((int)AgentRunStatus.Queued));
        Assert.That(Prop(record, "resumeInputJson").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task Replay_IsIdempotent_AndAnUnknownRunIsNotFound()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        var source = await SubmitAsync(client, RunBody(), ct);
        await CancelAsync(client, source, ct);

        var (s1, first) = await SendAsync(client.PostAsync($"/myagents/runs/{source}/replay", null, ct), ct);
        var (s2, second) = await SendAsync(client.PostAsync($"/myagents/runs/{source}/replay", null, ct), ct);
        var (unknown, _) = await SendAsync(client.PostAsync("/myagents/runs/no-such-run/replay", null, ct), ct);

        Assert.That(s1, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(s2, Is.EqualTo(HttpStatusCode.Accepted));
        using var d1 = JsonDocument.Parse(first);
        using var d2 = JsonDocument.Parse(second);
        Assert.That(Prop(d2.RootElement, "runId").GetString(), Is.EqualTo(Prop(d1.RootElement, "runId").GetString()),
            "Replaying the same run twice created two runs.");
        Assert.That(Prop(d2.RootElement, "wasDeduplicated").GetBoolean(), Is.True);
        Assert.That(unknown, Is.EqualTo(HttpStatusCode.NotFound));
    }

    private static string BatchBody(object filter) => JsonSerializer.Serialize(filter);

    [Test]
    public async Task ReplayBatch_ReplaysOnlyTerminalRuns_AndASecondCallDeduplicates()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        var c1 = await SubmitAsync(client, RunBody("{\"n\":1}"), ct);
        var c2 = await SubmitAsync(client, RunBody("{\"n\":2}"), ct);
        await SubmitAsync(client, RunBody("{\"n\":3}"), ct);
        await CancelAsync(client, c1, ct);
        await CancelAsync(client, c2, ct);

        var (s1, first) = await SendAsync(client.PostAsync("/myagents/runs/replay-batch", Json(BatchBody(new { })), ct), ct);
        var (s2, second) = await SendAsync(client.PostAsync("/myagents/runs/replay-batch", Json(BatchBody(new { })), ct), ct);

        Assert.That(s1, Is.EqualTo(HttpStatusCode.Accepted), first);
        Assert.That(s2, Is.EqualTo(HttpStatusCode.Accepted), second);
        using var d1 = JsonDocument.Parse(first);
        using var d2 = JsonDocument.Parse(second);
        var firstSources = Prop(d1.RootElement, "replayed").EnumerateArray().Select(r => Prop(r, "sourceRunId").GetString()).ToList();
        Assert.That(firstSources, Is.EquivalentTo(new[] { c1, c2 }));
        var secondDedup = Prop(d2.RootElement, "replayed").EnumerateArray()
            .Select(r => Prop(Prop(r, "submission"), "wasDeduplicated").GetBoolean()).ToList();
        Assert.That(secondDedup, Is.EqualTo(new[] { true, true }), "A second batch replay created new runs.");
    }

    [Test]
    public async Task ReplayBatch_NeverReplaysAnotherTenantsRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var other = ClientFor(TenantB);
        var foreign = await SubmitAsync(other, RunBody(), ct);
        await CancelAsync(other, foreign, ct);

        var (status, body) = await SendAsync(ClientFor(TenantA).PostAsync("/myagents/runs/replay-batch", Json("{}"), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Accepted));
        using var doc = JsonDocument.Parse(body);
        Assert.That(Prop(doc.RootElement, "replayed").GetArrayLength(), Is.Zero);
    }

    [TestCase("{\"scopeKey\":\"tenant-b\"}", HttpStatusCode.Forbidden, TestName = "ReplayBatch_AnotherTenantsScope_IsForbidden")]
    [TestCase("{\"status\":42}", HttpStatusCode.BadRequest, TestName = "ReplayBatch_UndefinedStatus_IsABadRequest")]
    [TestCase("{\"limit\":0}", HttpStatusCode.BadRequest, TestName = "ReplayBatch_ZeroLimit_IsABadRequest")]
    [TestCase("{\"createdBeforeRunId\":\"x\"}", HttpStatusCode.BadRequest, TestName = "ReplayBatch_CursorRunIdWithoutDate_IsABadRequest")]
    public async Task ReplayBatch_InvalidFilter_IsRejected(string filter, HttpStatusCode expected)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();

        var (status, _) = await SendAsync(ClientFor(TenantA).PostAsync("/myagents/runs/replay-batch", Json(filter), ct), ct);

        Assert.That(status, Is.EqualTo(expected));
    }

    [Test]
    public async Task ReplayBatch_WithANonReplayableStatusFilter_ReplaysNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync();
        var client = ClientFor(TenantA);
        await SubmitAsync(client, RunBody(), ct);

        var filter = BatchBody(new { status = (int)AgentRunStatus.Queued });
        var (status, body) = await SendAsync(client.PostAsync("/myagents/runs/replay-batch", Json(filter), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Accepted));
        using var doc = JsonDocument.Parse(body);
        Assert.That(Prop(doc.RootElement, "replayed").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task ReplayBatch_StoppedByAdmission_IsTooManyRequests_AndStillReportsWhatWasReplayed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await StartAsync(s => s.AddSingleton<IAgentRunBackend>(
            new InMemoryAgentRunBackend(null, new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 1 })));
        var client = ClientFor(TenantA);
        var r1 = await SubmitAsync(client, RunBody("{\"n\":1}"), ct);
        await CancelAsync(client, r1, ct);
        var r2 = await SubmitAsync(client, RunBody("{\"n\":2}"), ct);
        await CancelAsync(client, r2, ct);

        var (status, body) = await SendAsync(client.PostAsync("/myagents/runs/replay-batch", Json("{}"), ct), ct);

        Assert.That(status, Is.EqualTo(HttpStatusCode.TooManyRequests));
        using var doc = JsonDocument.Parse(body);
        Assert.That(Prop(doc.RootElement, "replayed").GetArrayLength(), Is.EqualTo(1));
        Assert.That(Prop(doc.RootElement, "admissionRejection").GetString(), Is.Not.Null.And.Not.Empty);
        Assert.That(Prop(doc.RootElement, "nextPage").ValueKind, Is.EqualTo(JsonValueKind.Object),
            "A stopped batch must say where to resume.");
    }
}
