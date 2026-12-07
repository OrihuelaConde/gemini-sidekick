using System.Text;
using System.Text.Json.Nodes;
using GeminiSidekick.Acp;
using GeminiSidekick.JsonRpc;
using GeminiSidekick.Tasks;

namespace GeminiSidekick.Mcp;

/// <summary>Implements the Model Context Protocol (MCP) server that Claude talks to over stdio.</summary>
public sealed class McpServer
{
    // Revisions that open with an initialize handshake.
    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    // The revision without a handshake: every request carries its version and the client's capabilities.
    private const string StatelessVersion = "2026-07-28";
    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    private const string TasksExtension = "io.modelcontextprotocol/tasks";
    private const int UnsupportedProtocolVersion = -32022;

    private const string Instructions =
        "Gemini Sidekick delegates tasks to Google Gemini models through the Antigravity agent. " +
        "Call gemini_delegate with a self-contained task and let the agent do the work with its own tools. " +
        "Gemini doesn't see this conversation. Delegate whole units of work, not a stream of small prompts. " +
        "Run a delegation in the background, as you would a subagent, unless your next step needs its result. " +
        "Where the client runs MCP tasks in the background, gemini_delegate does that by default and the result arrives as a notification. " +
        "Elsewhere, pass mode \"async\" and call gemini_task_status later. " +
        "Start with the read-only permission level and widen it only when the task needs to change files or run commands, " +
        "and confirm with the user before you use accept-edits or full-access, unless they already asked for it. " +
        "Review Gemini's output before relying on it.";

    // The identifiers of the tasks that the server returned as MCP tasks. They carry a part that is unique to
    // this process, so that a client that asks again after a restart doesn't get another task's result.
    private readonly string _instance = Guid.NewGuid().ToString("N")[..8];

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

    private static JsonObject ServerInfo() => new() { ["name"] = "gemini-sidekick", ["title"] = "Gemini Sidekick", ["version"] = Program.Version };

    /// <summary>Serves a request in the way of the protocol revision that it uses.</summary>
    /// <remarks>
    /// A request with a protocol version in its <c>_meta</c> uses the revision without a handshake, where each
    /// result says its type and the client states its capabilities in every request. Any other request belongs
    /// to a client that opened with <c>initialize</c>.
    /// </remarks>
    private async Task<JsonNode?> OnRequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        JsonObject? meta = parameters.Obj("_meta");
        string? version = meta.Str(VersionKey);
        if (version is null && method != "server/discover")
        {
            return await HandleAsync(method, parameters, tasks: false, cancellationToken).ConfigureAwait(false);
        }

        if (version is not null && version != StatelessVersion)
        {
            var supported = new JsonArray();
            supported.Add((JsonNode)StatelessVersion);

            throw new JsonRpcException(UnsupportedProtocolVersion, "Unsupported protocol version", new JsonObject { ["supported"] = supported, ["requested"] = version });
        }

        bool tasks = meta.Obj(CapabilitiesKey).Obj("extensions").Obj(TasksExtension) is not null;
        JsonNode? result = await HandleAsync(method, parameters, tasks, cancellationToken).ConfigureAwait(false);
        if (result is JsonObject body)
        {
            if (!body.ContainsKey("resultType"))
            {
                body["resultType"] = "complete";
            }

            if (!body.ContainsKey("_meta"))
            {
                body["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() };
            }
        }

        return result;
    }

