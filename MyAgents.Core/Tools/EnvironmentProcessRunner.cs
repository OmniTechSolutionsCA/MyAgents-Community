using MyAgents.Core.Environments;

namespace MyAgents.Core.Tools;

/// <summary>
/// <see cref="IProcessRunner"/> adapter that routes commands into the ambient execution environment (RFC 0020 §5.8).
/// Without an ambient environment it fails closed unless host fallback was explicitly configured.
/// </summary>
public sealed class EnvironmentProcessRunner : IProcessRunner
{
    private readonly bool _fallbackToHost;
    private readonly IProcessRunner? _hostRunner;

    /// <summary>Creates the adapter; optionally falls back to the host process runner when no environment is ambient.</summary>
    public EnvironmentProcessRunner(bool fallbackToHost = false, IProcessRunner? hostRunner = null)
    {
        _fallbackToHost = fallbackToHost;
        _hostRunner = hostRunner ?? (fallbackToHost ? new DefaultProcessRunner() : null);
    }

    /// <inheritdoc />
    public async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> args,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(args);

        var environment = ExecutionEnvironmentContext.Current;
        if (environment is null)
        {
            if (!_fallbackToHost || _hostRunner is null)
            {
                throw new InvalidOperationException(
                    "No ambient execution environment is available. Register an environment-bound agent or enable host fallback explicitly.");
            }

            return await _hostRunner.RunAsync(fileName, args, cancellationToken).ConfigureAwait(false);
        }

        var runner = environment.GetRequiredService<ICommandRunner>();
        var argv = new List<string> { fileName };
        argv.AddRange(args);
        var result = await runner.RunAsync(new CommandSpec(argv), cancellationToken).ConfigureAwait(false);

        var stderr = result.Stderr;
        if (result.StdoutTruncated || result.StderrTruncated)
        {
            const string notice = "Command output was truncated at the environment limit.";
            stderr = string.IsNullOrEmpty(stderr) ? notice : stderr + "\n" + notice;
        }

        return new ProcessResult(result.ExitCode ?? -1, result.Stdout, stderr);
    }
}
