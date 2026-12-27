# Delegate Tools, Custom Tools & Built-in Capabilities

In addition to compile-time `[AgentTool]` source generation, MyAgents Community lets you register in-process C# delegates via `ToolsFeature` and `DelegateTool`, implement `ITool` directly, or attach built-in web search and process-execution tools.

## 1. Using `ToolsFeature` and `DelegateTool`

`ToolsFeature` (in `MyAgents.Agents`) and `DelegateTool.Create` (in `MyAgents.Core.Tools`) wrap any synchronous or asynchronous C# `Delegate`:

```csharp
using System.ComponentModel;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Tools;

// 1. Create a DelegateTool directly
var timeTool = DelegateTool.Create(
    method: () => DateTimeOffset.UtcNow.ToString("O"),
    name: "get_current_utc_time",
    description: "Returns the current UTC date and time in ISO 8601 format.");

// 2. Or register functions fluently on ToolsFeature
var toolsFeature = new ToolsFeature(timeTool)
    .AddFunction(
        ([Description("Subtotal in dollars")] decimal subtotal,
         [Description("Tax rate (e.g. 0.05 for 5%)")] decimal taxRate) =>
        {
            var tax = subtotal * taxRate;
            return new { Subtotal = subtotal, Tax = tax, Total = subtotal + tax };
        },
        name: "calculate_tax",
        description: "Calculates total price after tax.");

var definition = new AgentDefinition("billing-assistant", [toolsFeature]);
```

### Async Handlers & `CancellationToken` Injection

`DelegateTool` automatically binds `CancellationToken` parameters from the turn's cancellation token and awaits `Task<T>` or `ValueTask<T>` return values:

```csharp
var queryTool = DelegateTool.Create(
    method: async ([Description("Search keyword")] string query, CancellationToken ct) =>
    {
        var rows = await myRepository.SearchAsync(query, ct);
        return rows;
    },
    name: "query_customers",
    description: "Searches customer records asynchronously.");
```

Blank or whitespace arguments are treated as "no arguments" and the delegate's default values apply. Non-empty arguments that are not valid JSON throw a `JsonException` naming the tool, so a malformed model response fails loudly instead of silently invoking the tool with an empty object.

---

## 2. Implementing `ITool` Directly

For stateful tools, custom JSON parsing, or zero-reflection libraries without source generators, implement `MyAgents.Core.Tools.ITool`:

```csharp
using System.Text.Json;
using MyAgents.Core.Tools;

public sealed class SqlQueryTool : ITool
{
    public string Name => "execute_readonly_sql";

    public string? Description => "Executes a read-only SELECT query against the reporting database.";

    public string? ParametersSchemaJson => """
    {
      "type": "object",
      "properties": {
        "sql": {
          "type": "string",
          "description": "The read-only SELECT query"
        }
      },
      "required": ["sql"],
      "additionalProperties": false
    }
    """;

    public async ValueTask<string> InvokeAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default)
    {
        using var doc = JsonDocument.Parse(jsonArguments);
        var sql = doc.RootElement.GetProperty("sql").GetString()
            ?? throw new ArgumentException("Missing required 'sql' property.");

        // Execute query and return serialized JSON string
        var rows = await ExecuteQueryAsync(sql, cancellationToken);
        return JsonSerializer.Serialize(rows);
    }

    private static Task<object[]> ExecuteQueryAsync(string sql, CancellationToken ct)
        => Task.FromResult<object[]>([new { RowCount = 1, Query = sql }]);
}
```

---

## 3. Tool Error Handling (`ToolErrorMode`)

By default a tool exception aborts the turn. Set `ToolErrorMode.ReturnToModel` to hand the failure back to the model as a JSON payload so it can retry, pick another tool, or explain the failure:

```csharp
var options = new ChatClientRuntimeOptions
{
    ToolErrorMode = ToolErrorMode.ReturnToModel,
    IncludeToolErrorDetails = false, // true adds the exception stack trace
};
```

The payload is produced by `ToolErrorPayload.Create`:

```json
{ "error": true, "tool": "execute_readonly_sql", "type": "SqlException", "message": "...", "retryable": false }
```

`OperationCanceledException` is always rethrown, and `ToolErrorMode.Throw` (the default) preserves the original exception instance for observers. In a parallel batch, a returned error no longer discards the results of sibling calls that already completed.

`FunctionCallingFeature` accepts the same settings for the text-envelope middleware path:

```csharp
new FunctionCallingFeature(maxToolRoundTrips: 8, toolErrorMode: ToolErrorMode.ReturnToModel)
```

### Unknown tool calls

When the model hallucinates a tool name, the default behavior is to return a corrective payload listing the tools that actually exist, so the model can fix the call in the next round:

```json
{
  "error": true,
  "tool": "serch_web",
  "type": "UnknownTool",
  "message": "No tool named 'serch_web' is registered. Use one of the available tools.",
  "retryable": true,
  "availableTools": ["web_search", "execute_readonly_sql"]
}
```

Set `TerminateOnUnknownTool = true` (or `terminateOnUnknownTool: true` on `FunctionCallingFeature`) to fail the turn instead.