    private async Task<JsonNode?> HandleAsync(string method, JsonNode? parameters, bool tasks, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "initialize":
                string? requested = parameters.Str("protocolVersion");
                return new JsonObject
                {
                    ["protocolVersion"] = requested is not null && SupportedVersions.Contains(requested) ? requested : SupportedVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = ServerInfo(),
                    ["instructions"] = Instructions,
                };

            case "server/discover":
                return new JsonObject
                {
                    ["supportedVersions"] = new JsonArray((JsonNode)StatelessVersion),
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject(),
                        ["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() },
                    },
                    ["instructions"] = Instructions,
                };

            case "ping":
                return new JsonObject();

            case "tools/list":
                return new JsonObject { ["tools"] = ToolCatalog.Build(_settings) };

            case "tools/call":
                return await CallToolAsync(parameters, tasks, cancellationToken).ConfigureAwait(false);

            case "tasks/get":
                return DescribeMcpTask(FindMcpTask(parameters), "complete");

            case "tasks/update":
                // The server never asks for input, so there is nothing to apply.
                FindMcpTask(parameters);
                return new JsonObject();

            case "tasks/cancel":
            {
                // Cancelling waits for the agent for up to 10 seconds. The client learns the outcome from tasks/get.
                DelegatedTask task = FindMcpTask(parameters).Task;
                if (task.TryRequestCancel())
                {
                    _ = Task.Run(() => _tasks.CancelAsync(task), CancellationToken.None);
                }

                return new JsonObject();
            }

            case "subscriptions/listen":
            {
                // The list of tools never changes, so the stream only stays open until the client cancels it.
                var acknowledged = new JsonObject
                {
                    ["_meta"] = new JsonObject { ["io.modelcontextprotocol/subscriptionId"] = JsonRpcConnection.CurrentRequestId?.DeepClone() },
                    ["notifications"] = new JsonObject(),
                };
                cancellationToken.ThrowIfCancellationRequested();
                await _connection.NotifyAsync("notifications/subscriptions/acknowledged", acknowledged).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return new JsonObject();
            }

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

    // Accepts the identifier of an MCP task where the tools expect the task's own, such as task-1.
    private string OwnTaskId(string id) => id.EndsWith("-" + _instance, StringComparison.Ordinal) ? id[..^(_instance.Length + 1)] : id;

    private (string Id, DelegatedTask Task) FindMcpTask(JsonNode? parameters) =>
        parameters.Str("taskId") is { } id && id.EndsWith("-" + _instance, StringComparison.Ordinal) && _tasks.Find(id[..^(_instance.Length + 1)]) is { } task
            ? (id, task)
            : throw new JsonRpcException(JsonRpcException.InvalidParams, $"Unknown task: {parameters.Str("taskId")}");

    /// <summary>Describes a delegated task as an MCP task, with its result once it ended.</summary>
    /// <param name="entry">The MCP task identifier and the delegated task.</param>
    /// <param name="resultType"><c>task</c> for the answer to <c>tools/call</c>, and <c>complete</c> for <c>tasks/get</c>.</param>
    /// <remarks>
    /// A failed delegation is a completed MCP task whose result is an error, because a failed MCP task carries
    /// only a message, and the report of a failed delegation holds what Gemini did and how to continue.
    /// </remarks>
    private static JsonObject DescribeMcpTask((string Id, DelegatedTask Task) entry, string resultType)
    {
        DelegatedTask task = entry.Task;
        string report = task.Render(out TaskState state);
        var description = new JsonObject
        {
            ["resultType"] = resultType,
            ["taskId"] = entry.Id,
            ["status"] = state switch { TaskState.Running => "working", TaskState.Cancelled => "cancelled", _ => "completed" },
            ["statusMessage"] = state switch
            {
                TaskState.Running => Secrets.Redact(task.Activity),
                TaskState.Cancelled => $"The task was cancelled. To read what Gemini wrote before that, call gemini_task_status with taskId \"{task.Id}\".",
                TaskState.Failed => "Failed",
                _ => "Done",
            },
            ["createdAt"] = task.Started.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            ["lastUpdatedAt"] = (task.Finished ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            ["ttlMs"] = null,

            // Short tasks end promptly, and long ones don't fill the log with status requests.
            ["pollIntervalMs"] = DateTime.UtcNow - task.Started < TimeSpan.FromSeconds(30) ? 2000 : 10000,
        };

        // The answer that creates the task is only a handle. The result goes in the answers to tasks/get.
        if (state is TaskState.Completed or TaskState.Failed && resultType == "complete")
        {
            description["result"] = TextResult(report, state == TaskState.Failed);
        }

        return description;
    }

    private async Task<JsonNode?> CallToolAsync(JsonNode? parameters, bool tasks, CancellationToken cancellationToken)
    {
        string name = parameters.Str("name") ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "The tool name is missing.");
        JsonObject arguments = parameters.Obj("arguments") ?? [];
        JsonNode? progressToken = parameters.Obj("_meta")?["progressToken"];

        try
        {
            switch (name)
            {
                case ToolCatalog.Delegate:
                    return await DelegateAsync(arguments, progressToken, tasks, cancellationToken).ConfigureAwait(false);

                case ToolCatalog.TaskStatus:
                {
                    DelegatedTask task = _tasks.Get(OwnTaskId(RequireString(arguments, "taskId")));
                    double wait = Math.Clamp(arguments.Num("waitSeconds") ?? 0, 0, 3600);
                    await WaitAsync(task, TimeSpan.FromSeconds(wait), progressToken, cancellationToken).ConfigureAwait(false);
                    string report = task.Render(out TaskState state);
                    return TextResult(report, state == TaskState.Failed);
                }

                case ToolCatalog.TaskCancel:
                {
                    DelegatedTask task = _tasks.Get(OwnTaskId(RequireString(arguments, "taskId")));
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

    private async Task<JsonNode?> DelegateAsync(JsonObject arguments, JsonNode? progressToken, bool tasks, CancellationToken cancellationToken)
    {
        string prompt = RequireString(arguments, "task");
        PermissionLevel? permission = null;
        if (arguments.Str("permission") is { } permissionText)
        {
            permission = Settings.TryParsePermission(permissionText, out PermissionLevel parsed)
                ? parsed
                : throw new TaskRequestException($"Unknown permission '{permissionText}'. Use read-only, accept-edits, or full-access.");
        }

        // A client that runs MCP tasks gets the delegation in the background unless the call asks to wait.
        string mode = arguments.Str("mode") ?? (tasks ? "async" : "wait");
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

        if (mode == "async" && tasks)
        {
            return DescribeMcpTask(($"{task.Id}-{_instance}", task), "task");
        }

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

        string text = task.Render(out TaskState final);
        return TextResult(text, final == TaskState.Failed);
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
                    ["message"] = Secrets.Redact(task.Activity),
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
        if (_tasks.KnownThinkingLevels.Count > 0)
        {
            text.AppendLine($"Thinking levels: {string.Join(", ", _tasks.KnownThinkingLevels)}");
        }

        text.AppendLine($"Working directory: {Environment.CurrentDirectory}");

        List<DelegatedTask> tasks = [.. _tasks.Tasks];
        text.AppendLine().AppendLine(tasks.Count == 0 ? "Tasks: none" : "Tasks:");
        foreach (DelegatedTask task in tasks)
        {
            string activity = task.State == TaskState.Running ? $" | {task.Activity}" : "";
            text.AppendLine($"- {task.Id} [{task.State.ToString().ToLowerInvariant()}] {task.Title} (session {task.SessionId}){activity}");
        }

        IReadOnlyList<StoredSession> sessions = _client.CanResumeSessions || failure is not null ? _tasks.RecentSessions(5) : [];
        if (sessions.Count > 0)
        {
            text.AppendLine().AppendLine("Recent sessions, which a follow-up can continue with sessionId:");
            foreach (StoredSession session in sessions)
            {
                text.AppendLine($"- {session.Id} in {session.WorkingDirectory} ({Settings.PermissionName(session.Permission)})");
            }
        }

        return text.ToString().TrimEnd();
    }
}
