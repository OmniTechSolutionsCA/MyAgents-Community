using MyAgents.Core.Environments;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>Runs the execution environment store conformance suite against <see cref="InMemoryExecutionEnvironmentStore"/>.</summary>
[TestFixture]
public sealed class InMemoryExecutionEnvironmentStoreConformanceTests : ExecutionEnvironmentStoreConformanceTests
{
    protected override ValueTask<IExecutionEnvironmentStore> CreateStoreAsync()
        => ValueTask.FromResult<IExecutionEnvironmentStore>(new InMemoryExecutionEnvironmentStore());
}
