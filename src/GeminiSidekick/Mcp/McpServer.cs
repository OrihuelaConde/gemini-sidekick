using System.Text;
using System.Text.Json.Nodes;
using GeminiSidekick.Acp;
using GeminiSidekick.JsonRpc;
using GeminiSidekick.Tasks;

namespace GeminiSidekick.Mcp;

/// <summary>Implements the Model Context Protocol (MCP) server that Claude talks to over stdio.</summary>
public sealed class McpServer
{
    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly JsonRpcConnection _connection;
    private readonly AcpClient _client;
    private readonly TaskManager _tasks;
    private readonly Settings _settings;

    /// <summary>Initializes a new instance of the <see cref="McpServer"/> class.</summary>
    /// <param name="input">The stream that carries messages from the MCP client.</param>
    /// <param name="output">The stream that carries messages to the MCP client.</param>
    /// <param name="client">The ACP client that reaches the agent.</param>
    /// <param name="tasks">The task registry.</param>
    /// <param name="settings">The process-wide configuration.</param>
    public McpServer(Stream input, Stream output, AcpClient client, TaskManager tasks, Settings settings)
    {
        _client = client;
        _tasks = tasks;
        _settings = settings;
        _connection = new JsonRpcConnection(input, output, "mcp")
        {
            RequestHandler = OnRequestAsync,
            NotificationHandler = OnNotification,
        };
    }

    /// <summary>Serves requests until the MCP client closes the input stream.</summary>
    /// <returns>A task that completes when the client disconnects.</returns>
    public Task RunAsync() => _connection.RunAsync();

