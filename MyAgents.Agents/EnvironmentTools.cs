using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Tools;

namespace MyAgents.Agents;

/// <summary>Explicit application posture for the built-in environment tools (RFC 0020 §5.7).</summary>
public enum EnvironmentToolApproval
{
    /// <summary>Require approval for commands, writes, and deletes; allow reads and listings.</summary>
    UsePostures,

    /// <summary>Require approval for every built-in environment tool.</summary>
    RequireAll,

    /// <summary>Allow every built-in environment tool without approval.</summary>
    AllowAll,
}

/// <summary>Agent feature that contributes the RFC 0020 built-in environment tools on request.</summary>
public sealed class EnvironmentToolsFeature : IAgentFeature
{
    /// <inheritdoc />
    public void Contribute(AgentAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        assembly.Tools.Add(new RunCommandTool());
        assembly.Tools.Add(new WriteFileTool());
        assembly.Tools.Add(new DeleteFileTool());
        assembly.Tools.Add(new ReadFileTool());
        assembly.Tools.Add(new ListFilesTool());
        assembly.Capabilities.Add(AgentCapabilities.Tools);
    }
}

/// <summary>Registration helpers for the built-in environment tools and their approval posture.</summary>
public static class EnvironmentToolsServiceExtensions
{
    /// <summary>
    /// Registers the built-in environment tools and composes the selected approval posture with any existing
    /// <see cref="IToolApprovalPolicy"/> so the stricter decision wins. The posture has no default.
    /// </summary>
    public static IServiceCollection AddEnvironmentTools(
        this IServiceCollection services,
        EnvironmentToolApproval approval)
    {
        ArgumentNullException.ThrowIfNull(services);

        var previous = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IToolApprovalPolicy));
        var posture = CreatePosturePolicy(approval);
        services.RemoveAll<IToolApprovalPolicy>();
        services.AddSingleton<IToolApprovalPolicy>(provider =>
        {
            var existing = ResolvePolicy(provider, previous);
            return existing is null ? posture : new StricterToolApprovalPolicy(posture, existing);
        });

        services.TryAddSingleton<RunCommandTool>();
        services.TryAddSingleton<WriteFileTool>();
        services.TryAddSingleton<DeleteFileTool>();
        services.TryAddSingleton<ReadFileTool>();
        services.TryAddSingleton<ListFilesTool>();
        services.TryAddSingleton<EnvironmentToolsFeature>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentFeature, EnvironmentToolsFeature>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITool, RunCommandTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITool, WriteFileTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITool, DeleteFileTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITool, ReadFileTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITool, ListFilesTool>());
        return services;
    }

    /// <summary>Adds the built-in environment tools directly to a <see cref="ToolsFeature"/>.</summary>
    public static ToolsFeature AddEnvironmentTools(this ToolsFeature tools, EnvironmentToolApproval approval)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _ = approval;
        tools.Add(new RunCommandTool());
        tools.Add(new WriteFileTool());
        tools.Add(new DeleteFileTool());
        tools.Add(new ReadFileTool());
        tools.Add(new ListFilesTool());
        return tools;
    }

    private static RuleBasedToolApprovalPolicy CreatePosturePolicy(EnvironmentToolApproval approval)
    {
        var policy = new RuleBasedToolApprovalPolicy()
            .SetDefaultDecision(ToolApprovalDecision.Approve("environment-posture", "Not an environment tool."));

        switch (approval)
        {
            case EnvironmentToolApproval.UsePostures:
                policy
                    .RequireApprovalForTool("run_command", "Command execution requires approval by environment posture.")
                    .RequireApprovalForTool("write_file", "Writing files requires approval by environment posture.")
                    .RequireApprovalForTool("delete_file", "Deleting files requires approval by environment posture.")
                    .AllowTool("read_file", "Reading files is allowed by environment posture.")
                    .AllowTool("list_files", "Listing files is allowed by environment posture.");
                break;

            case EnvironmentToolApproval.RequireAll:
                foreach (var name in new[] { "run_command", "write_file", "delete_file", "read_file", "list_files" })
                    policy.RequireApprovalForTool(name, $"Tool '{name}' requires approval by environment posture.");
                break;

            case EnvironmentToolApproval.AllowAll:
                foreach (var name in new[] { "run_command", "write_file", "delete_file", "read_file", "list_files" })
                    policy.AllowTool(name, $"Tool '{name}' is allowed by environment posture.");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(approval), approval, "Unsupported environment tool approval posture.");
        }

        return policy;
    }

    private static IToolApprovalPolicy? ResolvePolicy(IServiceProvider provider, ServiceDescriptor? descriptor)
    {
        if (descriptor is null)
            return null;
        if (descriptor.ImplementationInstance is IToolApprovalPolicy instance)
            return instance;
        if (descriptor.ImplementationFactory is not null)
            return descriptor.ImplementationFactory(provider) as IToolApprovalPolicy;
        if (descriptor.ImplementationType is not null)
            return ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType) as IToolApprovalPolicy;
        return null;
    }
}

