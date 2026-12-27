namespace MyAgents.Core.Tools;

/// <summary>
/// Supplies a replaceable snapshot of tools that may change during a session, such as
/// tools discovered by MCP server hot reload. Runtimes resolve this service per turn so
/// added or removed tools are offered to the model without recreating the session.
/// </summary>
internal interface IDynamicToolSource
{
    /// <summary>
    /// Returns an immutable snapshot of the currently available dynamic tools.
    /// </summary>
    IReadOnlyList<ITool> Tools { get; }
}