    private static JsonObject TextResult(string text, bool isError = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Secrets.Redact(text) }),
        ["isError"] = isError,
    };

    private static string RequireString(JsonObject arguments, string name) =>
        arguments.Str(name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new TaskRequestException($"The '{name}' argument is required.");

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method == "notifications/cancelled")
        {
            _connection.CancelIncoming(parameters is JsonObject obj ? obj["requestId"] : null);
        }
    }

    private async Task<JsonNode?> OnRequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "initialize":
                string? requested = parameters.Str("protocolVersion");
                return new JsonObject
                {
                    ["protocolVersion"] = requested is not null && SupportedVersions.Contains(requested) ? requested : SupportedVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "gemini-sidekick", ["title"] = "Gemini Sidekick", ["version"] = Program.Version },
                    ["instructions"] =
                        "Gemini Sidekick delegates tasks to Google Gemini models through the Antigravity agent. " +
                        "Call gemini_delegate with a self-contained task and let the agent do the work with its own tools. " +
                        "Gemini doesn't see this conversation. Delegate whole units of work, not a stream of small prompts. " +
                        "Run a delegation in the background, as you would a subagent, unless your next step needs its result: " +
                        "from a background subagent that makes the call, or with mode \"async\" and gemini_task_status later. " +
                        "Start with the read-only permission level and widen it only when the task needs to change files or run commands. " +
                        "Review Gemini's output before relying on it.",
                };

            case "ping":
                return new JsonObject();

            case "tools/list":
                return new JsonObject { ["tools"] = ToolCatalog.Build(_settings) };

            case "tools/call":
                return await CallToolAsync(parameters, cancellationToken).ConfigureAwait(false);

            case "resources/list":
                return new JsonObject { ["resources"] = new JsonArray() };

            case "resources/templates/list":
                return new JsonObject { ["resourceTemplates"] = new JsonArray() };

            case "prompts/list":
                return new JsonObject { ["prompts"] = new JsonArray() };

            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
        }
    }

    private async Task<JsonNode?> CallToolAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        string name = parameters.Str("name") ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "The tool name is missing.");
        JsonObject arguments = parameters.Obj("arguments") ?? [];
        JsonNode? progressToken = parameters.Obj("_meta")?["progressToken"];

        try
        {
            switch (name)
            {
                case ToolCatalog.Delegate:
                    return await DelegateAsync(arguments, progressToken, cancellationToken).ConfigureAwait(false);

                case ToolCatalog.TaskStatus:
                {
                    DelegatedTask task = _tasks.Get(RequireString(arguments, "taskId"));
                    double wait = Math.Clamp(arguments.Num("waitSeconds") ?? 0, 0, 3600);
                    await WaitAsync(task, TimeSpan.FromSeconds(wait), progressToken, cancellationToken).ConfigureAwait(false);
                    return TextResult(task.Render(), task.State == TaskState.Failed);
                }

                case ToolCatalog.TaskCancel:
                {
                    DelegatedTask task = _tasks.Get(RequireString(arguments, "taskId"));
                    await _tasks.CancelAsync(task).ConfigureAwait(false);
                    return TextResult(task.Render());
                }

                case ToolCatalog.Status:
                    return TextResult(await DescribeStatusAsync(cancellationToken).ConfigureAwait(false));

                default:
                    throw new JsonRpcException(JsonRpcException.InvalidParams, $"Unknown tool: {name}");
            }
        }
        catch (Exception ex) when (ex is TaskRequestException or AuthenticationRequiredException or FileNotFoundException or TimeoutException or IOException or NotSupportedException or InvalidDataException)
        {
            // Tool-level failures go back as results, so the model can read them and react.
            return TextResult(ex.Message, isError: true);
        }
        catch (JsonRpcException ex) when (ex.Code is not (JsonRpcException.InvalidParams or JsonRpcException.MethodNotFound))
        {
            return TextResult($"The agent returned an error: {ex.Message} (code {ex.Code}).", isError: true);
        }
    }

    private async Task<JsonNode?> DelegateAsync(JsonObject arguments, JsonNode? progressToken, CancellationToken cancellationToken)
    {
        string prompt = RequireString(arguments, "task");
        PermissionLevel? permission = null;
        if (arguments.Str("permission") is { } permissionText)
        {
            permission = Settings.TryParsePermission(permissionText, out PermissionLevel parsed)
                ? parsed
                : throw new TaskRequestException($"Unknown permission '{permissionText}'. Use read-only, accept-edits, or full-access.");
        }

        string mode = arguments.Str("mode") ?? "wait";
        if (mode is not ("wait" or "async"))
        {
            throw new TaskRequestException($"Unknown mode '{mode}'. Use wait or async.");
        }

        DelegatedTask task = await _tasks.StartAsync(
            prompt,
            arguments.Str("title"),
            arguments.Str("cwd"),
            arguments.Str("sessionId"),
            permission,
            arguments.Str("model"),
            arguments.Str("thinking"),
            cancellationToken).ConfigureAwait(false);

        if (mode == "wait")
        {
            double seconds = Math.Clamp(arguments.Num("timeoutSeconds") ?? _settings.DefaultWait.TotalSeconds, 1, 3600);
            try
            {
                await WaitAsync(task, TimeSpan.FromSeconds(seconds), progressToken, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The user interrupted the blocking call, so stop the agent instead of leaving it working unseen.
                await _tasks.CancelAsync(task).ConfigureAwait(false);
                throw;
            }
        }

        return TextResult(task.Render(), task.State == TaskState.Failed);
    }

    private async Task WaitAsync(DelegatedTask task, TimeSpan timeout, JsonNode? progressToken, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        int tick = 0;
        while (!task.Completion.IsCompleted)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan slice = remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5);
            await Task.WhenAny(task.Completion, Task.Delay(slice, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (progressToken is not null && !task.Completion.IsCompleted)
            {
                // Progress notifications show activity in the client and keep idle timeouts from firing.
                var progress = new JsonObject
                {
                    ["progressToken"] = progressToken.DeepClone(),
                    ["progress"] = ++tick,
                    ["message"] = task.Activity,
                };
                try
                {
                    await _connection.NotifyAsync("notifications/progress", progress).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }

    private async Task<string> DescribeStatusAsync(CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        text.AppendLine($"Gemini Sidekick {Program.Version}");
        text.AppendLine($"Agent command: {_settings.AgentCommand} {string.Join(' ', _settings.AgentArguments)}");
        text.AppendLine(_settings.AgentDataDirectory is { } dataDirectory
            ? $"Permission enforcement: the agent asks before every edit and command (settings in ~/.gemini/{dataDirectory})"
            : $"WARNING: Permission enforcement is off. {Settings.EnforcementOffReason}");

        string? failure = null;
        try
        {
            await _client.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or TimeoutException or IOException or NotSupportedException or JsonRpcException or AuthenticationRequiredException)
        {
            failure = ex.Message;
        }

        if (failure is not null)
        {
            text.AppendLine("Agent: NOT AVAILABLE");
            text.AppendLine(failure);
        }
        else
        {
            text.AppendLine($"Agent: {_client.AgentDescription}, running from {_client.AgentPath}");
            text.AppendLine($"ACP protocol version: {_client.ProtocolVersion}");
            List<string> methods = [.. (_client.InitializeResult.Arr("authMethods") ?? []).Select(m => m.Str("methodId") ?? m.Str("id") ?? "?")];
            text.AppendLine($"Sign-in methods offered: {(methods.Count == 0 ? "none listed" : string.Join(", ", methods))} (configured: {_settings.AuthMethod}{(_settings.ApiKey is null ? "" : ", with the key in GEMINI_SIDEKICK_API_KEY")})");
            text.AppendLine(_client.CanResumeSessions
                ? $"Sessions: resumable after a restart{(_settings.StateDirectory is null ? ", but the list of sessions isn't kept, because GEMINI_SIDEKICK_STATE_DIR is 'none'" : "")}"
                : "Sessions: the agent can't resume them, so they end when the server or the agent restarts");
            text.AppendLine("The sign-in state is checked when a task starts.");
        }

        text.AppendLine($"Default permission: {Settings.PermissionName(_settings.DefaultPermission)}");
        text.AppendLine($"Default model: {_settings.DefaultModel ?? "the agent's current model"}");
        text.AppendLine($"Models: {(_tasks.KnownModels.Count == 0 ? "unknown until the first task starts" : string.Join(", ", _tasks.KnownModels))}");
        text.AppendLine($"Working directory: {Environment.CurrentDirectory}");

        List<DelegatedTask> tasks = [.. _tasks.Tasks];
        text.AppendLine().AppendLine(tasks.Count == 0 ? "Tasks: none" : "Tasks:");
        foreach (DelegatedTask task in tasks)
        {
            string activity = task.State == TaskState.Running ? $" | {task.Activity}" : "";
            text.AppendLine($"- {task.Id} [{task.State.ToString().ToLowerInvariant()}] {task.Title} (session {task.SessionId}){activity}");
        }

        return text.ToString().TrimEnd();
    }
}
