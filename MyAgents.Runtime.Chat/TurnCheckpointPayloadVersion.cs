using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// The <see cref="AgentTurnCheckpoint.Version"/> values this build writes and reads (RFC 0013 §7, #103).
/// </summary>
/// <remarks>
/// A checkpoint written by newer packages may carry state this build does not define. <c>System.Text.Json</c> ignores
/// unknown members, so resuming such a checkpoint would drop that state without a trace — for example the tool journal,
/// which would let completed tool calls run again. A resume is therefore refused unless its payload version is one this
/// build understands.
/// </remarks>
internal static class TurnCheckpointPayloadVersion
{
    /// <summary>The 2.0.0 shape: no tool journal.</summary>
    public const int WithoutJournal = 1;

    /// <summary>The 2.1.0 shape: carries the tool-call journal.</summary>
    public const int WithJournal = 2;

    /// <summary>The 2.4.0 shape: carries the RFC 0019 environment checkpoint reference and boundary.</summary>
    public const int WithEnvironment = 3;

    /// <summary>The oldest payload version this build can resume.</summary>
    public const int MinimumReadable = WithoutJournal;

    /// <summary>The newest payload version this build can resume.</summary>
    public const int MaximumReadable = WithEnvironment;

    /// <summary>
    /// Throws when <paramref name="checkpoint"/> has a payload version this build cannot resume. Called before the turn
    /// does anything, so a refused resume never reaches the model or a tool.
    /// </summary>
    /// <exception cref="InvalidOperationException">The payload version is outside the readable range.</exception>
    public static void EnsureReadable(AgentTurnCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        var version = checkpoint.Version;
        if (version > MaximumReadable)
        {
            throw new InvalidOperationException(
                $"The turn checkpoint has payload version {version}, but this build reads payload versions " +
                $"{MinimumReadable} through {MaximumReadable}. It was written by newer MyAgents packages, and resuming " +
                "it here would silently drop the state those packages added. Resume it on a node that supports payload " +
                $"version {version}. Mixed-version clusters are not supported.");
        }

        if (version < MinimumReadable)
        {
            throw new InvalidOperationException(
                $"The turn checkpoint has payload version {version}, which is not a valid version. This build reads " +
                $"payload versions {MinimumReadable} through {MaximumReadable}. The checkpoint is corrupt or was not " +
                "written by MyAgents.");
        }
    }
}
