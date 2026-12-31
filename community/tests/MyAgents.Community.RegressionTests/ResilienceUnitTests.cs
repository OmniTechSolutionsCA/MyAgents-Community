using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>Circuit breaker and fallback behaviour, driven through a real agent turn with a scripted model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ResilienceUnitTests
{
    [Test]
    public async Task CircuitBreaker_OpensAfterTransientFailuresAndRejectsWithoutCallingTheModel()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => throw new HttpRequestException("simulated 503"));
        var breaker = new CircuitBreakerMiddleware(failureThreshold: 2, openDuration: TimeSpan.FromMinutes(1));
        var session = AgentTestKit.CreateSession(chat, "cb-open", [new MiddlewareFeature(breaker)]);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());

        Assert.That(breaker.State, Is.EqualTo(CircuitState.Open), "Two transient failures should open the circuit.");

        await Assert.ThrowsAsync<CircuitBreakerOpenException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());

        Assert.That(chat.Calls, Is.EqualTo(2), "The open circuit still called the model.");
    }

    [Test]
    public async Task CircuitBreaker_HalfOpensAfterCooldownAndClosesOnSuccess()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var failing = true;
        var chat = new ScriptedChatClient(_ => failing
            ? throw new HttpRequestException("simulated 503")
            : "Recovered.");
        var breaker = new CircuitBreakerMiddleware(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(300));
        var session = AgentTestKit.CreateSession(chat, "cb-half-open", [new MiddlewareFeature(breaker)]);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());
        Assert.That(breaker.State, Is.EqualTo(CircuitState.Open));

        await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
        Assert.That(breaker.State, Is.EqualTo(CircuitState.HalfOpen), "The circuit did not move to half-open after the cooldown.");

        failing = false;
        var result = await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        Assert.That(AgentTestKit.AssistantText(result), Is.EqualTo("Recovered."));
        Assert.That(breaker.State, Is.EqualTo(CircuitState.Closed), "A successful trial call did not close the circuit.");
    }

    [Test]
    public async Task CircuitBreaker_IgnoresNonTransientErrors()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => throw new InvalidOperationException("Rejected payload."));
        var breaker = new CircuitBreakerMiddleware(failureThreshold: 2, openDuration: TimeSpan.FromMinutes(1));
        var session = AgentTestKit.CreateSession(chat, "cb-non-transient", [new MiddlewareFeature(breaker)]);

        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());
        }

        Assert.That(breaker.State, Is.EqualTo(CircuitState.Closed), "Non-transient errors opened the circuit.");
        Assert.That(chat.Calls, Is.EqualTo(4), "Every call should have reached the model.");
    }

    [Test]
    public async Task Fallback_ReturnsThePolicyReplyInsteadOfThrowing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => throw new HttpRequestException("simulated 503"));
        var session = AgentTestKit.CreateSession(
            chat,
            "fallback-1",
            [new FallbackFeature(new StaticFallbackPolicy("Fallback reply."))]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        Assert.That(AgentTestKit.AssistantText(result), Is.EqualTo("Fallback reply."));
        Assert.That(chat.Calls, Is.EqualTo(1));
    }
}
