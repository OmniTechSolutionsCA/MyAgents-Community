using System.Text;
using MyAgents.Core.Environments;

namespace MyAgents.Testing;

/// <summary>Outcome of one framework-neutral environment conformance scenario.</summary>
public sealed record EnvironmentConformanceResult(string Scenario, bool Passed, string? FailureMessage = null);

/// <summary>
/// Framework-neutral RFC 0020 conformance scenarios that any execution environment provider can run under its test
/// framework of choice.
/// </summary>
public static class EnvironmentOperationsConformance
{
    /// <summary>Runs every scenario against fresh environments created by <paramref name="createEnvironment"/>.</summary>
    public static async ValueTask<IReadOnlyList<EnvironmentConformanceResult>> RunAsync(
        Func<CancellationToken, ValueTask<IExecutionEnvironment>> createEnvironment,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(createEnvironment);
        var results = new List<EnvironmentConformanceResult>
        {
            await CheckAsync("Write_read_stat_list_delete_roundtrip", createEnvironment, ReadWriteRoundtripAsync, ct).ConfigureAwait(false),
            await CheckAsync("Read_past_cap_throws_EnvironmentFileTooLargeException", createEnvironment, ReadPastCapAsync, ct).ConfigureAwait(false),
            await CheckAsync("Path_traversal_is_rejected", createEnvironment, PathTraversalAsync, ct).ConfigureAwait(false),
            await CheckAsync("Missing_executable_returns_127", createEnvironment, MissingExecutableAsync, ct).ConfigureAwait(false),
            await CheckAsync("Starting_a_job_twice_with_one_key_returns_same_job", createEnvironment, JobDeduplicationAsync, ct).ConfigureAwait(false),
            await CheckAsync("Empty_argv_is_rejected", createEnvironment, EmptyArgvAsync, ct).ConfigureAwait(false),
        };
        return results;
    }

    private static async ValueTask<EnvironmentConformanceResult> CheckAsync(
        string name,
        Func<CancellationToken, ValueTask<IExecutionEnvironment>> createEnvironment,
        Func<IExecutionEnvironment, CancellationToken, ValueTask> check,
        CancellationToken ct)
    {
        var environment = await createEnvironment(ct).ConfigureAwait(false);
        try
        {
            await check(environment, ct).ConfigureAwait(false);
            return new EnvironmentConformanceResult(name, true);
        }
        catch (Exception exception)
        {
            return new EnvironmentConformanceResult(name, false, exception.Message);
        }
        finally
        {
            if (environment is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (environment is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static async ValueTask ReadWriteRoundtripAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        var bytes = Encoding.UTF8.GetBytes("hello conformance");
        await fileSystem.WriteAsync("/hello.txt", bytes, createDirectories: true, ct).ConfigureAwait(false);
        var stat = await fileSystem.StatAsync("/hello.txt", ct).ConfigureAwait(false);
        if (stat is null || stat.Kind != EnvironmentFileKind.File || stat.Length != bytes.Length)
            throw new InvalidOperationException("Stat did not report the written file.");
        var read = await fileSystem.ReadAsync("/hello.txt", 1024, ct).ConfigureAwait(false);
        if (!read.Span.SequenceEqual(bytes))
            throw new InvalidOperationException("Read did not return the written content.");
        await using (var stream = await fileSystem.OpenReadAsync("/hello.txt", ct).ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            if (!buffer.ToArray().AsSpan().SequenceEqual(bytes))
                throw new InvalidOperationException("Streaming read did not return the written content.");
        }

        var listed = new List<EnvironmentFileInfo>();
        await foreach (var entry in fileSystem.ListAsync("/", recursive: true, ct).ConfigureAwait(false))
            listed.Add(entry);
        if (!listed.Any(entry => entry.Path == "/hello.txt"))
            throw new InvalidOperationException("List did not include the written file.");
        if (!await fileSystem.DeleteAsync("/hello.txt", recursive: false, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Delete returned false for an existing file.");
        if (await fileSystem.StatAsync("/hello.txt", ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Stat still returned an entry after delete.");
        if (await fileSystem.DeleteAsync("/hello.txt", recursive: false, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Delete returned true for a missing file.");
    }

    private static async ValueTask ReadPastCapAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        await fileSystem.WriteAsync("/big.txt", new byte[10], createDirectories: true, ct).ConfigureAwait(false);
        try
        {
            await fileSystem.ReadAsync("/big.txt", 5, ct).ConfigureAwait(false);
        }
        catch (EnvironmentFileTooLargeException)
        {
            return;
        }
        throw new InvalidOperationException("ReadAsync past maxBytes did not throw EnvironmentFileTooLargeException.");
    }

    private static async ValueTask PathTraversalAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        foreach (var path in new[] { "../escape.txt", "nested/../../escape.txt", "C:\\host\\escape.txt" })
        {
            try
            {
                await fileSystem.WriteAsync(path, new byte[] { 1 }, createDirectories: true, ct).ConfigureAwait(false);
            }
            catch (EnvironmentPathException)
            {
                continue;
            }
            throw new InvalidOperationException($"Path '{path}' was not rejected with EnvironmentPathException.");
        }
    }

    private static async ValueTask MissingExecutableAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var runner = environment.GetRequiredService<ICommandRunner>();
        var result = await runner.RunAsync(
            new CommandSpec(["myagents-conformance-missing-executable-xyz"]), ct).ConfigureAwait(false);
        if (result.ExitCode != 127 || result.Termination != CommandTermination.Exited)
            throw new InvalidOperationException(
                $"Missing executable returned termination '{result.Termination}' and exit code {result.ExitCode}.");
    }

    private static async ValueTask EmptyArgvAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var runner = environment.GetRequiredService<ICommandRunner>();
        try
        {
            await runner.RunAsync(new CommandSpec([]), ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            return;
        }
        throw new InvalidOperationException("Empty argv did not throw ArgumentException.");
    }

    private static async ValueTask JobDeduplicationAsync(IExecutionEnvironment environment, CancellationToken ct)
    {
        var runner = environment.GetRequiredService<ICommandRunner>();
        if (!runner.Capabilities.HasFlag(CommandCapabilities.Jobs))
            return;

        var spec = new CommandSpec(["myagents-conformance-missing-executable-xyz"]) { JobKey = "conformance-job" };
        var first = await runner.StartAsync(spec, ct).ConfigureAwait(false);
        var second = await runner.StartAsync(spec, ct).ConfigureAwait(false);
        if (first.JobKey != "conformance-job" || second.JobKey != first.JobKey)
            throw new InvalidOperationException("Starting twice with one key did not return the same job key.");
        var result = await first.WaitAsync(ct).ConfigureAwait(false);
        if (result.ExitCode != 127)
            throw new InvalidOperationException("Deduplicated job did not return the missing-executable result.");
        await first.DisposeAsync().ConfigureAwait(false);
    }
}