internal sealed class StricterToolApprovalPolicy(
    IToolApprovalPolicy first,
    IToolApprovalPolicy second) : IToolApprovalPolicy
{
    public async ValueTask<ToolApprovalDecision> DecideAsync(
        ToolApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        var left = await first.DecideAsync(request, cancellationToken).ConfigureAwait(false);
        var right = await second.DecideAsync(request, cancellationToken).ConfigureAwait(false);
        if (Rank(left.Status) != Rank(right.Status))
            return Rank(left.Status) > Rank(right.Status) ? left : right;
        if (left.Status == ToolApprovalStatus.Approved &&
            left.ModifiedArgumentsJson is null &&
            right.ModifiedArgumentsJson is not null)
        {
            return right;
        }
        return left;
    }

    private static int Rank(ToolApprovalStatus status) => status switch
    {
        ToolApprovalStatus.Rejected => 3,
        ToolApprovalStatus.Pending => 2,
        ToolApprovalStatus.Approved => 1,
        _ => 0,
    };
}

/// <summary>Shared helpers for the built-in environment tools.</summary>
internal static class EnvironmentToolHelpers
{
    public const int DefaultMaxReadBytes = 1_048_576;

    public static IExecutionEnvironment RequireEnvironment()
        => ExecutionEnvironmentContext.Current
            ?? throw new InvalidOperationException(
                "No execution environment is available. Bind the run to an execution environment before using environment tools.");

    public static JsonElement ParseArguments(string jsonArguments)
    {
        var json = string.IsNullOrWhiteSpace(jsonArguments) ? "{}" : jsonArguments;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"Invalid JSON arguments: {exception.Message}", nameof(jsonArguments), exception);
        }
    }

    public static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.ToString();
        }
        return null;
    }

    public static string RequireString(JsonElement root, string name)
        => GetString(root, name) ?? throw new ArgumentException($"Argument '{name}' is required.");

    public static bool GetBool(JsonElement root, string name, bool defaultValue)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return defaultValue;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return property.Value.GetBoolean();
            if (property.Value.ValueKind == JsonValueKind.String && bool.TryParse(property.Value.GetString(), out var parsed))
                return parsed;
        }
        return defaultValue;
    }

    public static long GetLong(JsonElement root, string name, long defaultValue)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return defaultValue;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var number))
                return number;
            if (property.Value.ValueKind == JsonValueKind.String && long.TryParse(property.Value.GetString(), out number))
                return number;
        }
        return defaultValue;
    }

    public static double? GetDouble(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out var number))
                return number;
            if (property.Value.ValueKind == JsonValueKind.String && double.TryParse(property.Value.GetString(), out number))
                return number;
        }
        return null;
    }

    public static string[] GetStringArray(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return [];
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind != JsonValueKind.Array)
                return [];
            return property.Value.EnumerateArray()
                .Select(static item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString())
                .ToArray();
        }
        return [];
    }

    public static Dictionary<string, string>? GetStringMap(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in property.Value.EnumerateObject())
                map[pair.Name] = pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString() ?? string.Empty : pair.Value.ToString();
            return map;
        }
        return null;
    }

    public static string SerializeCommandResult(CommandResult result)
        => JsonSerializer.Serialize(new
        {
            termination = result.Termination.ToString(),
            exitCode = result.ExitCode,
            stdout = result.Stdout,
            stderr = result.Stderr,
            stdoutTruncated = result.StdoutTruncated,
            stderrTruncated = result.StderrTruncated,
        });
}