### Consecutive error budget

Returning errors to the model is only safe if the loop is bounded. `MaxConsecutiveToolErrors` (default `3`) aborts the turn with `ToolErrorBudgetExceededException` once a single tool has failed that many times in a row. A successful call resets the counter for that tool. Set it to `0` to disable the budget.

```csharp
var options = new ChatClientRuntimeOptions
{
    ToolErrorMode = ToolErrorMode.ReturnToModel,
    MaxConsecutiveToolErrors = 3,
};
```

### Retryable vs. terminal failures

Throw `ToolFailureException` to classify a failure explicitly. The classification is surfaced as `retryable` in the payload and drives the retry policy described in section 6:

```csharp
throw new ToolFailureException("upstream returned 503", retryable: true);
throw new ToolFailureException("the account was deleted", retryable: false);
```

Any other exception is treated as terminal for retry purposes unless a `ToolRetryPolicy.ShouldRetry` predicate says otherwise.

### Per-tool overrides (`ToolPolicyRegistry`)

Register a `ToolPolicyRegistry` as a session service to override the runtime-wide settings for individual tools:

```csharp
services.AddSingleton(new ToolPolicyRegistry()
    .SetError("execute_readonly_sql", new ToolErrorPolicy(ToolErrorMode.Throw))
    .SetRetry("web_search", new ToolRetryPolicy { MaxAttempts = 3, Timeout = TimeSpan.FromSeconds(5) }));
```

Resolution order is: per-tool policy in the registry, then the runtime options, then the built-in defaults. Both tool loops honor the registry.

---

## 4. Tool Choice (`AgentToolChoice`)

Control whether the model may, must, or must not call tools:

```csharp
// Runtime-wide default
var options = new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.Required };

// Session-wide default
var definition = new AgentDefinition(
    "assistant",
    [tools],
    capabilities: [new AgentToolChoiceCapability(AgentToolChoice.None)]);

// Per turn
await session.InvokeAsync(
    messages,
    ctx => ctx.Capabilities.Set(new AgentToolChoiceCapability(AgentToolChoice.ForTool("search_knowledge_base"))));
```

`AgentToolChoice.Auto` (the default), `None`, `Required`, and `ForTool(name)` map to the corresponding `ChatToolMode`. Precedence is per-turn capability, then assembly/definition capability, then `ChatClientRuntimeOptions.DefaultToolChoice`.

---

## 5. Multi-Modal Tool Results (`IContentTool`)

`ITool` returns a string. When a tool produces images, audio, documents, or resource links, implement `IContentTool` instead so the runtime forwards every part to the model:

```csharp
public sealed class ScreenshotTool : IContentTool
{
    public string Name => "capture_screenshot";
    public string? Description => "Captures the current screen.";

    public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        => ValueTask.FromResult("captured 1920x1080 screenshot");

    public async ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default)
    {
        var png = await CaptureAsync(cancellationToken);
        return [new TextAgentContent("captured 1920x1080 screenshot"), new ImageAgentContent(png, "image/png")];
    }
}
```

`ChatClientRuntime` sends the parts as `FunctionResultContent` contents. Runtimes that can only carry text — such as `FunctionCallingMiddleware` — fall back to `InvokeAsync`, so keep both members consistent. `ToolContentText.Summarize` produces the same text projection the framework uses for observers and trace sinks.

`McpToolAdapter` implements `IContentTool`, so MCP image, audio, and embedded-resource blocks survive the round trip instead of being flattened into text.

---

## 6. Timeouts & Retries (`ToolRetryPolicy`)

Retry and timeout behavior is configured with `ToolRetryPolicy` and applied by the framework to **every** tool — including MCP tools, delegate tools, and handoff tools that you cannot wrap yourself:

```csharp
var options = new ChatClientRuntimeOptions
{
    DefaultToolRetryPolicy = new ToolRetryPolicy
    {
        MaxAttempts = 3,
        Timeout = TimeSpan.FromSeconds(10),
        InitialDelay = TimeSpan.FromMilliseconds(200),
        BackoffMultiplier = 2.0,
        MaxDelay = TimeSpan.FromSeconds(5),
        JitterFactor = 0.2,
    },
};
```

| Property | Default | Meaning |
| --- | --- | --- |
| `MaxAttempts` | `1` | Total attempts including the first. Retries are opt-in because the framework cannot know whether a tool is idempotent. |
| `Timeout` | `null` | Per-attempt timeout. Expiry surfaces as `TimeoutException`, which is retryable. |
| `InitialDelay` | `0` | Delay before the second attempt. |
| `BackoffMultiplier` | `1.0` | Exponential growth applied to `InitialDelay` after each failure. Must be finite and at least `1.0`. |
| `MaxDelay` | `30s` | Upper bound on any computed delay, applied after jitter as well. |
| `JitterFactor` | `0` | Randomizes each delay by ±factor. Must be finite and in `[0, 1]`. |
| `ShouldRetry` | `null` | Predicate overriding `ToolRetryExecutor.DefaultShouldRetry`. |

