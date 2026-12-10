using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Performance;

/// <summary>
/// Allocation budgets for streaming, the hottest path in the framework: a chat turn hands every delta to the caller,
/// so a per-chunk copy of the history or the accumulated updates turns a long stream into quadratic allocations.
/// </summary>
/// <remarks>
/// Allocation is asserted rather than elapsed time: it is deterministic, it does not depend on the machine, and it is
/// the property that actually degrades — a per-chunk regression shows up as bytes, while a stopwatch shows noise. The
/// budgets are generous (several times the measured value) so a runtime or JIT change cannot fail them; the failures
/// they are meant to catch are order-of-magnitude, not percentages.
/// </remarks>
[NonParallelizable]
public sealed class StreamingAllocationBudgetTests
{
    private const int ChunkCount = 2_000;

    [Test]
    public async Task Streaming_a_long_response_allocates_per_chunk_not_per_history()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        // Warm the pipeline so one-off allocations (options, middleware, telemetry) are not in the measurement.
        await CollectStreamAsync(await CreateSessionAsync(NewStreamingClient(), provider));

        // Allocation is process-wide, and a neighbouring test can add to it, so the smallest of three identical runs
        // is used: interference only ever adds bytes. A fresh session per run keeps history growth out of the window.
        long best = long.MaxValue;
        var chunks = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var session = await CreateSessionAsync(NewStreamingClient(), provider);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            chunks = await CollectStreamAsync(session);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            if (allocated < best)
                best = allocated;
        }

        var messages = (double)best / chunks;
        TestContext.Out.WriteLine($"stream: {chunks} chunks, {best:N0} bytes (best of 3), {messages:F0} bytes/chunk");

        Assert.Multiple(() =>
        {
            Assert.That(chunks, Is.EqualTo(ChunkCount), "every delta reached the caller");
            Assert.That(
                messages,
                Is.LessThan(8_192),
                $"a chunk must not allocate a copy of the response (allocated {best:N0} bytes for {chunks} chunks)");
            Assert.That(
                best,
                Is.LessThan(ChunkCount * 8_192L),
                "total allocation must stay linear in the number of chunks");
        });
    }

    [Test]
    public async Task A_non_streaming_turn_allocates_a_bounded_amount()
    {
        var client = new ScriptedChatClient();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var session = await CreateSessionAsync(client, provider);

        client.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "hello")));
        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        long best = long.MaxValue;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            client.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "hello")));
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);
            best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        TestContext.Out.WriteLine($"turn: {best:N0} bytes (best of 5)");

        // A turn is a JSON round-trip, a few message copies and telemetry; a kilobyte-scale budget catches a
        // regression that starts serialising the whole session, while staying far above the measured value.
        Assert.That(best, Is.LessThan(256 * 1024), "a single turn must not allocate a session-sized payload");
    }

    private static ScriptedChatClient NewStreamingClient()
    {
        var client = new ScriptedChatClient();
        client.EnqueueStream(Enumerable
            .Range(0, ChunkCount)
            .Select(rawIndex => new ChatResponseUpdate(null, rawIndex == 0 ? "tok" : $"tok{rawIndex % 10}"))
            .ToList());
        return client;
    }

    private static async Task<int> CollectStreamAsync(IAgentSession session)
    {
        var chunks = 0;
        await foreach (var result in session.InvokeStreamingAsync([AgentMessage.FromText("user", "hi")]))
        {
            foreach (var message in result.Output)
            {
                Assert.That(message.Content, Is.Not.Empty);
                chunks++;
            }
        }

        return chunks;
    }

    private static async Task<IAgentSession> CreateSessionAsync(IChatClient client, IServiceProvider provider)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        return await new DefaultAgentSessionFactory(runtime, provider).CreateSessionAsync(
            "allocation-session",
            new AgentDefinition("allocation-agent", []));
    }

    /// <summary>Replays scripted responses and streams without allocating per call.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<List<ChatResponseUpdate>> _streams = new();
        private readonly Queue<ChatResponse> _responses = new();

        public void EnqueueStream(List<ChatResponseUpdate> updates) => _streams.Enqueue(updates);

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_responses.Count > 0
                ? _responses.Dequeue()
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var updates = _streams.Count > 0 ? _streams.Dequeue() : [];
            foreach (var update in updates)
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
