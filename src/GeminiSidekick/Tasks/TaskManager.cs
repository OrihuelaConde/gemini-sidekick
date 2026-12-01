using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using GeminiSidekick.Acp;
using GeminiSidekick.JsonRpc;

namespace GeminiSidekick.Tasks;

/// <summary>Represents an invalid request that the caller can correct.</summary>
public sealed class TaskRequestException(string message) : Exception(message);

/// <summary>Creates delegated tasks, routes the agent's updates to them, and answers permission requests.</summary>
public sealed class TaskManager
{
    private readonly AcpClient _client;
    private readonly Settings _settings;
    private readonly ConcurrentDictionary<string, DelegatedTask> _tasks = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private int _nextTask;

    /// <summary>Initializes a new instance of the <see cref="TaskManager"/> class.</summary>
    /// <param name="client">The ACP client that reaches the agent.</param>
    /// <param name="settings">The process-wide configuration.</param>
    public TaskManager(AcpClient client, Settings settings)
    {
        _client = client;
        _settings = settings;
        client.UpdateHandler = OnUpdate;
        client.PermissionHandler = OnPermissionRequest;
        client.DisconnectedHandler = OnDisconnected;
    }

    /// <summary>Gets every task created since the server started, oldest first.</summary>
    public IEnumerable<DelegatedTask> Tasks => _tasks.Values.OrderBy(task => task.Started);

    /// <summary>Gets the models that the most recent session advertised.</summary>
    public IReadOnlyList<string> KnownModels { get; private set; } = [];