/// <summary>Runs a command inside the ambient execution environment (RFC 0020 §5.7).</summary>
public sealed class RunCommandTool : ITool
{
    /// <inheritdoc />
    public string Name => "run_command";

    /// <inheritdoc />
    public string? Description => "Runs a command inside the execution environment and returns its bounded output.";

    /// <inheritdoc />
    public string? ParametersSchemaJson => """
        {
          "type": "object",
          "properties": {
            "argv": { "type": "array", "items": { "type": "string" }, "description": "Executable and arguments; not shell-expanded." },
            "workingDirectory": { "type": "string" },
            "environment": { "type": "object", "additionalProperties": { "type": "string" } },
            "stdin": { "type": "string" },
            "timeoutSeconds": { "type": "number" },
            "maxOutputBytes": { "type": "integer" }
          },
          "required": ["argv"]
        }
        """;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        var root = EnvironmentToolHelpers.ParseArguments(jsonArguments);
        var argv = EnvironmentToolHelpers.GetStringArray(root, "argv");
        if (argv.Length == 0)
            argv = EnvironmentToolHelpers.GetStringArray(root, "args");
        if (argv.Length == 0)
            throw new ArgumentException("Argument 'argv' must contain at least the executable.");

        var timeout = EnvironmentToolHelpers.GetDouble(root, "timeoutSeconds");
        var maxBytes = EnvironmentToolHelpers.GetLong(root, "maxOutputBytes", 1_048_576);
        var spec = new CommandSpec(argv)
        {
            WorkingDirectory = EnvironmentToolHelpers.GetString(root, "workingDirectory"),
            Environment = EnvironmentToolHelpers.GetStringMap(root, "environment"),
            StandardInput = EnvironmentToolHelpers.GetString(root, "stdin") ?? EnvironmentToolHelpers.GetString(root, "standardInput"),
            Timeout = timeout is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            MaxOutputBytes = checked((int)Math.Clamp(maxBytes, 0, int.MaxValue)),
            JobKey = AgentToolContext.Current?.OperationId,
        };

        var environment = EnvironmentToolHelpers.RequireEnvironment();
        var runner = environment.GetRequiredService<ICommandRunner>();
        CommandResult result;
        if (runner.Capabilities.HasFlag(CommandCapabilities.Jobs))
        {
            ICommandJob? job = null;
            if (!string.IsNullOrWhiteSpace(spec.JobKey) && runner.Capabilities.HasFlag(CommandCapabilities.ReattachJobs))
                job = await runner.FindJobAsync(spec.JobKey, cancellationToken).ConfigureAwait(false);
            job ??= await runner.StartAsync(spec, cancellationToken).ConfigureAwait(false);
            result = await job.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await runner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
        }

        return EnvironmentToolHelpers.SerializeCommandResult(result);
    }
}

/// <summary>Writes a file inside the ambient execution environment workspace (RFC 0020 §5.7).</summary>
public sealed class WriteFileTool : ITool
{
    /// <inheritdoc />
    public string Name => "write_file";

    /// <inheritdoc />
    public string? Description => "Atomically writes a file inside the execution environment workspace.";

