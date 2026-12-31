using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class EnvironmentOperationsEdgeTests
{
    private sealed class LocalFixture(Action<ExecutionEnvironmentOptions>? configure = null, bool allowUnisolated = true) : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"myagents-rfc20-edge-{Guid.NewGuid():N}");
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
            Environment = Coordinator.CreateEnvironment(Lease($"edge-local-{Guid.NewGuid():N}"));
            return this;
        }

        public void Dispose()
        {
            (Environment as IDisposable)?.Dispose();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static LocalFixture Local(bool allowUnisolated = true, Action<ExecutionEnvironmentOptions>? configure = null)
        => new LocalFixture(configure, allowUnisolated).Initialize();

    private static AgentRunLease Lease(string runId)
        => new(
            runId,
            new AgentRunRequest("env-edge", "{}"),
            "worker-1",
            $"lease-{runId}",
            1,
            1,
            0,
            DateTimeOffset.UtcNow.AddMinutes(5));

    private static CommandSpec Echo(string text)
        => OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "echo", text])
            : new CommandSpec(["/bin/echo", text]);

    private static string EchoToolArguments(string text)
        => OperatingSystem.IsWindows()
            ? $"{{\"argv\":[\"cmd.exe\",\"/c\",\"echo\",\"{text}\"]}}"
            : $"{{\"argv\":[\"/bin/echo\",\"{text}\"]}}";

    private static CommandResult Result(
        int exitCode = 0,
        string stdout = "",
        string stderr = "",
        CommandTermination termination = CommandTermination.Exited)
        => new(termination, exitCode, stdout, stderr, false, false, TimeSpan.Zero);

    // ------------------------------------------------------------------------------------------------------------
    // Local provider contract edges
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Local_runner_validates_arguments_and_working_directory_before_starting()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        Assert.CatchAsync<ArgumentException>(async () => await runner.RunAsync(new CommandSpec([])));
        Assert.CatchAsync<ArgumentException>(async () => await runner.RunAsync(new CommandSpec([" "])));
        Assert.CatchAsync<ArgumentOutOfRangeException>(async () =>
            await runner.RunAsync(Echo("x") with { MaxOutputBytes = -1 }));
        Assert.CatchAsync<ArgumentOutOfRangeException>(async () =>
            await runner.RunAsync(Echo("x") with { Timeout = TimeSpan.FromSeconds(-1) }));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(Echo("x"), cancelled.Token));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await runner.StartAsync(Echo("x"), cancelled.Token));
        Assert.That(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "workspaces")), Is.Empty,
            "argument validation must fail before acquiring the environment");

        Assert.CatchAsync<EnvironmentPathException>(async () =>
            await runner.RunAsync(Echo("x") with { WorkingDirectory = "../outside" }));
        Assert.CatchAsync<EnvironmentPathException>(async () =>
            await runner.RunAsync(Echo("x") with { WorkingDirectory = "C:\\host\\dir" }));
        Assert.CatchAsync<DirectoryNotFoundException>(async () =>
            await runner.RunAsync(Echo("x") with { WorkingDirectory = "/missing-directory" }));
    }

    [Test]
    public async Task Timeout_kills_child_processes_spawned_by_the_command()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();
        var handle = await fixture.Environment.GetHandleAsync();
        var workspace = fixture.Provider.ResolveWorkspace(handle);
        var pidFile = Path.Combine(workspace, "child.pid");
        var command = OperatingSystem.IsWindows()
            ? new CommandSpec([
                "pwsh", "-NoProfile", "-Command",
                $"                $p = Start-Process -PassThru -WindowStyle Hidden -FilePath 'pwsh' -ArgumentList '-NoProfile','-Command','Start-Sleep 30'; Set-Content -Path '{pidFile}' -Value $p.Id; Wait-Process -Id $p.Id",
            ]) { Timeout = TimeSpan.FromSeconds(5) }
            : new CommandSpec(["/bin/sh", "-c", $"sleep 30 & echo $! > '{pidFile}'; wait"]) { Timeout = TimeSpan.FromSeconds(5) };

        var result = await runner.RunAsync(command);
        if (OperatingSystem.IsWindows() && result.ExitCode == 127)
        {
            Assert.Ignore("pwsh is not available on PATH for the child-process kill check.");
            return;
        }

        Assert.That(result.Termination, Is.EqualTo(CommandTermination.TimedOut));
        Assert.That(File.Exists(pidFile), Is.True, "the child pid file should exist before the timeout kill");
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        Process? child = null;
        try
        {
            child = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
        }
        if (child is not null)
        {
            using (child)
                Assert.That(child.WaitForExit(5000), Is.True, "the timed-out command's child process must be killed");
        }
    }

    [Test]
    public async Task Local_command_supports_stdin_environment_overlay_and_working_directory()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();
        var fileSystem = fixture.Environment.GetRequiredService<IEnvironmentFileSystem>();
        await fileSystem.WriteAsync("/sub/seed.txt", Encoding.UTF8.GetBytes("seed"));

        var stdinSpec = OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "findstr", "/R", "."]) { StandardInput = "hello-stdin\n" }
            : new CommandSpec(["/bin/cat"]) { StandardInput = "hello-stdin\n" };
        var stdinResult = await runner.RunAsync(stdinSpec);
        Assert.That(stdinResult.Stdout, Does.Contain("hello-stdin"));

        var envSpec = OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "echo", "%MYAGENTS_TEST_VAR%"]) { Environment = new Dictionary<string, string> { ["MYAGENTS_TEST_VAR"] = "overlay-value" } }
            : new CommandSpec(["/bin/sh", "-c", "printf %s \"$MYAGENTS_TEST_VAR\""]) { Environment = new Dictionary<string, string> { ["MYAGENTS_TEST_VAR"] = "overlay-value" } };
        var envResult = await runner.RunAsync(envSpec);
        Assert.That(envResult.Stdout, Does.Contain("overlay-value"));

        var cwdSpec = OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "cd"]) { WorkingDirectory = "/sub" }
            : new CommandSpec(["/bin/pwd"]) { WorkingDirectory = "/sub" };
        var cwdResult = await runner.RunAsync(cwdSpec);
        Assert.That(cwdResult.Stdout.Trim().Replace('\\', '/'), Does.EndWith("/sub"));
    }

    [Test]
    public async Task Local_job_streams_output_and_kill_reports_killed()
    {
        using var fixture = Local();
        var runner = fixture.Environment.GetRequiredService<ICommandRunner>();

        await using (var completed = await runner.StartAsync(Echo("streamed") with { JobKey = "stream-job" }))
        {
            var chunks = new List<CommandOutputChunk>();
            await foreach (var chunk in completed.ReadOutputAsync())
                chunks.Add(chunk);
            var result = await completed.WaitAsync();
            Assert.Multiple(() =>
            {
                Assert.That(string.Concat(chunks.Select(chunk => chunk.Text)), Does.Contain("streamed"));
                Assert.That(chunks.Any(chunk => chunk.Channel == CommandOutputChannel.StandardOutput), Is.True);
                Assert.That(result.Termination, Is.EqualTo(CommandTermination.Exited));
                Assert.That(result.ExitCode, Is.EqualTo(0));
            });
        }

        var longRunning = OperatingSystem.IsWindows()
            ? new CommandSpec(["cmd.exe", "/c", "ping", "-n", "30", "127.0.0.1"]) { JobKey = "kill-job" }
            : new CommandSpec(["/bin/sh", "-c", "sleep 30"]) { JobKey = "kill-job" };
        await using var job = await runner.StartAsync(longRunning);
        await Task.Delay(150);
        await job.KillAsync();
        var killed = await job.WaitAsync();
        Assert.Multiple(() =>
        {
            Assert.That(killed.Termination, Is.EqualTo(CommandTermination.Killed));
            Assert.That(killed.ExitCode, Is.Null);
        });
    }

    [Test]
    public async Task Local_provider_seeds_template_finds_key_clears_suspend_marker_and_release_is_idempotent()
    {
        using var fixture = Local();
        var templateDir = Path.Combine(fixture.Root, "templates", "seeded");
        Directory.CreateDirectory(templateDir);
        await File.WriteAllTextAsync(Path.Combine(templateDir, "seed.txt"), "from-template");
        var spec = new EnvironmentSpec(fixture.Provider.ProviderId, "seeded");

        Assert.That(await fixture.Provider.FindAsync("seeded:env"), Is.Null);
        var handle = await fixture.Provider.AcquireAsync(spec, "seeded:env", from: null);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(handle, "seed.txt")), Is.EqualTo("from-template"));
        Assert.That(await fixture.Provider.FindAsync("seeded:env"), Is.EqualTo(handle));

        await fixture.Provider.SuspendAsync(handle);
        Assert.That(await fixture.Provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Suspended));
        var reacquired = await fixture.Provider.AcquireAsync(spec, "seeded:env", from: null);
        var probeAfterReacquire = await fixture.Provider.ProbeAsync(handle);
        Assert.Multiple(() =>
        {
            Assert.That(reacquired, Is.EqualTo(handle));
            Assert.That(probeAfterReacquire, Is.EqualTo(EnvironmentProbe.Running));
        });

        await fixture.Provider.ReleaseAsync(handle);
        await fixture.Provider.ReleaseAsync(handle);
        Assert.That(await fixture.Provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Gone));
    }

    [Test]
    public async Task Local_file_system_rejects_root_mutations_supports_streams_and_checkpoint_delete_idempotent()
    {
        using var fixture = Local();
        var fileSystem = fixture.Environment.GetRequiredService<IEnvironmentFileSystem>();
        var handle = await fixture.Environment.GetHandleAsync();

        Assert.CatchAsync<IOException>(async () => await fileSystem.WriteAsync("/", new byte[] { 1 }));
        Assert.CatchAsync<IOException>(async () => await fileSystem.DeleteAsync("/"));
        Assert.CatchAsync<IOException>(async () => await fileSystem.DeleteAsync("/", recursive: true));

        var bytes = Encoding.UTF8.GetBytes("stream-content");
        await fileSystem.WriteAsync("/stream.txt", new MemoryStream(bytes));
        var read = await fileSystem.ReadAsync("/stream.txt", 1024);
        Assert.That(read.ToArray(), Is.EqualTo(bytes));
        await fileSystem.WriteAsync("/dir/nested/file.txt", Encoding.UTF8.GetBytes("nested"), createDirectories: true);

        var topLevel = new List<string>();
        await foreach (var entry in fileSystem.ListAsync("/"))
            topLevel.Add(entry.Path);
        var recursive = new List<string>();
        await foreach (var entry in fileSystem.ListAsync("/", recursive: true))
            recursive.Add(entry.Path);
        Assert.Multiple(() =>
        {
            Assert.That(topLevel, Does.Contain("/stream.txt"));
            Assert.That(topLevel, Does.Contain("/dir"));
            Assert.That(topLevel, Does.Not.Contain("/dir/nested/file.txt"));
            Assert.That(recursive, Does.Contain("/dir/nested/file.txt"));
        });

        Assert.CatchAsync<IOException>(async () => await fileSystem.DeleteAsync("/dir", recursive: false));
        Assert.That(await fileSystem.DeleteAsync("/dir", recursive: true), Is.True);
        Assert.That(await fileSystem.DeleteAsync("/missing", recursive: false), Is.False);
        Assert.That(await fileSystem.StatAsync("/missing"), Is.Null);
        Assert.CatchAsync<FileNotFoundException>(async () => await fileSystem.OpenReadAsync("/missing"));

        var checkpoint = await fixture.Provider.CaptureAsync(handle, "edge-checkpoint");
        await fixture.Provider.DeleteCheckpointAsync(checkpoint);
        await fixture.Provider.DeleteCheckpointAsync(checkpoint);
        Assert.CatchAsync<EnvironmentCheckpointUnavailableException>(async () =>
            await fixture.Provider.RestoreAsync(handle, checkpoint));
    }

    [Test]
    public async Task Unisolated_environment_is_refused_by_tool_and_process_runner_before_acquire()
    {
        using var fixture = Local(allowUnisolated: false);
        using var scope = ExecutionEnvironmentContext.Push(fixture.Environment);

        Assert.CatchAsync<EnvironmentIsolationException>(async () =>
            await new RunCommandTool().InvokeAsync(EchoToolArguments("refused")));
        Assert.CatchAsync<EnvironmentIsolationException>(async () =>
            await new EnvironmentProcessRunner().RunAsync(
                OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/echo",
                OperatingSystem.IsWindows() ? ["/c", "echo", "refused"] : ["refused"]));

        Assert.That(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "workspaces")), Is.Empty);
    }

    [Test]
    public async Task Process_runner_adapter_executes_through_allowed_local_environment()
    {
        using var fixture = Local(allowUnisolated: true);
        using var scope = ExecutionEnvironmentContext.Push(fixture.Environment);
        var runner = new EnvironmentProcessRunner();

        var result = OperatingSystem.IsWindows()
            ? await runner.RunAsync("cmd.exe", ["/c", "echo", "adapter-local"])
            : await runner.RunAsync("/bin/echo", ["adapter-local"]);

        Assert.That(result.Stdout, Does.Contain("adapter-local"));

        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("trunc", new CommandResult(
            CommandTermination.Exited, 0, "prefix", string.Empty, true, false, TimeSpan.Zero));
        using var fakeScope = ExecutionEnvironmentContext.Push(fake);
        var truncated = await runner.RunAsync("trunc", []);
        Assert.Multiple(() =>
        {
            Assert.That(truncated.Stdout, Is.EqualTo("prefix"));
            Assert.That(truncated.Stderr, Does.Contain("truncated"));
            Assert.That(truncated.ExitCode, Is.EqualTo(0));
        });
    }

    // ------------------------------------------------------------------------------------------------------------
    // Fake job and tool edges
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Fake_pending_job_supports_wait_cancellation_completion_output_and_kill()
    {
        var fake = new FakeExecutionEnvironment();
        fake.ScriptCommand("slow", Result(stdout: "done"), keepRunning: true);
        var job = await fake.StartAsync(new CommandSpec(["slow"]) { JobKey = "pending-job" });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await job.WaitAsync(cts.Token));
        Assert.That(fake.CompleteJob("pending-job", Result(stdout: "out", stderr: "err")), Is.True);
        Assert.That(fake.CompleteJob("pending-job", Result(stdout: "again")), Is.True);
        var completed = await job.WaitAsync();
        var chunks = new List<CommandOutputChunk>();
        await foreach (var chunk in job.ReadOutputAsync())
            chunks.Add(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(completed.Stdout, Is.EqualTo("out"));
            Assert.That(chunks.Any(chunk => chunk.Channel == CommandOutputChannel.StandardOutput && chunk.Text == "out"), Is.True);
            Assert.That(chunks.Any(chunk => chunk.Channel == CommandOutputChannel.StandardError && chunk.Text == "err"), Is.True);
        });
        await job.DisposeAsync();

        fake.ScriptCommand("kill-me", Result(stdout: "never"), keepRunning: true);
        var killJob = await fake.StartAsync(new CommandSpec(["kill-me"]) { JobKey = "kill-fake" });
        await killJob.KillAsync();
        Assert.That((await killJob.WaitAsync()).Termination, Is.EqualTo(CommandTermination.Killed));

        var noJobs = new FakeExecutionEnvironment(capabilities: CommandCapabilities.StreamingOutput);
        Assert.CatchAsync<NotSupportedException>(async () =>
            await noJobs.StartAsync(new CommandSpec(["x"])));
        var noReattach = new FakeExecutionEnvironment(capabilities: CommandCapabilities.Jobs);
        Assert.CatchAsync<NotSupportedException>(async () => await noReattach.FindJobAsync("j"));
    }

    [Test]
    public async Task Builtin_tools_validate_arguments_and_handle_missing_files()
    {
        var fake = new FakeExecutionEnvironment();
        using var envScope = ExecutionEnvironmentContext.Push(fake);

        Assert.CatchAsync<ArgumentException>(async () => await new RunCommandTool().InvokeAsync("{invalid"));
        Assert.CatchAsync<ArgumentException>(async () => await new RunCommandTool().InvokeAsync("{}"));
        Assert.CatchAsync<ArgumentException>(async () => await new RunCommandTool().InvokeAsync("{\"argv\":[]}"));

        fake.ScriptCommand("ok", Result(stdout: "x"));
        await new WriteFileTool().InvokeAsync("{\"path\":\"/note.txt\",\"content\":\"aGVsbG8=\",\"encoding\":\"base64\"}");
        var read = await new ReadFileTool().InvokeAsync("{\"path\":\"/note.txt\"}");
        Assert.That(read, Does.Contain("hello"));
        Assert.CatchAsync<EnvironmentFileTooLargeException>(async () =>
            await new ReadFileTool().InvokeAsync("{\"path\":\"/note.txt\",\"maxBytes\":2}"));
        Assert.CatchAsync<DirectoryNotFoundException>(async () =>
            await new WriteFileTool().InvokeAsync("{\"path\":\"/missing/a.txt\",\"content\":\"x\",\"createDirectories\":false}"));

        var missingDelete = await new DeleteFileTool().InvokeAsync("{\"path\":\"/missing\"}");
        var missingList = await new ListFilesTool().InvokeAsync("{\"path\":\"/missing\"}");
        using var deleteJson = JsonDocument.Parse(missingDelete);
        using var listJson = JsonDocument.Parse(missingList);
        Assert.Multiple(() =>
        {
            Assert.That(deleteJson.RootElement.GetProperty("deleted").GetBoolean(), Is.False);
            Assert.That(listJson.RootElement.GetProperty("entries").GetArrayLength(), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Run_command_uses_RunAsync_when_runner_lacks_jobs_capability()
    {
        var stub = new NonJobEnvironment();
        using var scope = ExecutionEnvironmentContext.Push(stub);

        var output = await new RunCommandTool().InvokeAsync("{\"argv\":[\"echo\",\"hi\"]}");

        using var json = JsonDocument.Parse(output);
        Assert.Multiple(() =>
        {
            Assert.That(stub.RunCalls, Is.EqualTo(1));
            Assert.That(stub.StartCalls, Is.EqualTo(0));
            Assert.That(json.RootElement.GetProperty("exitCode").GetInt32(), Is.EqualTo(0));
            Assert.That(json.RootElement.GetProperty("stdout").GetString(), Is.EqualTo("out"));
            Assert.That(json.RootElement.GetProperty("stdoutTruncated").GetBoolean(), Is.True);
        });
    }

    // ------------------------------------------------------------------------------------------------------------
    // Approval posture, session integration, telemetry, output budget
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Approval_posture_composition_is_strictest_wins_and_has_no_default()
    {
        var requireAll = new ServiceCollection();
        requireAll.AddSingleton<IToolApprovalPolicy>(new RequireApprovalPolicy());
        requireAll.AddEnvironmentTools(EnvironmentToolApproval.AllowAll);
        await using (var provider = requireAll.BuildServiceProvider())
        {
            var policy = provider.GetRequiredService<IToolApprovalPolicy>();
            var decision = await policy.DecideAsync(new ToolApprovalRequest("a", "s", "read_file", "{}", DateTimeOffset.UtcNow));
            Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Pending),
                "AllowAll must not loosen an existing stricter policy");
        }

        var rejected = new ServiceCollection();
        rejected.AddSingleton<IToolApprovalPolicy>(new FixedDecisionPolicy(
            ToolApprovalDecision.Reject(decidedBy: "admin", reason: "blocked")));
        rejected.AddEnvironmentTools(EnvironmentToolApproval.UsePostures);
        await using (var provider = rejected.BuildServiceProvider())
        {
            var policy = provider.GetRequiredService<IToolApprovalPolicy>();
            var decision = await policy.DecideAsync(new ToolApprovalRequest("a", "s", "read_file", "{}", DateTimeOffset.UtcNow));
            Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Rejected),
                "an existing rejection must win over the posture's allow rule");
        }

        var all = new ServiceCollection();
        all.AddEnvironmentTools(EnvironmentToolApproval.AllowAll);
        await using (var provider = all.BuildServiceProvider())
        {
            var policy = provider.GetRequiredService<IToolApprovalPolicy>();
            var decision = await policy.DecideAsync(new ToolApprovalRequest("a", "s", "run_command", "{}", DateTimeOffset.UtcNow));
            Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
        }

        var requirePolicy = new ServiceCollection();
        requirePolicy.AddEnvironmentTools(EnvironmentToolApproval.RequireAll);
        await using (var provider = requirePolicy.BuildServiceProvider())
        {
            var policy = provider.GetRequiredService<IToolApprovalPolicy>();
            var decision = await policy.DecideAsync(new ToolApprovalRequest("a", "s", "list_files", "{}", DateTimeOffset.UtcNow));
            Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Pending));
        }
    }

    [Test]
    public async Task Chat_session_environment_tools_require_posture_approval_and_allow_read_file()
    {
        var fake = new FakeExecutionEnvironment();
        await fake.GetRequiredService<IEnvironmentFileSystem>().WriteAsync("/note.txt", Encoding.UTF8.GetBytes("hello"));

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-run", "run_command", new Dictionary<string, object?>
                {
                    ["argv"] = new[] { "echo", "hi" },
                })])));
        await using (var services = new ServiceCollection()
            .AddSingleton<IChatClient>(chatClient)
            .AddMyAgentsChatRuntime()
            .AddEnvironmentTools(EnvironmentToolApproval.UsePostures)
            .BuildServiceProvider())
        {
            var sessionFactory = services.GetRequiredService<IAgentSessionFactory>();
            await using var session = sessionFactory.CreateSession(
                "env-tools-approval",
                new AgentDefinition("env-tools-agent", [new EnvironmentToolsFeature()]));
            using var envScope = ExecutionEnvironmentContext.Push(fake);
            Assert.CatchAsync<ToolApprovalRequiredException>(async () =>
                await session.InvokeAsync([AgentMessage.FromText("user", "Run a command")]));
        }
        Assert.That(fake.Invocations, Is.Empty);

        string? readResult = null;
        var readClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-read", "read_file", new Dictionary<string, object?> { ["path"] = "/note.txt" })])),
            messages =>
            {
                readResult = messages
                    .SelectMany(static message => message.Contents.OfType<FunctionResultContent>())
                    .FirstOrDefault()?.Result?.ToString();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Read."));
            });
        await using (var services = new ServiceCollection()
            .AddSingleton<IChatClient>(readClient)
            .AddMyAgentsChatRuntime()
            .AddEnvironmentTools(EnvironmentToolApproval.UsePostures)
            .BuildServiceProvider())
        {
            var sessionFactory = services.GetRequiredService<IAgentSessionFactory>();
            await using var session = sessionFactory.CreateSession(
                "env-tools-read",
                new AgentDefinition("env-tools-agent", [new EnvironmentToolsFeature()]));
            using var envScope = ExecutionEnvironmentContext.Push(fake);
            await session.InvokeAsync([AgentMessage.FromText("user", "Read the note")]);
        }
        Assert.That(readResult, Does.Contain("hello"));
    }

    [Test]
    public async Task Agent_tool_activity_carries_environment_isolation_tag()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == MyAgentsTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-echo", "echo", new Dictionary<string, object?>())])),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        await using var provider = new ServiceCollection()
            .AddSingleton<IChatClient>(chatClient)
            .AddMyAgentsChatRuntime()
            .BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();
        var tools = new ToolsFeature().AddFunction(() => "ok", name: "echo", description: "Echo");
        await using var session = sessionFactory.CreateSession(
            "telemetry-env",
            new AgentDefinition("telemetry-agent", [tools]));
        using var scope = ExecutionEnvironmentContext.Push(new FakeExecutionEnvironment(isolation: EnvironmentIsolation.Container));

        await session.InvokeAsync([AgentMessage.FromText("user", "Call the tool")]);

        var toolActivity = activities.Single(activity => activity.DisplayName == "agent.tool");
        Assert.That(toolActivity.GetTagItem("environment.isolation"), Is.EqualTo("Container"));
    }

    [Test]
    public async Task Environment_tools_respect_ToolOutputBudget()
    {
        var fake = new FakeExecutionEnvironment();
        await fake.GetRequiredService<IEnvironmentFileSystem>().WriteAsync("/big.txt", Encoding.UTF8.GetBytes(new string('A', 2000)));
        string? reducedPayload = null;
        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-read", "read_file", new Dictionary<string, object?> { ["path"] = "/big.txt" })])),
            messages =>
            {
                reducedPayload = messages
                    .SelectMany(static message => message.Contents.OfType<FunctionResultContent>())
                    .FirstOrDefault()?.Result?.ToString();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."));
            });
        await using var provider = new ServiceCollection()
            .AddSingleton<IChatClient>(chatClient)
            .AddMyAgentsChatRuntime(options => options.ToolOutputBudget = new ToolOutputBudget { MaxResultCharacters = 100 })
            .AddEnvironmentTools(EnvironmentToolApproval.AllowAll)
            .BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();
        await using var session = sessionFactory.CreateSession(
            "budget-env",
            new AgentDefinition("budget-agent", [new EnvironmentToolsFeature()]));
        using var scope = ExecutionEnvironmentContext.Push(fake);

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "Read big file")]);

        Assert.Multiple(() =>
        {
            Assert.That(reducedPayload, Does.Contain("\"elided\":true"));
            Assert.That(reducedPayload, Does.Contain("originalChars"));
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.GreaterThan(0));
        });
    }

    private sealed class FixedDecisionPolicy(ToolApprovalDecision decision) : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(decision);
    }

    private sealed class NonJobEnvironment : IExecutionEnvironment
    {
        public int RunCalls { get; private set; }
        public int StartCalls { get; private set; }
        public string ProviderId => "stub";
        public EnvironmentIsolation Isolation => EnvironmentIsolation.Container;

        public ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult("stub-handle");

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ICommandRunner) ? new StubRunner(this) : null;

        private sealed class StubRunner(NonJobEnvironment owner) : ICommandRunner
        {
            public CommandCapabilities Capabilities => CommandCapabilities.None;

            public ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default)
            {
                owner.RunCalls++;
                return ValueTask.FromResult(new CommandResult(
                    CommandTermination.Exited, 0, "out", string.Empty, true, false, TimeSpan.Zero));
            }

            public ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default)
            {
                owner.StartCalls++;
                throw new NotSupportedException();
            }

            public ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default)
                => throw new NotSupportedException();
        }
    }

    private sealed class ScriptedChatClient(params Func<IEnumerable<ChatMessage>, ChatResponse>[] handlers) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_index >= handlers.Length)
                throw new InvalidOperationException($"Unexpected chat call #{_index + 1}.");
            return Task.FromResult(handlers[_index++](messages));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var message in response.Messages)
                yield return new ChatResponseUpdate(message.Role, message.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