`ToolRetryExecutor.DefaultShouldRetry` never retries caller cancellation, retries a `ToolFailureException` only when it is marked retryable, and treats any other exception as transient. Only an expired per-attempt deadline becomes `TimeoutException`; cancellation from the caller or thrown by the tool itself is preserved as `OperationCanceledException`, with caller cancellation taking precedence. Precedence is per-tool `ToolPolicyRegistry` entry, then `ChatClientRuntimeOptions.DefaultToolRetryPolicy`, then a single attempt.

`FunctionCallingFeature` accepts the same policy for the text-envelope path:

```csharp
new FunctionCallingFeature(defaultToolRetryPolicy: new ToolRetryPolicy { MaxAttempts = 2 })
```

### Decorating a single tool (`ResilientTool`)

When you only want to harden one tool — or you are not using a framework-managed loop — wrap it in `ResilientTool`. It delegates to the same `ToolRetryExecutor`, so semantics are identical:

```csharp
var tool = new ResilientTool(
    inner: new HttpLookupTool(httpClient),
    timeout: TimeSpan.FromSeconds(10),
    maxAttempts: 3,
    retryDelay: TimeSpan.FromMilliseconds(200));
```

A timeout surfaces as `TimeoutException`; caller-initiated cancellation is always propagated as `OperationCanceledException` and is never retried. `ResilientTool` also implements `IContentTool`, so rich results pass through unchanged.

---

## 7. Loop Control (`ToolLoopPolicy`)

`MaxToolRoundTrips` bounds the total number of model round-trips in a turn, but it does not stop a model that keeps re-calling the *same* tool. `ToolLoopPolicy` adds per-tool bounds:

```csharp
var options = new ChatClientRuntimeOptions
{
    DefaultToolLoopPolicy = new ToolLoopPolicy
    {
        MaxCallsPerTool = 5,
        MaxIdenticalToolCalls = 2,
        ExitBehavior = ToolLoopExitBehavior.End,
    },
};
```

| Property | Default | Meaning |
| --- | --- | --- |
| `MaxCallsPerTool` | `0` | Maximum calls to a single tool within one turn. `0` disables the check. |
| `MaxIdenticalToolCalls` | `0` | Maximum calls to a single tool with byte-identical arguments within one turn. `0` disables the check. |
| `ExitBehavior` | `Error` | What happens when a limit is reached. |

`ExitBehavior` controls the reaction:

| Value | Behavior |
| --- | --- |
| `Continue` | The limit is advisory. The call proceeds, so you can observe runaway loops without changing behavior. |
| `Error` | The turn aborts with `ToolLoopLimitExceededException` (`ToolName` plus the reason). |
| `End` | The tool is **not** invoked. The model receives a `ToolLoopLimit` payload telling it to answer without further tools, and the runtime disables tools for the rest of the turn. |

`End` is the graceful option: the turn still produces an answer instead of failing. `Error` is the default because silently degrading a turn is usually worse than surfacing the loop.

`FunctionCallingFeature` accepts the same policy for the text-envelope path:

```csharp
new FunctionCallingFeature(toolLoopPolicy: new ToolLoopPolicy { MaxCallsPerTool = 3 })
```

`ToolLoopGuard` is the underlying counter and is public, so you can reuse it in a custom middleware. Create one instance per turn and call `Record(toolName, argumentsJson)` before dispatching; it returns `null` while within the limits and a human-readable reason once a limit is exceeded.

---

## 8. Built-in Web Search (`WebSearchFeature`)

`MyAgents.Agents.WebSearch` provides `IWebSearchProvider`, `BraveSearchProvider`, and `WebSearchFeature` to equip an agent with a `web_search` tool:

```csharp
using MyAgents.Agents.WebSearch;
using MyAgents.Core;

using var httpClient = new HttpClient();
var searchProvider = new BraveSearchProvider(
    httpClient,
    apiKey: Environment.GetEnvironmentVariable("BRAVE_API_KEY")!);

var definition = new AgentDefinition("research-agent", [
    new WebSearchFeature(searchProvider)
]);
```

You can also implement `IWebSearchProvider` to plug in any custom search engine or internal enterprise search API:

```csharp
public sealed class InternalWikiSearchProvider : IWebSearchProvider
{
    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SearchResult> results =
        [
            new SearchResult(
                Title: "Runbook: Database Failover",
                Url: "https://wiki.internal/db-failover",
                Snippet: "Step-by-step instructions for regional failover.")
        ];
        return Task.FromResult(results);
    }
}
```

---

## 9. Subprocess & Crawler Tools (`IProcessRunner` & `ScrapaiFeature`)

`MyAgents.Core.Tools` includes `IProcessRunner` and `DefaultProcessRunner` for safe, testable CLI subprocess execution, which powers `ScrapaiFeature` (`scrapai_crawl`, `scrapai_list_spiders`, `scrapai_run`):

```csharp
using MyAgents.Agents.Scrapai;
using MyAgents.Core;
using MyAgents.Core.Tools;

var runner = new DefaultProcessRunner();
var definition = new AgentDefinition("crawler-agent", [
    new ScrapaiFeature(runner, executablePath: "scrapai")
]);
```