    /// <summary>Starts a task in a new session or as a follow-up turn of an existing session.</summary>
    /// <param name="prompt">The task description to send to the agent.</param>
    /// <param name="title">A short label for the task, or <see langword="null"/> to derive one from the prompt.</param>
    /// <param name="workingDirectory">The directory for a new session. Ignored for follow-ups.</param>
    /// <param name="sessionId">The session to continue, or <see langword="null"/> to create a session.</param>
    /// <param name="permission">The permission level, or <see langword="null"/> to use the session's or the default one.</param>
    /// <param name="model">The model to select, or <see langword="null"/> to keep the current one.</param>
    /// <param name="thinking">The thinking level to select, or <see langword="null"/> to keep the current one.</param>
    /// <param name="cancellationToken">A token that abandons the start before the prompt is sent.</param>
    /// <returns>The running task.</returns>
    /// <exception cref="TaskRequestException">The arguments don't describe a valid task.</exception>
    public async Task<DelegatedTask> StartAsync(string prompt, string? title, string? workingDirectory, string? sessionId, PermissionLevel? permission, string? model, string? thinking, CancellationToken cancellationToken)
    {
        Session session;
        List<string> notes = [];
        string text = prompt;
        model ??= sessionId is null ? _settings.DefaultModel : null;

        if (sessionId is not null)
        {
            if (!_sessions.TryGetValue(sessionId, out session!))
            {
                throw new TaskRequestException($"Unknown sessionId '{sessionId}'. Sessions end when the server or the agent restarts. Omit sessionId to start a new conversation.");
            }

            if (session.Current is { State: TaskState.Running } running)
            {
                throw new TaskRequestException($"Session '{sessionId}' is busy with task {running.Id}. Wait for it with gemini_task_status or stop it with gemini_task_cancel.");
            }
        }
        else
        {
            string directory = ResolveDirectory(workingDirectory);
            PermissionLevel initial = permission ?? _settings.DefaultPermission;
            JsonObject info = await _client.NewSessionAsync(directory, PermissionPolicy.Instructions(initial), cancellationToken).ConfigureAwait(false);
            session = new Session(info.Str("sessionId")!, directory, info);
            _sessions[session.Id] = session;
            KnownModels = AcpClient.DescribeModels(info);

            // The agent can run commands in a different root than the session directory, so state it in the prompt.
            text = $"Working directory for this task: {directory}\n\n{prompt}";
        }

        if (model is not null)
        {
            try
            {
                string? selected = await _client.SelectModelAsync(session.Id, session.Info, model, cancellationToken).ConfigureAwait(false);
                if (selected is null)
                {
                    notes.Add($"Model '{model}' isn't available, so the agent's current model was used. Available models: {Shorten(AcpClient.DescribeModels(session.Info))}.");
                }
                else
                {
                    session.Model = selected;
                }
            }
            catch (JsonRpcException ex)
            {
                notes.Add($"The agent rejected model '{model}' ({ex.Message}), so its current model was used.");
            }
        }

        // The thinking level goes after the model, because selecting a model can reset the level.
        if (thinking is not null)
        {
            try
            {
                string? selected = await _client.SelectThinkingAsync(session.Id, session.Info, thinking, cancellationToken).ConfigureAwait(false);
                if (selected is null)
                {
                    List<string> levels = AcpClient.DescribeThinkingLevels(session.Info);
                    notes.Add(levels.Count == 0
                        ? $"The agent doesn't offer a thinking level, so '{thinking}' was ignored."
                        : $"Thinking level '{thinking}' isn't available, so the current level was used. Available levels: {string.Join(", ", levels)}.");
                }
                else
                {
                    session.Thinking = selected;

                    // Antigravity's model identifiers end with a thinking level. Keep the label consistent.
                    foreach (string level in AcpClient.DescribeThinkingLevels(session.Info))
                    {
                        if (session.Model is { } current && current.EndsWith("-" + level, StringComparison.OrdinalIgnoreCase))
                        {
                            session.Model = current[..^level.Length] + selected;
                            break;
                        }
                    }
                }
            }
            catch (JsonRpcException ex)
            {
                notes.Add($"The agent rejected thinking level '{thinking}' ({ex.Message}), so its current level was used.");
            }
        }

        session.Permission = permission ?? session.Permission ?? _settings.DefaultPermission;

        if (_settings.AgentDataDirectory is null && session.Permission != PermissionLevel.FullAccess)
        {
            notes.Add($"Permission enforcement is off. {Settings.EnforcementOffReason}");
        }

        // State the level in every prompt as well: a follow-up can change the level of a session, and
        // agents other than Antigravity don't take system instructions.
        text = $"{PermissionPolicy.Instructions(session.Permission.Value)}\n\n{text}";

        var task = new DelegatedTask
        {
            Id = $"task-{Interlocked.Increment(ref _nextTask)}",
            SessionId = session.Id,
            Title = string.IsNullOrWhiteSpace(title) ? Summarize(prompt) : title.Trim(),
            WorkingDirectory = session.WorkingDirectory,
            Permission = session.Permission.Value,
            Model = session.Model,
            Thinking = session.Thinking,
            ViolationHandler = OnViolation,
        };

        foreach (string note in notes)
        {
            task.AddNote(note);
        }

        _tasks[task.Id] = task;
        session.Current = task;
        _ = Task.Run(() => RunAsync(task, text));
        return task;
    }

    /// <summary>Finds a task by its identifier.</summary>
    /// <param name="taskId">The task identifier.</param>
    /// <returns>The task.</returns>
    /// <exception cref="TaskRequestException">No task has the identifier.</exception>
    public DelegatedTask Get(string taskId) =>
        _tasks.TryGetValue(taskId.Trim(), out DelegatedTask? task)
            ? task
            : throw new TaskRequestException($"Unknown taskId '{taskId}'. Known tasks: {(_tasks.IsEmpty ? "none" : string.Join(", ", Tasks.Select(t => t.Id)))}.");

