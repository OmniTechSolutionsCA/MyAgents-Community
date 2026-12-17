namespace MyAgents.Testing;

/// <summary>One call made to a <see cref="FakeExecutionEnvironmentProvider"/>, recorded whether or not it succeeded.</summary>
/// <param name="Operation">The operation called.</param>
/// <param name="Handle">The handle the call acted on, when it took one.</param>
/// <param name="ClientKey">The client key, for acquire and find.</param>
/// <param name="CheckpointId">The checkpoint acted on: the source of an acquire, a restore target, or a deletion.</param>
/// <param name="Label">The label passed to a capture.</param>
public sealed record FakeEnvironmentCall(
    FakeEnvironmentOperation Operation,
    string? Handle = null,
    string? ClientKey = null,
    string? CheckpointId = null,
    string? Label = null);
