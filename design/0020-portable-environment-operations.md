# RFC 0020 — Portable environment operations: one command and file API across sandbox providers

- **Status:** Proposed
- **Tracking issue:** [#105](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/105)
- **Target release:** 2.4.0, together with RFC 0019 (additive; no breaking change)
- **Scope:** `MyAgents.Core` contracts and local implementation, `MyAgents.Agents` built-in tools, `MyAgents.Testing`
  doubles and conformance scenarios
- **Depends on:** [RFC 0019, execution environment state](0019-execution-environment-state.md)
- **Related:** [RFC 0013, replay-safe turns](0013-replay-safe-turns.md),
  [RFC 0016, tool output budget](0016-tool-output-budget.md)

## 1. Problem

RFC 0019 makes the *binding* between a run and its environment durable, and deliberately hands tools only an opaque
provider handle. Every tool that acts on an environment then has to be written against one provider's SDK:

- **Tools are not portable.** A "run the tests" tool written for one sandbox provider cannot run in a container, on a
  local directory, or under another provider without being rewritten.
- **Tools are not testable without a live service.** There is no fake to substitute, which conflicts with the repo rule
  to test deterministically with `MyAgents.Testing` doubles (AGENTS.md, "Test deterministically").
- **Governance is inconsistent.** Approvals, egress scanning, and output limits apply per tool, so each provider-specific
  tool re-decides how dangerous "run a command" is.
- **Durable recovery cannot reach inside the environment.** After a crash, MAC knows a `run_command` call was `Started`
  (RFC 0013) but has no provider-neutral way to ask the environment whether that command is still running.

MAC already has a seed of the right abstraction, `IProcessRunner` in Core, but it is too narrow to carry this (§4).

## 2. Goals

1. A small, precisely specified, provider-neutral surface for the operations agents actually perform in an
   environment: run a command, start a long command as a job, and read, write, list, stat, and delete files.
2. **Capabilities, not lowest common denominator.** Each implementation declares what it supports; anything else is
   reachable through a typed escape hatch modelled on `Microsoft.Extensions.AI`'s `IChatClient.GetService`.
3. **Durable jobs.** A command started by a tool call is keyed by that call's operation ID, so a resumed turn can
   reattach to it instead of starting it again, where the provider supports reattachment.
4. **Declared isolation.** Every environment states its isolation level; MAC refuses to wire agent-facing command
   tools to an unisolated environment unless the application opts in explicitly.
5. Existing `IProcessRunner` consumers run inside an environment with no code change.
6. A fake environment and a framework-neutral conformance suite, so providers outside this repo can prove they meet
   the contract.

## 3. Non-goals

- **Interactive terminals (PTY), port forwarding, and network policy.** Real needs, but their semantics diverge most
  between providers. They stay behind the escape hatch until a follow-up RFC specifies them.
- **Shell semantics.** Commands are argv lists with no shell expansion, matching `IProcessRunner`'s existing contract
  (`IProcessRunner.cs:15`). A caller that wants a shell asks for one explicitly (`["sh", "-c", "…"]`).
- **Host path semantics.** Paths are environment paths (§5.4), not host paths; mapping is the implementation's job.
- **Exactly-once commands.** Reattachment narrows the duplicate window for long commands; it does not remove it (§6).
- **Concrete hosted-sandbox providers.** As in RFC 0019, they live in separate packages.

## 4. Verified platform constraints

Checked against `main` at `f97b863`.

1. **`IProcessRunner` is the existing exec seam, and it is narrow.** It has one method,
   `RunAsync(string fileName, IEnumerable<string> args, CancellationToken)` (`MyAgents.Core/Tools/IProcessRunner.cs:18`),
   returning `ProcessResult(int ExitCode, string Stdout, string Stderr)` (`MyAgents.Core/Tools/ProcessResult.cs:6`).
   There is no working directory, environment, stdin, timeout, output limit, or job concept. Adding members to this
   public interface would break existing implementers, so the new surface must be a new contract with an adapter back
   to `IProcessRunner`.
2. **`IProcessRunner` is resolved from DI and already has consumers.** `AddMyAgents` registers
   `TryAddSingleton<IProcessRunner, DefaultProcessRunner>()` (`MyAgents.Core/MyAgentsServiceExtensions.cs:44`). The
   Scrapai tools take it by constructor (`MyAgents.Agents/Scrapai/ScrapaiToolBase.cs:11`). An environment-backed
   `IProcessRunner` therefore reroutes them without code changes, but because it is a singleton it must resolve the
   environment per call, not per construction.
3. **The default runner buffers unbounded output.** `DefaultProcessRunner` reads stdout and stderr with
   `ReadToEndAsync` (`MyAgents.Core/Tools/DefaultProcessRunner.cs:51-52`) and holds both in memory. A command that
   prints gigabytes exhausts the worker. The new contract must cap output at the source.
4. **The default approval policy allows everything.** `AddMyAgents` registers `AllowAllToolApprovalPolicy`
   (`MyAgentsServiceExtensions.cs:45`). Built-in command tools registered with defaults would run with no approval.
   `RuleBasedToolApprovalPolicy` can match tool names and argument regexes (`RuleBasedToolApprovalPolicy.cs:28-62`),
   and `ToolApprovalRequest` carries `ToolName` and `ArgumentsJson` (`MyAgents.Core/Approvals/ToolApprovalRequest.cs:6-15`),
   so a command-aware policy is expressible today.
5. **Tool retries are off by default.** `ToolRetryPolicy.MaxAttempts` defaults to `1` because "the framework cannot
   know whether a tool is idempotent" (`MyAgents.Core/Tools/ToolRetryPolicy.cs:8-9`, `:21`). Command tools must keep that
   default.
6. **Tool arguments are egress-scanned before invocation.** `EgressChannel.ToolArguments` is scanned "before the tool
   is invoked" (`MyAgents.Core/Security/EgressChannel.cs:11-15`), so command lines and file contents passed as
   arguments are already covered. Command *output* is not an egress channel.
7. **Tool results can be bounded per turn.** `ChatClientRuntimeOptions.ToolOutputBudget` (`MyAgents.Runtime.Chat/ChatClientRuntimeOptions.cs:27`)
   defaults to `MaxResultCharacters = 4_000` when enabled (`ToolOutputBudget.cs:32`). It is opt-in, so the command
   runner's own byte cap (constraint 3) is still required.
8. **Tools are plain `ITool`s with string results.** `ITool.InvokeAsync(string jsonArguments, …)` returns a string
   (`MyAgents.Core/Tools/ITool.cs:32`); `IContentTool` adds multimodal parts (`IContentTool.cs:14-24`). Built-in
   environment tools need nothing beyond these.
9. **Each tool call has a stable operation ID.** `AgentToolContext.Current.OperationId` is `"{SessionId}:{CallId}"`,
   identical across re-execution after a crash (`MyAgents.Core/Tools/AgentToolContext.cs:28-31`; set at
   `MyAgents.Runtime.Chat/ChatClientRuntime.cs:976-982`). It is the natural job key.
10. **`MyAgents.Testing` has no test-framework dependency.** It references only `MyAgents.Core` and
    `Microsoft.Extensions.AI.Abstractions` (`MyAgents.Testing/MyAgents.Testing.csproj`). The existing backend
    conformance suites are abstract NUnit classes inside the test project
    (`community/tests/MyAgents.Community.Tests/Conformance/AgentRunBackendConformanceTests.cs:12-18`) and cannot be
    reused by a provider in another repository. A shipped conformance suite must be framework-neutral.

## 5. Design

### 5.1 Shape

RFC 0019's `IExecutionEnvironment` gains two members. Operations are **features** obtained from the environment, the
same pattern as `IChatClient.GetService`:

```csharp
public enum EnvironmentIsolation
{
    None = 0,            // runs as the host process's user on the host (local implementation)
    Process = 1,         // OS-level confinement of a host process
    Container = 2,       // shared-kernel container
    VirtualMachine = 3,  // own kernel per environment
}

public interface IExecutionEnvironment
{
    string ProviderId { get; }
    EnvironmentIsolation Isolation { get; }                      // new
    ValueTask<string> GetHandleAsync(CancellationToken ct = default);
    object? GetService(Type serviceType, object? serviceKey = null); // new: features and provider-native escape hatch
}

public static class ExecutionEnvironmentExtensions
{
    public static T? GetService<T>(this IExecutionEnvironment environment, object? key = null) where T : class;
    public static T GetRequiredService<T>(this IExecutionEnvironment environment, object? key = null) where T : class;
}
```

Standard features: `ICommandRunner` and `IEnvironmentFileSystem` (below). Provider-native objects (an SDK client,
a port forwarder) are returned for their own types; MAC never inspects them. Features remain lazy: obtaining one does
not acquire the environment, and the first operation does (RFC 0019 §5.4).

### 5.2 Commands

```csharp
[Flags]
public enum CommandCapabilities
{
    None = 0,
    StandardInput = 1,
    StreamingOutput = 2,   // ReadOutputAsync yields chunks as produced
    Jobs = 4,              // StartAsync
    ReattachJobs = 8,      // FindJobAsync finds a job started by an earlier process
}

public sealed record CommandSpec(IReadOnlyList<string> Argv)
{
    public string? WorkingDirectory { get; init; }                         // environment path, default workspace root
    public IReadOnlyDictionary<string, string>? Environment { get; init; } // overlays the environment's base variables
    public string? StandardInput { get; init; }
    public TimeSpan? Timeout { get; init; }
    public int MaxOutputBytes { get; init; } = 1_048_576;                  // per stream
    public string? JobKey { get; init; }                                   // defaults to AgentToolContext.Current?.OperationId
}

public enum CommandTermination { Exited, TimedOut, Killed, OutputLimitExceeded }

public sealed record CommandResult(
    CommandTermination Termination,
    int? ExitCode,                 // null unless Termination == Exited
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    TimeSpan Duration);

public interface ICommandRunner
{
    CommandCapabilities Capabilities { get; }
    ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default);
    ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default);  // Jobs
    ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default);  // ReattachJobs
}

public interface ICommandJob : IAsyncDisposable
{
    string JobKey { get; }
    IAsyncEnumerable<CommandOutputChunk> ReadOutputAsync(CancellationToken ct = default);
    ValueTask<CommandResult> WaitAsync(CancellationToken ct = default);
    ValueTask KillAsync(CancellationToken ct = default);
}
```

**Pinned semantics** (every implementation, enforced by conformance §8):

| Situation | Required behaviour |
| :--- | :--- |
| `Argv` empty or `Argv[0]` blank | `ArgumentException` before anything starts. |
| Arguments | Passed verbatim, no shell expansion, no splitting. |
| Executable not found | `CommandResult` with `Termination = Exited`, `ExitCode = 127`, reason in `Stderr`. Not an exception: the model can act on it. |
| `Timeout` elapses | Process tree killed; `Termination = TimedOut`, `ExitCode = null`; no exception. |
| Caller's token cancelled | Process tree killed; `OperationCanceledException` thrown. A cancelled turn is not a result. |
| Output exceeds `MaxOutputBytes` | Keeps the first bytes up to the cap, sets `*Truncated`; the command keeps running and its output is discarded. |
| Encoding | Output decoded as UTF-8 with replacement characters; never throws on invalid bytes. |
| `WorkingDirectory` outside the workspace | `EnvironmentPathException` (§5.4). |
| Unsupported capability called | `NotSupportedException` naming the capability. |
| `StartAsync` with a `JobKey` already running | Returns the running job. Starting twice with one key never runs twice. |
| Job retention | A finished job's result stays findable by `JobKey` for at least the environment's lifetime, so a resumed turn can collect it. |

`OutputLimitExceeded` is reserved for implementations that must stop a command that floods output faster than it can be
discarded. They kill the process and say so instead of truncating silently.

### 5.3 Files

```csharp
public sealed record EnvironmentFileInfo(string Path, EnvironmentFileKind Kind, long Length, DateTimeOffset? LastModified);
public enum EnvironmentFileKind { File, Directory, SymbolicLink }

public interface IEnvironmentFileSystem
{
    ValueTask<EnvironmentFileInfo?> StatAsync(string path, CancellationToken ct = default);
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(string path, long maxBytes, CancellationToken ct = default);
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default);
    ValueTask WriteAsync(string path, ReadOnlyMemory<byte> content, bool createDirectories = true, CancellationToken ct = default);
    ValueTask WriteAsync(string path, Stream content, bool createDirectories = true, CancellationToken ct = default);
    IAsyncEnumerable<EnvironmentFileInfo> ListAsync(string path, bool recursive = false, CancellationToken ct = default);
    ValueTask<bool> DeleteAsync(string path, bool recursive = false, CancellationToken ct = default);
}
```

Writes replace the whole file and are atomic from a reader's point of view (no reader observes a half-written file).
`ReadAsync` past `maxBytes` throws `EnvironmentFileTooLargeException`; callers that want a prefix use `OpenReadAsync`.

### 5.4 Paths

- Environment paths use `/`, are interpreted relative to the **workspace root**, and a leading `/` means the workspace
  root, not the host root.
- `..` that would leave the workspace, and any symbolic link whose target resolves outside it, are rejected with
  `EnvironmentPathException` by the implementation, not by tools. Implementations resolve links at operation time.
- Case sensitivity follows the environment and is reported by `StatAsync`; MAC does not normalise case.

The workspace root is the part of the environment that RFC 0019 captures. Confining file operations to it keeps what
tools change and what a checkpoint restores the same set of files.

### 5.5 Durable jobs (tying RFC 0013 and RFC 0019 together)

The built-in `run_command` tool (§5.7) starts every command as a job keyed by `AgentToolContext.Current.OperationId`
(constraint 9) when the runner supports `Jobs`, and otherwise calls `RunAsync`.

When a turn resumes and the RFC 0013 journal shows that call as `Started`, the tool is re-invoked with the same
operation ID. It then:

1. calls `FindJobAsync(operationId)` if the runner has `ReattachJobs`;
2. if a job is found, collects its result with `WaitAsync` (running or finished): **the command is not run again**;
3. otherwise runs the command again, which is the at-least-once case.

So a 20-minute build interrupted by a worker crash is collected, not repeated, on any provider that declares
`ReattachJobs`. The local implementation cannot reattach across a host-process crash (its child processes die with or
outlive the host unobserved), so it declares `Jobs` but not `ReattachJobs`.

The interaction with RFC 0019's restore matters: when resume restores the environment to an earlier capture, running
jobs from the abandoned timeline no longer exist, `FindJobAsync` returns null, and the command reruns against the
restored files. That is the correct outcome.

### 5.6 Isolation gate

`ExecutionEnvironmentOptions` (RFC 0019 §5.3) gains:

```csharp
env.MinimumIsolationForCommands = EnvironmentIsolation.Container;   // default
env.AllowUnisolatedCommands = false;                                // explicit opt-in for local development
```

When the built-in command tool or the `IProcessRunner` adapter is about to use an environment whose `Isolation` is
below the minimum, it fails with `EnvironmentIsolationException` before acquiring anything, unless
`AllowUnisolatedCommands` is set. The local implementation reports `None`, so using it for agent-issued commands is an
explicit decision in code, never a default.

### 5.7 Built-in tools (`MyAgents.Agents`)

| Tool | Feature | Default approval posture |
| :--- | :--- | :--- |
| `run_command` | `ICommandRunner` | require |
| `write_file` | `IEnvironmentFileSystem.WriteAsync` | require |
| `delete_file` | `IEnvironmentFileSystem.DeleteAsync` | require |
| `read_file` | `IEnvironmentFileSystem.ReadAsync` | allow |
| `list_files` | `IEnvironmentFileSystem.ListAsync` | allow |

`AddMyAgents` registers none of them. They are added by `AddEnvironmentTools(EnvironmentToolApproval approval)`, whose
parameter has no default, so the application states its posture in code. Choosing `UsePostures` installs the table
above as rules in a `RuleBasedToolApprovalPolicy`, composed with any existing policy so that the stricter decision wins.
This is needed because the default policy allows everything (constraint 4).

Every tool:

- uses `ExecutionEnvironmentContext.Current` and fails with a clear message when there is none;
- returns a compact JSON result (`termination`, `exitCode`, `stdout`, `stderr`, truncation flags) that stays within
  `ToolOutputBudget` when it is enabled;
- keeps `ToolRetryPolicy.MaxAttempts = 1` (constraint 5); retrying a command is the model's decision, not the runtime's.

### 5.8 `IProcessRunner` adapter

`EnvironmentProcessRunner : IProcessRunner` resolves `ExecutionEnvironmentContext.Current` **per call** (constraint 2)
and maps `RunAsync(fileName, args)` to `ICommandRunner.RunAsync(new CommandSpec([fileName, ..args]))`.
`ProcessResult.ExitCode` receives `ExitCode ?? -1`; truncation is appended to `Stderr` as a one-line notice because
`ProcessResult` has no field for it.

With no ambient environment, it throws instead of falling back to the host: the application registered it to keep
commands off the host. `UseEnvironmentProcessRunner(fallbackToHost: true)` opts into the fallback for mixed workloads.

### 5.9 Implementations shipped

| Implementation | Package | Isolation | Capabilities |
| :--- | :--- | :--- | :--- |
| `LocalExecutionEnvironmentProvider` (directory per binding, host processes; command and file features) | `MyAgents.Core` (see Q1) | `None` | `StandardInput`, `StreamingOutput`, `Jobs` |
| `FakeExecutionEnvironment` (scripted commands, in-memory file system, pending/crash jobs) | `MyAgents.Testing` | configurable | configurable, all |

`FakeExecutionEnvironment` scripts command outcomes by argv pattern, records every call, and can simulate a crash
between start and completion with a job left running for `FindJobAsync`, so RFC 0013 replay paths are testable
without processes.

## 6. Failure semantics

| Window | Runner with `ReattachJobs` | Runner without |
| :--- | :--- | :--- |
| Crash before the command starts | Runs once on resume. | Runs once on resume. |
| Crash while the command runs | Reattached; runs once. | Runs again (at-least-once). |
| Crash after it finished, before the journal recorded the result | Result collected from the retained job; runs once. | Runs again. |
| Resume restored an earlier environment capture (RFC 0019) | Job not found; runs again against restored files. | Runs again. |

File writes are naturally idempotent (whole-file replace). Deletes report `false` on a missing path rather than failing.
`run_command` is idempotent only where the command itself is, or where the runner reattaches; the documentation says
so in those words.

## 7. Security

- **Isolation is declared, gated, and visible.** §5.6, plus an `environment.isolation` tag on the `agent.tool` activity.
- **Approval posture is explicit.** §5.7. No built-in tool runs commands, writes, or deletes without an approval
  decision the application configured.
- **Argument scanning is unchanged.** Command lines and written content pass through `EgressChannel.ToolArguments`
  (constraint 6).
- **Output is bounded twice.** At the source by `MaxOutputBytes` (constraint 3), and per turn by `ToolOutputBudget`
  when enabled.
- **Workspace confinement covers file operations only.** It does not confine what a command does. That is what
  isolation is for, and why §5.6 exists.
- **Environment variables passed in `CommandSpec.Environment` are not logged** and never appear in tool results.

## 8. Tests (written first)

**Contract tests** against `FakeExecutionEnvironment` and `LocalExecutionEnvironment`:

| Test | Asserts |
| :--- | :--- |
| `Timeout_kills_the_tree_and_returns_TimedOut` | `Termination = TimedOut`, `ExitCode = null`, no exception, child gone |
| `Cancellation_kills_and_throws` | `OperationCanceledException`, child gone |
| `Output_over_the_cap_is_truncated_not_buffered` | 100 MB of output → result at cap, `StdoutTruncated`, bounded memory |
| `Missing_executable_returns_127` | no exception |
| `Arguments_are_not_shell_expanded` | `$HOME` and `*` arrive verbatim |
| `Starting_a_job_twice_with_one_key_runs_once` | one execution, same job |
| `Path_traversal_is_rejected` | `../x`, absolute host path, and an outward symlink → `EnvironmentPathException` |
| `Write_is_atomic_for_readers` | concurrent reader never sees partial content |

**Integration tests** with the chat runtime and RFC 0013 journal:

| Test | Asserts |
| :--- | :--- |
| `Started_run_command_reattaches_when_supported` | crash mid-command → resume → one execution, result delivered |
| `Started_run_command_reruns_when_reattach_unsupported` | two executions, same operation ID |
| `Restored_environment_does_not_reattach_to_abandoned_job` | with RFC 0019 restore → job not found → rerun |
| `Unisolated_environment_is_refused_by_default` | local environment + `run_command` → `EnvironmentIsolationException`, no process started |
| `Environment_tools_require_explicit_approval_posture` | `AddEnvironmentTools` posture rules → `run_command` suspends for approval under the default allow-all policy |
| `Process_runner_adapter_routes_scrapai_into_the_environment` | Scrapai tool's command observed by the fake, not the host |
| `Process_runner_adapter_without_environment_fails_closed` | throws; no host process |

**Conformance scenarios** ship in `MyAgents.Testing` as framework-neutral checks (each returns pass or a failure
message) so a provider in another repository can run them under any test framework (constraint 10). The Community
NUnit suite runs them against both shipped implementations.

## 9. Compatibility and release

- Additive: new types, two new members on RFC 0019's `IExecutionEnvironment` (unreleased, so no break), new tools that
  are registered only on request. `IProcessRunner` and `DefaultProcessRunner` are unchanged.
- Public API baselines for `MyAgents.Core`, `MyAgents.Agents` and `MyAgents.Testing` change and must be re-approved.
- Ships with RFC 0019, or after it, never before: the job-reattach and isolation gate need the environment binding.

## 10. Open questions

- **Q1. Where does `LocalExecutionEnvironment` live?** Core already contains `DefaultProcessRunner`, and the local
  environment uses only the BCL, so Core is consistent with precedent. A separate `MyAgents.Environments.Local` package
  would keep Core to contracts plus in-memory defaults. This also answers RFC 0019 Q1 for the local-directory provider.
- **Q2. Default minimum isolation.** `Container` is proposed. `Process` would admit OS-confined host processes;
  `VirtualMachine` would exclude containers entirely.
- **Q3. Should `read_file` default to allow?** Reading can expose secrets placed in the workspace. Its result passes
  through the turn output path but not through an egress channel (constraint 6). Adding a `ToolResult` egress channel
  is a separate decision.
- **Q4. Next features.** Port forwarding and PTY are the most requested beyond this set; each needs its own pinned
  semantics before it joins the standard features.

## 11. Implementation notes (2.4.0)

- **Q1 resolved:** the local implementation ships as `LocalExecutionEnvironmentProvider` in `MyAgents.Core`, exposing
  `ICommandRunner` and `IEnvironmentFileSystem` through `IExecutionEnvironment.GetService` without a separate package.
- **Q2 resolved:** `MinimumIsolationForCommands` defaults to `Container`; `AllowUnisolatedCommands` is the explicit
  opt-in, and the gate runs before the environment is acquired.
- **Q3 resolved:** `AddEnvironmentTools` has no default posture. `UsePostures` installs the table in §5.7 as a
  `RuleBasedToolApprovalPolicy` composed strictest-wins with the existing `IToolApprovalPolicy`; `read_file` and
  `list_files` are allowed only under that explicitly selected posture.
- **Q4 deferred:** port forwarding and PTY remain out of scope.
- `EnvironmentOperationsConformance` in `MyAgents.Testing` ships framework-neutral file, path, missing-executable, and
  job-deduplication checks; the Community NUnit suite runs them against `LocalExecutionEnvironmentProvider` and
  `FakeExecutionEnvironment`.
