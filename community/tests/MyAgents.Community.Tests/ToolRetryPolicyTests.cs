using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolRetryPolicyTests
{
    [Test]
    public void ToolRetryPolicy_defaults_to_a_single_attempt()
    {
        var policy = new ToolRetryPolicy();

        Assert.Multiple(() =>
        {
            Assert.That(policy.MaxAttempts, Is.EqualTo(1));
            Assert.That(policy.Timeout, Is.Null);
            Assert.That(policy.InitialDelay, Is.EqualTo(TimeSpan.Zero));
            Assert.That(policy.BackoffMultiplier, Is.EqualTo(1.0));
            Assert.That(policy.MaxDelay, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(policy.JitterFactor, Is.Zero);
            Assert.That(policy.ShouldRetry, Is.Null);
        });
    }

    [Test]
    public void ToolRetryPolicy_Validate_rejects_out_of_range_values()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { MaxAttempts = 0 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { Timeout = TimeSpan.Zero }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { InitialDelay = TimeSpan.FromSeconds(-1) }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { BackoffMultiplier = 0.5 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { BackoffMultiplier = double.NaN }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { BackoffMultiplier = double.PositiveInfinity }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { BackoffMultiplier = double.NegativeInfinity }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { MaxDelay = TimeSpan.FromSeconds(-1) }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { JitterFactor = 1.5 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { JitterFactor = double.NaN }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { JitterFactor = double.PositiveInfinity }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolRetryPolicy { JitterFactor = double.NegativeInfinity }.Validate());
            Assert.DoesNotThrow(() => new ToolRetryPolicy { BackoffMultiplier = 1.0, JitterFactor = 0.0 }.Validate());
            Assert.DoesNotThrow(() => new ToolRetryPolicy { BackoffMultiplier = 2.0, JitterFactor = 1.0 }.Validate());
        });
    }

    [Test]
    public void ComputeDelay_stays_within_the_configured_maximum_after_positive_jitter()
    {
        var policy = new ToolRetryPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(20),
            BackoffMultiplier = 2.0,
            MaxDelay = TimeSpan.FromMilliseconds(25),
            JitterFactor = 1.0,
        };

        var lower = ToolRetryExecutor.ComputeDelay(policy, attempt: 2, () => 0.0);
        var highest = ToolRetryExecutor.ComputeDelay(policy, attempt: 2, () => 1.0);
        var representative = ToolRetryExecutor.ComputeDelay(policy, attempt: 2, () => 0.999999);

        Assert.Multiple(() =>
        {
            Assert.That(lower, Is.EqualTo(TimeSpan.Zero));
            Assert.That(highest, Is.LessThanOrEqualTo(policy.MaxDelay));
            Assert.That(representative, Is.LessThanOrEqualTo(policy.MaxDelay));
            Assert.That(representative, Is.EqualTo(TimeSpan.FromMilliseconds(25)));
        });
    }

    [Test]
    public void ComputeDelay_preserves_exponential_backoff_zero_delay_and_no_jitter_behavior()
    {
        var exponential = new ToolRetryPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(10),
            BackoffMultiplier = 2.0,
            MaxDelay = TimeSpan.FromSeconds(1),
        };
        var zeroDelay = new ToolRetryPolicy
        {
            InitialDelay = TimeSpan.Zero,
            BackoffMultiplier = 2.0,
            MaxDelay = TimeSpan.FromSeconds(1),
            JitterFactor = 1.0,
        };
        var saturated = new ToolRetryPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(10),
            BackoffMultiplier = double.MaxValue,
            MaxDelay = TimeSpan.FromMilliseconds(50),
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                ToolRetryExecutor.ComputeDelay(exponential, attempt: 3, () => 0.5),
                Is.EqualTo(TimeSpan.FromMilliseconds(40)));
            Assert.That(
                ToolRetryExecutor.ComputeDelay(zeroDelay, attempt: 2, () => 1.0),
                Is.EqualTo(TimeSpan.Zero));
            Assert.That(
                ToolRetryExecutor.ComputeDelay(saturated, attempt: 2, () => 0.5),
                Is.EqualTo(TimeSpan.FromMilliseconds(50)));
        });
    }

    [Test]
    public void DefaultShouldRetry_classifies_exceptions()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new OperationCanceledException()), Is.False);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new ToolFailureException("transient", retryable: true)), Is.True);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new ToolFailureException("permanent")), Is.False);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new InvalidOperationException("boom")), Is.True);
        });
    }

    [Test]
    public async Task ExecuteAsync_returns_the_first_successful_result_without_retrying()
    {
        var attempts = 0;

        var result = await ToolRetryExecutor.ExecuteAsync(
            "tool",
            new ToolRetryPolicy { MaxAttempts = 3 },
            _ =>
            {
                attempts++;
                return ValueTask.FromResult("ok");
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(attempts, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ExecuteAsync_retries_until_the_tool_succeeds()
    {
        var attempts = 0;

        var result = await ToolRetryExecutor.ExecuteAsync(
            "tool",
            new ToolRetryPolicy { MaxAttempts = 3 },
            _ =>
            {
                attempts++;
                return attempts < 3
                    ? throw new InvalidOperationException("transient")
                    : ValueTask.FromResult("ok");
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(attempts, Is.EqualTo(3));
        });
    }

    [Test]
    public void ExecuteAsync_throws_once_attempts_are_exhausted()
    {
        var attempts = 0;

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "tool",
                new ToolRetryPolicy { MaxAttempts = 2 },
                _ =>
                {
                    attempts++;
                    throw new InvalidOperationException("transient");
                },
                CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Is.EqualTo("transient"));
            Assert.That(attempts, Is.EqualTo(2));
        });
    }

    [Test]
    public void ExecuteAsync_does_not_retry_a_terminal_ToolFailureException()
    {
        var attempts = 0;

        Assert.ThrowsAsync<ToolFailureException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "tool",
                new ToolRetryPolicy { MaxAttempts = 3 },
                _ =>
                {
                    attempts++;
                    throw new ToolFailureException("permanent");
                },
                CancellationToken.None));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task ExecuteAsync_retries_a_retryable_ToolFailureException()
    {
        var attempts = 0;

        var result = await ToolRetryExecutor.ExecuteAsync(
            "tool",
            new ToolRetryPolicy { MaxAttempts = 2 },
            _ =>
            {
                attempts++;
                return attempts < 2
                    ? throw new ToolFailureException("transient", retryable: true)
                    : ValueTask.FromResult("ok");
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(attempts, Is.EqualTo(2));
        });
    }

    [Test]
    public void ExecuteAsync_never_retries_caller_cancellation()
    {
        var attempts = 0;
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "tool",
                new ToolRetryPolicy { MaxAttempts = 3 },
                _ =>
                {
                    attempts++;
                    throw new OperationCanceledException();
                },
                source.Token));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public void ExecuteAsync_does_not_classify_unrelated_cancellation_as_timeout()
    {
        var attempts = 0;

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "cancels-itself",
                new ToolRetryPolicy { MaxAttempts = 3, Timeout = TimeSpan.FromSeconds(30) },
                _ =>
                {
                    attempts++;
                    throw new OperationCanceledException();
                },
                CancellationToken.None));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public void ExecuteAsync_preserves_caller_cancellation_precedence_over_timeout()
    {
        var attempts = 0;
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "caller-cancelled",
                new ToolRetryPolicy { MaxAttempts = 3, Timeout = TimeSpan.FromSeconds(30) },
                ct =>
                {
                    attempts++;
                    ct.ThrowIfCancellationRequested();
                    return ValueTask.FromResult("never");
                },
                source.Token));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public void ExecuteAsync_throws_a_timeout_when_an_attempt_exceeds_the_timeout()
    {
        var error = Assert.ThrowsAsync<TimeoutException>(async () =>
            await ToolRetryExecutor.ExecuteAsync(
                "slow",
                new ToolRetryPolicy { Timeout = TimeSpan.FromMilliseconds(20) },
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return "never";
                },
                CancellationToken.None));

        Assert.That(error!.Message, Does.Contain("slow"));
    }

    [Test]
    public void ExecuteAsync_retries_a_timeout()
    {
        var attempts = 0;

        Assert.ThrowsAsync<TimeoutException>(async () =>
            await ToolRetryExecutor.ExecuteAsync(
                "slow",
                new ToolRetryPolicy { MaxAttempts = 2, Timeout = TimeSpan.FromMilliseconds(20) },
                async ct =>
                {
                    attempts++;
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return "never";
                },
                CancellationToken.None));

        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public void ExecuteAsync_honours_a_custom_ShouldRetry_predicate()
    {
        var attempts = 0;

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ToolRetryExecutor.ExecuteAsync<string>(
                "tool",
                new ToolRetryPolicy { MaxAttempts = 3, ShouldRetry = static ex => ex is ArgumentException },
                _ =>
                {
                    attempts++;
                    throw new InvalidOperationException("not retryable");
                },
                CancellationToken.None));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task ExecuteAsync_applies_exponential_backoff_between_attempts()
    {
        var stopwatch = Stopwatch.StartNew();

        await ToolRetryExecutor.ExecuteAsync(
            "tool",
            new ToolRetryPolicy
            {
                MaxAttempts = 3,
                InitialDelay = TimeSpan.FromMilliseconds(20),
                BackoffMultiplier = 2.0,
            },
            static _ => ValueTask.FromResult("ok"),
            CancellationToken.None);

        stopwatch.Stop();
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task ExecuteAsync_waits_between_failed_attempts()
    {
        var attempts = 0;
        var stopwatch = Stopwatch.StartNew();

        await ToolRetryExecutor.ExecuteAsync(
            "tool",
            new ToolRetryPolicy
            {
                MaxAttempts = 3,
                InitialDelay = TimeSpan.FromMilliseconds(20),
                BackoffMultiplier = 2.0,
            },
            _ =>
            {
                attempts++;
                return attempts < 3
                    ? throw new InvalidOperationException("transient")
                    : ValueTask.FromResult("ok");
            },
            CancellationToken.None);

        stopwatch.Stop();
        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50)));
        });
    }

    [Test]
    public void ToolPolicyRegistry_matches_tool_names_case_insensitively()
    {
        var registry = new ToolPolicyRegistry()
            .SetRetry("Search", new ToolRetryPolicy { MaxAttempts = 2 });

        Assert.Multiple(() =>
        {
            Assert.That(registry.TryGet("search", out var policy), Is.True);
            Assert.That(policy.Retry!.MaxAttempts, Is.EqualTo(2));
            Assert.That(policy.Error, Is.Null);
            Assert.That(registry.TryGet("missing", out _), Is.False);
        });
    }

    [Test]
    public void ToolPolicyRegistry_merges_error_and_retry_overrides()
    {
        var registry = new ToolPolicyRegistry()
            .SetError("search", new ToolErrorPolicy(ToolErrorMode.ReturnToModel))
            .SetRetry("search", new ToolRetryPolicy { MaxAttempts = 4 });

        Assert.That(registry.TryGet("search", out var policy), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(policy.Error!.Mode, Is.EqualTo(ToolErrorMode.ReturnToModel));
            Assert.That(policy.Retry!.MaxAttempts, Is.EqualTo(4));
        });
    }

    [Test]
    public void ToolPolicyRegistry_validates_retry_policies()
    {
        var registry = new ToolPolicyRegistry();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            registry.SetRetry("search", new ToolRetryPolicy { MaxAttempts = 0 }));
    }

    [Test]
    public async Task Runtime_applies_the_default_retry_policy()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "flaky"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions
            {
                DefaultToolRetryPolicy = new ToolRetryPolicy { MaxAttempts = 2 },
            },
            new FlakyTool(failuresBeforeSuccess: 1));

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call flaky")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(1));
            Assert.That(LastToolResult(client), Is.EqualTo("flaky result"));
        });
    }

    [Test]
    public async Task Runtime_applies_a_per_tool_retry_override()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "flaky"));
        client.EnqueueResponse(TextResponse("done"));
        var registry = new ToolPolicyRegistry()
            .SetRetry("flaky", new ToolRetryPolicy { MaxAttempts = 2 });
        using var provider = new ServiceCollection()
            .AddSingleton(registry)
            .BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions(),
            new FlakyTool(failuresBeforeSuccess: 1));

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call flaky")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(LastToolResult(client), Is.EqualTo("flaky result"));
        });
    }

    [Test]
    public async Task Runtime_does_not_retry_by_default()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "flaky"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions(),
            new FlakyTool(failuresBeforeSuccess: 1));

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call flaky")]));

        Assert.That(error!.Message, Is.EqualTo("transient tool failure"));
    }

    [Test]
    public async Task Middleware_applies_the_default_retry_policy()
    {
        var middleware = new FunctionCallingMiddleware(
            defaultToolRetryPolicy: new ToolRetryPolicy { MaxAttempts = 2 });
        var contexts = new List<AgentTurnContext>();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(new FlakyTool(failuresBeforeSuccess: 1)),
            (context, _) =>
            {
                contexts.Add(context);
                return ValueTask.FromResult(turn++ == 0
                    ? new AgentTurnResult(
                        [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "flaky", "arguments": {} }""")],
                        new AgentTurnTelemetry(TimeSpan.Zero))
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "done")],
                        new AgentTurnTelemetry(TimeSpan.Zero)));
            });

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(contexts[1].Messages.Last().Content, Is.EqualTo("flaky result"));
        });
    }

    [Test]
    public void Middleware_rejects_a_negative_error_budget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FunctionCallingMiddleware(maxConsecutiveToolErrors: -1));
    }

    private static AgentTurnContext CreateTurnContext(params ITool[] tools)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog(tools));
        return new AgentTurnContext(
            "retry-session",
            [AgentMessage.FromText("user", "call a tool")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        params ITool[] tools)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(options));
        return await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("retry-session", new AgentDefinition("agent", [new StaticToolsFeature(tools)]));
    }

    private static string? LastToolResult(QueuedChatClient client)
        => client.Requests[^1]
            .SelectMany(static m => m.Contents.OfType<FunctionResultContent>())
            .Last()
            .Result?.ToString();

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private sealed class StaticToolsFeature(ITool[] tools) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            foreach (var tool in tools)
                assembly.Tools.Add(tool);
        }
    }

    private sealed class FlakyTool(int failuresBeforeSuccess) : ITool
    {
        private int _remainingFailures = failuresBeforeSuccess;

        public string Name => "flaky";
        public string? Description => "Fails a fixed number of times before succeeding.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            if (_remainingFailures > 0)
            {
                _remainingFailures--;
                throw new InvalidOperationException("transient tool failure");
            }

            return ValueTask.FromResult("flaky result");
        }
    }

    private sealed class QueuedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            return Task.FromResult(_responses.Dequeue());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