    /// <summary>Asks the agent to stop a running task and waits briefly for the confirmation.</summary>
    /// <param name="task">The task to cancel.</param>
    /// <returns>A task that completes when the agent confirms or the grace period ends.</returns>
    public async Task CancelAsync(DelegatedTask task)
    {
        if (task.State != TaskState.Running)
        {
            return;
        }

        await _client.CancelAsync(task.SessionId).ConfigureAwait(false);
        await Task.WhenAny(task.Completion, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);

        // An agent that ignores the cancellation must not keep the task open forever.
        task.Finish(TaskState.Cancelled, "cancelled", null);
    }

    private static string Shorten(List<string> items)
    {
        const int Limit = 8;
        return items.Count switch
        {
            0 => "none advertised",
            <= Limit => string.Join(", ", items),
            _ => $"{string.Join(", ", items.Take(Limit))}, and {items.Count - Limit} more (gemini_status lists all of them)",
        };
    }

    private void OnViolation(DelegatedTask task)
    {
        // The change already happened. Stopping the turn keeps the agent from making more.
        Log.Warn($"{task.Id}: the agent went beyond the '{Settings.PermissionName(task.Permission)}' permission level. Cancelling the turn.");
        _ = Task.Run(async () =>
        {
            await _client.CancelAsync(task.SessionId).ConfigureAwait(false);
            await Task.WhenAny(task.Completion, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            task.Finish(TaskState.Failed, "cancelled", null);
        });
    }

    private static string Summarize(string prompt)
    {
        string line = prompt.Trim().Split('\n', 2)[0].Trim();
        return line.Length <= 80 ? line : line[..77] + "...";
    }

    private static string ResolveDirectory(string? workingDirectory)
    {
        string directory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory.Trim();
        try
        {
            directory = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TaskRequestException($"The working directory '{workingDirectory}' isn't a valid path.");
        }

        return Directory.Exists(directory)
            ? directory
            : throw new TaskRequestException($"The working directory '{directory}' doesn't exist.");
    }

    private async Task RunAsync(DelegatedTask task, string text)
    {
        try
        {
            JsonObject outcome = await _client.PromptAsync(task.SessionId, text, CancellationToken.None).ConfigureAwait(false);
            string stopReason = outcome.Str("stopReason") ?? "end_turn";
            string? error = outcome["error"] is { } node ? node.Str("message") ?? node.ToJsonString() : null;
            TaskState state = stopReason switch
            {
                "cancelled" => TaskState.Cancelled,
                "error" or "refusal" => TaskState.Failed,
                _ => TaskState.Completed,
            };
            if (outcome.Obj("usage") is { } usage && usage.Num("inputTokens") is { } input && usage.Num("outputTokens") is { } output)
            {
                task.AddNote($"Token usage: {input:0} input, {output:0} output.");
            }

            // Antigravity reports a failure of its service as the text of the answer, and ends the turn normally.
            if (state == TaskState.Completed && task.ServiceError() is { } serviceError)
            {
                state = TaskState.Failed;
                error = $"Antigravity's service returned an error instead of an answer: {serviceError} Try again, or pick another model.";
            }

            // Antigravity ends the turn without a word when it is denied an operation, so the task did nothing useful.
            if (state == TaskState.Completed && task.StoppedOnDenial())
            {
                state = TaskState.Failed;
                error = "Gemini stopped after the denied operation and wrote no answer, so the task is incomplete. "
                    + "Rephrase the task so that it fits the permission level, or raise the level if the user agrees.";
            }

            task.Finish(state, stopReason, error);
        }
        catch (JsonRpcException ex)
        {
            task.Finish(TaskState.Failed, null, $"The agent returned an error: {ex.Message} (code {ex.Code}).");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            task.Finish(TaskState.Failed, null, ex.Message);
        }
    }

    private void OnUpdate(string sessionId, JsonObject update)
    {
        if (_sessions.TryGetValue(sessionId, out Session? session) && session.Current is { State: TaskState.Running } task)
        {
            task.Apply(update);
        }
    }

    private string? OnPermissionRequest(string sessionId, JsonObject request)
    {
        JsonArray? options = request.Arr("options");
        if (!_sessions.TryGetValue(sessionId, out Session? session) || session.Current is not { State: TaskState.Running } task)
        {
            return PermissionPolicy.SelectOption(options, allow: false);
        }

        // Version 1 sends the tool call in toolCall. Version 2 sends a title and an optional subject.
        JsonObject? subject = request.Obj("subject");
        JsonObject? toolCall = request.Obj("toolCall") ?? subject.Obj("toolCall");
        string? toolCallId = toolCall.Str("toolCallId") ?? subject.Str("toolCallId");
        ToolCallRecord? known = toolCallId is null ? null : task.FindToolCall(toolCallId);
        string title = request.Str("title") ?? toolCall.Str("title") ?? known?.Title ?? subject.Str("command") ?? "Unnamed operation";

        string kind = subject.Str("type") == "command" ? "execute" : PermissionPolicy.Classify(toolCall, title);
        if (kind == "other" && known is not null)
        {
            kind = known.Kind;
        }

        // The agent explores with the shell, so a command that only reads is allowed at every level.
        string? commandLine = toolCall.Obj("rawInput").Str("CommandLine") ?? toolCall.Obj("args").Str("CommandLine")
            ?? toolCall.Obj("rawInput").Str("command") ?? subject.Str("command");
        bool allow = PermissionPolicy.Allows(task.Permission, kind)
            || (kind == "execute" && PermissionPolicy.IsReadOnlyCommand(commandLine, task.WorkingDirectory));

        const string OutsideNote = "Gemini asked to read a file outside the working directory, which only the full-access level allows. "
            + "To let it read there, use that folder as cwd or delegate with full-access.";
        if (!allow && kind == "execute" && PermissionPolicy.IsReadOnlyCommand(commandLine))
        {
            task.AddNote(OutsideNote);
        }

        // What the agent reads goes to its provider, so only full-access reads outside the working directory.
        // The agent's own data directory, where it keeps its plans and the user's skills, stays readable.
        if (allow && task.Permission != PermissionLevel.FullAccess && kind is "read" or "search"
            && RequestedPaths(toolCall).Concat(known?.Paths ?? []).Any(path => !PermissionPolicy.IsInside(path, task.WorkingDirectory) && !DelegatedTask.IsAgentPrivatePath(path)))
        {
            allow = false;
            task.AddNote(OutsideNote);
        }


        task.RecordPermission(toolCallId, title, kind, allow);
        Log.Info($"{task.Id}: {(allow ? "allowed" : "denied")} [{kind}] {title}");
        return PermissionPolicy.SelectOption(options, allow);
    }

    private static IEnumerable<string> RequestedPaths(JsonObject? toolCall)
    {
        foreach (JsonNode? location in toolCall.Arr("locations") ?? [])
        {
            if ((location as JsonObject).Str("path") is { Length: > 0 } path)
            {
                yield return path;
            }
        }

        foreach (JsonObject? input in new[] { toolCall.Obj("rawInput"), toolCall.Obj("args") })
        {
            foreach (string key in new[] { "Path", "AbsolutePath", "TargetFile", "DirectoryPath", "SearchPath", "SearchDirectory", "path", "file_path" })
            {
                if (input.Str(key) is { Length: > 0 } path)
                {
                    yield return path;
                }
            }
        }
    }

    private void OnDisconnected(string reason)
    {
        foreach (DelegatedTask task in _tasks.Values)
        {
            task.Finish(TaskState.Failed, null, reason);
        }

        _sessions.Clear();
    }

    private sealed class Session(string id, string workingDirectory, JsonObject info)
    {
        public string Id { get; } = id;

        public string WorkingDirectory { get; } = workingDirectory;

        public JsonObject Info { get; } = info;

        public PermissionLevel? Permission { get; set; }

        public string? Model { get; set; }

        public string? Thinking { get; set; }

        public DelegatedTask? Current { get; set; }
    }
}
