namespace MyAgents.Agents;

internal sealed record StructuredOutputFailure(
    StructuredOutputFailureKind Kind,
    string Detail,
    bool DiscardFromHistory)
{
    public string WireName => Kind switch
    {
        StructuredOutputFailureKind.SchemaEnforcementFailed => "schema_enforcement_failed",
        StructuredOutputFailureKind.Truncated => "truncated",
        StructuredOutputFailureKind.Refusal => "refusal",
        StructuredOutputFailureKind.ProviderRejected => "provider_rejected",
        StructuredOutputFailureKind.ProviderStreamError => "provider_stream_error",
        StructuredOutputFailureKind.EmptyOutput => "empty_output",
        StructuredOutputFailureKind.JsonMismatch => "json_mismatch",
        _ => "none",
    };
}
