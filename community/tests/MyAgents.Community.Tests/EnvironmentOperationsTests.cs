using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Agents.Scrapai;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class EnvironmentOperationsTests
{
    private static AgentRunLease Lease(string runId) => new(
        runId,
        new AgentRunRequest("env-ops", "{}"),
        "worker-1",
        $"lease-{runId}",
        1,
        1,
        0,
        DateTimeOffset.UtcNow.AddMinutes(5));

    private static CommandResult Result(
        int exitCode = 0,
        string stdout = "",
        string stderr = "",
        CommandTermination termination = CommandTermination.Exited,
        bool stdoutTruncated = false,
        bool stderrTruncated = false)
        => new(termination, exitCode, stdout, stderr, stdoutTruncated, stderrTruncated, TimeSpan.Zero);

    private static CommandSpec Echo(string text)
        => OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "echo", text])
            : new CommandSpec(["/bin/echo", text]);

    private static CommandSpec LongRunning()
        => OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "ping", "-n", "30", "127.0.0.1"])
            : new CommandSpec(["/bin/sh", "-c", "sleep 30"]);

    private static CommandSpec LargeOutput(int maxOutputBytes = 1024)
        => OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "for /L %i in (1,1,5000) do @echo 0123456789"]) { MaxOutputBytes = maxOutputBytes }
            : new CommandSpec(["/bin/sh", "-c", "i=0; while [ $i -lt 5000 ]; do echo 0123456789; i=$((i+1)); done"]) { MaxOutputBytes = maxOutputBytes };

    private sealed class LocalFixture(Action<ExecutionEnvironmentOptions>? configure = null, bool allowUnisolated = true) : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"myagents-rfc20-{Guid.NewGuid():N}");
        public LocalExecutionEnvironmentProvider Provider { get; private set; } = null!;
        public InMemoryExecutionEnvironmentStore Store { get; } = new();
        public ExecutionEnvironmentCoordinator Coordinator { get; private set; } = null!;
        public IExecutionEnvironment Environment { get; private set; } = null!;

        public LocalFixture Initialize()
        {
            Provider = new LocalExecutionEnvironmentProvider(Root);
            var options = new ExecutionEnvironmentOptions
            {
                Spec = new EnvironmentSpec(Provider.ProviderId, "test"),
                AllowUnisolatedCommands = allowUnisolated,
            };
            configure?.Invoke(options);
            Coordinator = new ExecutionEnvironmentCoordinator(
                Store,
                new[] { Provider },
                Microsoft.Extensions.Options.Options.Create(options));
            Environment = Coordinator.CreateEnvironment(Lease($"local-{Guid.NewGuid():N}"));
            return this;
        }

        public void Dispose()
        {
            (Environment as IDisposable)?.Dispose();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static LocalFixture Local(Action<ExecutionEnvironmentOptions>? configure = null, bool allowUnisolated = true)
        => new LocalFixture(configure, allowUnisolated).Initialize();

    // ---- Contract tests: local command runner ----

    [Test]
    public async Task Timeout_kills_the_tree_and_returns_TimedOut()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();
        var spec = LongRunning() with { Timeout = TimeSpan.FromMilliseconds(300) };

        var stopwatch = Stopwatch.StartNew();
        var result = await runner.RunAsync(spec);

        Assert.Multiple(() =>
        {
            Assert.That(result.Termination, Is.EqualTo(CommandTermination.TimedOut));
            Assert.That(result.ExitCode, Is.Null);
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
        });
    }

    [Test]
    public async Task Cancellation_kills_and_throws()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var exception = Assert.CatchAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(LongRunning(), cts.Token));
        Assert.That(exception, Is.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Output_over_the_cap_is_truncated_not_buffered()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        var result = await runner.RunAsync(LargeOutput(1024));

        Assert.Multiple(() =>
        {
            Assert.That(result.Termination, Is.EqualTo(CommandTermination.Exited));
            Assert.That(result.StdoutTruncated, Is.True);
            Assert.That(Encoding.UTF8.GetByteCount(result.Stdout), Is.LessThanOrEqualTo(1024));
        });
    }

    [Test]
    public async Task Missing_executable_returns_127()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        var result = await runner.RunAsync(new CommandSpec(["myagents-missing-executable-xyz"]));

        Assert.Multiple(() =>
        {
            Assert.That(result.Termination, Is.EqualTo(CommandTermination.Exited));
            Assert.That(result.ExitCode, Is.EqualTo(127));
        });
    }

    [Test]
    public async Task Arguments_are_not_shell_expanded()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        var result = await runner.RunAsync(OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "echo", "$HOME", "*"])
            : new CommandSpec(["/bin/echo", "$HOME", "*"]));

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(result.Stdout, Does.Contain("$HOME"));
            Assert.That(result.Stdout, Does.Contain("*"));
        });
    }

    [Test]
    public async Task Starting_a_job_twice_with_one_key_runs_once()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("echo", Result(stdout: "hello"));
        var spec = new CommandSpec(["echo", "hello"]) { JobKey = "job-1" };

        var first = await fake.StartAsync(spec);
        var second = await fake.StartAsync(spec);
        var result = await first.WaitAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(result.Stdout, Is.EqualTo("hello"));
            Assert.That(fake.Invocations, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Local_jobs_are_deduplicated_and_find_requires_reattach_capability()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();
        var spec = Echo("job") with { JobKey = "local-job-1" };

        var first = await runner.StartAsync(spec);
        var second = await runner.StartAsync(spec);
        var result = await first.WaitAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(runner.Capabilities.HasFlag(CommandCapabilities.ReattachJobs), Is.False);
        });
        var exception = Assert.CatchAsync<NotSupportedException>(async () => await runner.FindJobAsync("local-job-1"));
        Assert.That(exception!.Message, Does.Contain("ReattachJobs"));
    }

    [Test]
    public async Task Path_traversal_is_rejected()
    {
        using var fixture = Local();
        var fileSystem = fixture.Environment.GetRequiredService<IEnvironmentFileSystem>();

        foreach (var path in new[] { "../x", "a/../../x", "C:\\host\\x" })
        {
            var exception = Assert.CatchAsync<EnvironmentPathException>(async () =>
                await fileSystem.WriteAsync(path, new byte[] { 1 }));
            Assert.That(exception, Is.InstanceOf<EnvironmentPathException>());
        }
    }

    [Test]
    public async Task Outward_symbolic_link_is_rejected()
    {
        using var fixture = Local();
        var fileSystem = fixture.Environment.GetRequiredService<IEnvironmentFileSystem>();
        var handle = await fixture.Environment.GetHandleAsync();
        var workspace = fixture.Provider.ResolveWorkspace(handle);
        var outside = Path.Combine(fixture.Root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(workspace, "escape");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows() || !TryCreateJunction(link, outside))
            {
                Assert.Ignore($"Symbolic links are not available in this test environment: {exception.Message}");
                return;
            }
        }

        try
        {
            Assert.CatchAsync<EnvironmentPathException>(async () =>
                await fileSystem.WriteAsync("/escape/out.txt", new byte[] { 1 }));
        }
        finally
        {
            try
            {
                Directory.Delete(link, recursive: false);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            process.StartInfo.ArgumentList.Add("/c");
            process.StartInfo.ArgumentList.Add("mklink");
            process.StartInfo.ArgumentList.Add("/J");
            process.StartInfo.ArgumentList.Add(link);
            process.StartInfo.ArgumentList.Add(target);
            process.Start();
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch
        {
            return false;
        }
    }

    [Test]
    public async Task Write_is_atomic_for_readers()
    {
        using var fixture = Local();
        var fileSystem = fixture.Environment.GetRequiredService<IEnvironmentFileSystem>();
        var contentA = Encoding.UTF8.GetBytes(new string('A', 65_536));
        var contentB = Encoding.UTF8.GetBytes(new string('B', 65_536));
        await fileSystem.WriteAsync("/atomic.txt", contentA);

        var reader = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                var snapshot = await fileSystem.ReadAsync("/atomic.txt", contentA.Length * 2);
                var bytes = snapshot.ToArray();
                if (!bytes.AsSpan().SequenceEqual(contentA) && !bytes.AsSpan().SequenceEqual(contentB))
                    throw new InvalidOperationException("A concurrent reader observed a partial file.");
            }
        });
        for (var i = 0; i < 20; i++)
            await fileSystem.WriteAsync("/atomic.txt", i % 2 == 0 ? contentB : contentA);
        await reader;
    }

    [Test]
    public async Task Unisolated_environment_is_refused_by_default()
    {
        using var fixture = Local(allowUnisolated: false);
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        var exception = Assert.CatchAsync<EnvironmentIsolationException>(async () =>
            await runner.RunAsync(Echo("refused")));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Actual, Is.EqualTo(EnvironmentIsolation.None));
            Assert.That(exception.Minimum, Is.EqualTo(EnvironmentIsolation.Container));
            Assert.That(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "workspaces")).Any(), Is.False,
                "the isolation gate must refuse before acquiring the environment");
        });
    }

    [Test]
    public async Task Isolation_gate_allows_explicit_opt_in()
    {
        using var fixture = Local(allowUnisolated: true);
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        var result = await runner.RunAsync(Echo("allowed"));

        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    // ---- Built-in tools and job semantics ----

    [Test]
    public async Task Builtin_environment_tools_roundtrip_files_and_commands()
    {
        using var fixture = Local();
        using var scope = ExecutionEnvironmentContext.Push(fixture.Environment);

        var write = await new WriteFileTool().InvokeAsync("{\"path\":\"/docs/a.txt\",\"content\":\"hello\"}");
        var read = await new ReadFileTool().InvokeAsync("{\"path\":\"/docs/a.txt\"}");
        var list = await new ListFilesTool().InvokeAsync("{\"path\":\"/\",\"recursive\":true}");
        var command = await new RunCommandTool().InvokeAsync(
            OperatingSystem.IsWindows()
                ? "{\"argv\":[\"cmd.exe\",\"/c\",\"echo\",\"hi\"]}"
                : "{\"argv\":[\"/bin/echo\",\"hi\"]}");
        var deleted = await new DeleteFileTool().InvokeAsync("{\"path\":\"/docs/a.txt\"}");

        using var readJson = JsonDocument.Parse(read);
        using var listJson = JsonDocument.Parse(list);
        using var commandJson = JsonDocument.Parse(command);
        using var deletedJson = JsonDocument.Parse(deleted);
        Assert.Multiple(() =>
        {
            Assert.That(write, Does.Contain("\"written\":true"));
            Assert.That(readJson.RootElement.GetProperty("content").GetString(), Is.EqualTo("hello"));
            Assert.That(listJson.RootElement.GetProperty("entries").GetArrayLength(), Is.GreaterThanOrEqualTo(2));
            Assert.That(commandJson.RootElement.GetProperty("termination").GetString(), Is.EqualTo("Exited"));
            Assert.That(commandJson.RootElement.GetProperty("exitCode").GetInt32(), Is.EqualTo(0));
            Assert.That(commandJson.RootElement.GetProperty("stdout").GetString(), Does.Contain("hi"));
            Assert.That(deletedJson.RootElement.GetProperty("deleted").GetBoolean(), Is.True);
        });
    }

    [Test]
    public void Environment_tools_fail_with_clear_message_without_environment()
    {
        var exception = Assert.CatchAsync<InvalidOperationException>(async () =>
            await new RunCommandTool().InvokeAsync("{\"argv\":[\"echo\"]}"));
        Assert.That(exception!.Message, Does.Contain("execution environment"));
    }

    [Test]
    public async Task Started_run_command_reattaches_when_supported()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("build", Result(stdout: "built"), keepRunning: true);
        var existing = await fake.StartAsync(new CommandSpec(["build"]) { JobKey = "op-1" });
        Assert.That(fake.CompleteJob("op-1", Result(stdout: "reattached")), Is.True);
        await existing.WaitAsync();

        using var envScope = ExecutionEnvironmentContext.Push(fake);
        using var toolScope = AgentToolContext.Push(new AgentToolInvocation
        {
            RunId = "run-1",
            CallId = "call-1",
            ToolName = "run_command",
            OperationId = "op-1",
        });
        var output = await new RunCommandTool().InvokeAsync("{\"argv\":[\"build\"]}");

        using var json = JsonDocument.Parse(output);
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("stdout").GetString(), Is.EqualTo("reattached"));
            Assert.That(fake.Invocations, Has.Count.EqualTo(1), "reattachment must not run the command again");
        });
    }

    [Test]
    public async Task Started_run_command_reruns_when_reattach_unsupported()
    {
        var fake = new FakeExecutionEnvironment(
            capabilities: CommandCapabilities.StandardInput | CommandCapabilities.StreamingOutput | CommandCapabilities.Jobs);
        fake.ScriptCommand("build", Result(stdout: "fresh"));
        var first = await fake.StartAsync(new CommandSpec(["build"]) { JobKey = "op-2" });
        await first.WaitAsync();
        fake.ClearJobs();

        using var envScope = ExecutionEnvironmentContext.Push(fake);
        using var toolScope = AgentToolContext.Push(new AgentToolInvocation
        {
            RunId = "run-2",
            CallId = "call-2",
            ToolName = "run_command",
            OperationId = "op-2",
        });
        var output = await new RunCommandTool().InvokeAsync("{\"argv\":[\"build\"]}");

        using var json = JsonDocument.Parse(output);
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("stdout").GetString(), Is.EqualTo("fresh"));
            Assert.That(fake.Invocations, Has.Count.EqualTo(2));
            Assert.That(fake.Invocations.Select(invocation => invocation.JobKey), Is.EqualTo(new[] { "op-2", "op-2" }));
        });
    }

    [Test]
    public async Task Restored_environment_does_not_reattach_to_abandoned_job()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("build", Result(stdout: "old"), keepRunning: true);
        var abandoned = await fake.StartAsync(new CommandSpec(["build"]) { JobKey = "op-3" });
        fake.ClearJobs();
        fake.ScriptCommand("build", Result(stdout: "restored"));

        using var envScope = ExecutionEnvironmentContext.Push(fake);
        using var toolScope = AgentToolContext.Push(new AgentToolInvocation
        {
            RunId = "run-3",
            CallId = "call-3",
            ToolName = "run_command",
            OperationId = "op-3",
        });
        var output = await new RunCommandTool().InvokeAsync("{\"argv\":[\"build\"]}");

        using var json = JsonDocument.Parse(output);
        var retainedJob = await fake.FindJobAsync("op-3");
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("stdout").GetString(), Is.EqualTo("restored"));
            Assert.That(fake.Invocations, Has.Count.EqualTo(2));
            Assert.That(retainedJob, Is.Not.Null);
        });
        await abandoned.DisposeAsync();
    }

    // ---- Approval posture ----

    [TestCase("run_command", ToolApprovalStatus.Pending)]
    [TestCase("write_file", ToolApprovalStatus.Pending)]
    [TestCase("delete_file", ToolApprovalStatus.Pending)]
    [TestCase("read_file", ToolApprovalStatus.Approved)]
    [TestCase("list_files", ToolApprovalStatus.Approved)]
    [TestCase("some_other_tool", ToolApprovalStatus.Approved)]
    public async Task Environment_tools_require_explicit_approval_posture(string toolName, ToolApprovalStatus expected)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IToolApprovalPolicy>(new AllowAllToolApprovalPolicy());
        services.AddEnvironmentTools(EnvironmentToolApproval.UsePostures);
        await using var provider = services.BuildServiceProvider();
        var policy = provider.GetRequiredService<IToolApprovalPolicy>();

        var decision = await policy.DecideAsync(new ToolApprovalRequest(
            "a1", "s1", toolName, "{}", DateTimeOffset.UtcNow));

        Assert.That(decision.Status, Is.EqualTo(expected));
    }

    [Test]
    public async Task Environment_tools_register_feature_and_tools()
    {
        var services = new ServiceCollection();
        services.AddEnvironmentTools(EnvironmentToolApproval.RequireAll);
        await using var provider = services.BuildServiceProvider();

        var tools = provider.GetServices<ITool>().Select(static tool => tool.Name).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(tools, Does.Contain("run_command"));
            Assert.That(tools, Does.Contain("write_file"));
            Assert.That(tools, Does.Contain("delete_file"));
            Assert.That(tools, Does.Contain("read_file"));
            Assert.That(tools, Does.Contain("list_files"));
            Assert.That(provider.GetServices<IAgentFeature>().OfType<EnvironmentToolsFeature>().Count(), Is.EqualTo(1));
        });
    }

    // ---- Process runner adapter ----

    [Test]
    public async Task Process_runner_adapter_routes_scrapai_into_environment()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("scrapai", Result(stdout: "{\"spiders\":[]}"));
        using var envScope = ExecutionEnvironmentContext.Push(fake);
        var tool = new ScrapaiTool(new EnvironmentProcessRunner());

        var response = await tool.InvokeAsync("{\"Args\":[\"list\"]}");

        Assert.Multiple(() =>
        {
            Assert.That(response, Does.Contain("spiders"));
            Assert.That(fake.Invocations, Has.Count.EqualTo(1));
            Assert.That(fake.Invocations[0].Argv, Is.EqualTo(new[] { "scrapai", "list" }));
        });
    }

    [Test]
    public void Process_runner_adapter_without_environment_fails_closed()
    {
        Assert.CatchAsync<InvalidOperationException>(async () =>
            await new EnvironmentProcessRunner().RunAsync("echo", ["hi"]));
    }

    [Test]
    public async Task Process_runner_adapter_fallback_to_host_is_explicit()
    {
        var host = new StubProcessRunner();
        var runner = new EnvironmentProcessRunner(fallbackToHost: true, hostRunner: host);

        var result = await runner.RunAsync("echo", ["hi"]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Stdout, Is.EqualTo("host"));
            Assert.That(host.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task UseEnvironmentProcessRunner_registers_adapter()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProcessRunner>(new StubProcessRunner());
        services.UseEnvironmentProcessRunner(fallbackToHost: true);
        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IProcessRunner>();

        var result = await runner.RunAsync("echo", ["hi"]);

        Assert.That(result.Stdout, Is.EqualTo("host"));
    }

    // ---- Fake environment and conformance ----

    [Test]
    public async Task Fake_environment_scripts_commands_and_files()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("tool", Result(exitCode: 3, stdout: "out", stderr: "err", stdoutTruncated: true));
        var runner = fake.GetRequiredService<ICommandRunner>();
        var fileSystem = fake.GetRequiredService<IEnvironmentFileSystem>();

        var result = await runner.RunAsync(new CommandSpec(["tool", "a"]));
        await fileSystem.WriteAsync("/a/b.txt", Encoding.UTF8.GetBytes("text"));
        var read = await fileSystem.ReadAsync("/a/b.txt", 100);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(3));
            Assert.That(result.Stdout, Is.EqualTo("out"));
            Assert.That(result.StdoutTruncated, Is.True);
            Assert.That(Encoding.UTF8.GetString(read.Span), Is.EqualTo("text"));
        });
    }

    [Test]
    public async Task Conformance_scenarios_pass_for_fake_and_local()
    {
        var fakeResults = await EnvironmentOperationsConformance.RunAsync(
            _ => ValueTask.FromResult<IExecutionEnvironment>(new FakeExecutionEnvironment()));
        Assert.That(fakeResults.Where(static result => !result.Passed).Select(static result => $"{result.Scenario}: {result.FailureMessage}"),
            Is.Empty);

        var roots = new List<string>();
        try
        {
            var localResults = await EnvironmentOperationsConformance.RunAsync(_ =>
            {
                var fixture = Local();
                roots.Add(fixture.Root);
                return ValueTask.FromResult(fixture.Environment);
            });
            Assert.That(localResults.Where(static result => !result.Passed).Select(static result => $"{result.Scenario}: {result.FailureMessage}"),
                Is.Empty);
        }
        finally
        {
            foreach (var root in roots)
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        public int Calls { get; private set; }

        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> args, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ProcessResult(0, "host", string.Empty));
        }
    }
}