    /// <inheritdoc />
    public string? ParametersSchemaJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "content": { "type": "string" },
            "encoding": { "type": "string", "enum": ["utf8", "base64"] },
            "createDirectories": { "type": "boolean" }
          },
          "required": ["path", "content"]
        }
        """;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        var root = EnvironmentToolHelpers.ParseArguments(jsonArguments);
        var path = EnvironmentToolHelpers.RequireString(root, "path");
        var content = EnvironmentToolHelpers.RequireString(root, "content");
        var encoding = EnvironmentToolHelpers.GetString(root, "encoding");
        var bytes = string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase)
            ? Convert.FromBase64String(content)
            : Encoding.UTF8.GetBytes(content);
        var createDirectories = EnvironmentToolHelpers.GetBool(root, "createDirectories", defaultValue: true);

        var environment = EnvironmentToolHelpers.RequireEnvironment();
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        await fileSystem.WriteAsync(path, bytes, createDirectories, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { path, written = true, bytes = bytes.Length });
    }
}

/// <summary>Deletes a file or directory inside the ambient execution environment workspace (RFC 0020 §5.7).</summary>
public sealed class DeleteFileTool : ITool
{
    /// <inheritdoc />
    public string Name => "delete_file";

    /// <inheritdoc />
    public string? Description => "Deletes a file or directory inside the execution environment workspace.";

    /// <inheritdoc />
    public string? ParametersSchemaJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "recursive": { "type": "boolean" }
          },
          "required": ["path"]
        }
        """;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        var root = EnvironmentToolHelpers.ParseArguments(jsonArguments);
        var path = EnvironmentToolHelpers.RequireString(root, "path");
        var recursive = EnvironmentToolHelpers.GetBool(root, "recursive", defaultValue: false);

        var environment = EnvironmentToolHelpers.RequireEnvironment();
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        var deleted = await fileSystem.DeleteAsync(path, recursive, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { path, deleted });
    }
}

/// <summary>Reads a file inside the ambient execution environment workspace (RFC 0020 §5.7).</summary>
public sealed class ReadFileTool : ITool
{
    /// <inheritdoc />
    public string Name => "read_file";

    /// <inheritdoc />
    public string? Description => "Reads a file from the execution environment workspace.";

    /// <inheritdoc />
    public string? ParametersSchemaJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "maxBytes": { "type": "integer" }
          },
          "required": ["path"]
        }
        """;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        var root = EnvironmentToolHelpers.ParseArguments(jsonArguments);
        var path = EnvironmentToolHelpers.RequireString(root, "path");
        var maxBytes = EnvironmentToolHelpers.GetLong(root, "maxBytes", EnvironmentToolHelpers.DefaultMaxReadBytes);

        var environment = EnvironmentToolHelpers.RequireEnvironment();
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        var bytes = await fileSystem.ReadAsync(path, maxBytes, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            path,
            content = Encoding.UTF8.GetString(bytes.Span),
            bytes = bytes.Length,
        });
    }
}

/// <summary>Lists files inside the ambient execution environment workspace (RFC 0020 §5.7).</summary>
public sealed class ListFilesTool : ITool
{
    /// <inheritdoc />
    public string Name => "list_files";

    /// <inheritdoc />
    public string? Description => "Lists entries inside a directory of the execution environment workspace.";

    /// <inheritdoc />
    public string? ParametersSchemaJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "recursive": { "type": "boolean" }
          }
        }
        """;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        var root = EnvironmentToolHelpers.ParseArguments(jsonArguments);
        var path = EnvironmentToolHelpers.GetString(root, "path") ?? "/";
        var recursive = EnvironmentToolHelpers.GetBool(root, "recursive", defaultValue: false);

        var environment = EnvironmentToolHelpers.RequireEnvironment();
        var fileSystem = environment.GetRequiredService<IEnvironmentFileSystem>();
        var entries = new List<object>();
        await foreach (var entry in fileSystem.ListAsync(path, recursive, cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new
            {
                path = entry.Path,
                kind = entry.Kind.ToString(),
                length = entry.Length,
                lastModified = entry.LastModified,
            });
        }

        return JsonSerializer.Serialize(new { path, recursive, entries });
    }
}
