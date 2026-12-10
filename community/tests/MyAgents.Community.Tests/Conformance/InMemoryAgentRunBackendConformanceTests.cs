using MyAgents.Core.Execution;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>Runs the backend conformance suite against <see cref="InMemoryAgentRunBackend"/>.</summary>
[TestFixture]
public sealed class InMemoryAgentRunBackendConformanceTests : AgentRunBackendConformanceTests
{
    protected override ValueTask<IAgentRunBackend> CreateBackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null)
        => ValueTask.FromResult<IAgentRunBackend>(new InMemoryAgentRunBackend(clock, options));
}
