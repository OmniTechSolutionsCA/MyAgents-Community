namespace MyAgents.Agents;

internal enum StructuredOutputFailureKind
{
    None = 0,
    SchemaEnforcementFailed,
    Truncated,
    Refusal,
    ProviderRejected,
    ProviderStreamError,
    EmptyOutput,
    JsonMismatch,
}
