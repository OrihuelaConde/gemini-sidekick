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
    private readonly SessionStore _store;

    // Follow-ups run one at a time, so that two calls can't both find a session free and start a turn in it.
    private readonly SemaphoreSlim _followUpGate = new(1, 1);
    private int _nextTask;

    /// <summary>Initializes a new instance of the <see cref="TaskManager"/> class.</summary>
    /// <param name="client">The ACP client that reaches the agent.</param>
    /// <param name="settings">The process-wide configuration.</param>
    public TaskManager(AcpClient client, Settings settings)
    {
        _client = client;
        _settings = settings;
        _store = new SessionStore(settings.StateDirectory);
        DelegatedTask.AgentDataDirectory = settings.AgentDataDirectory;
        client.UpdateHandler = OnUpdate;
        client.PermissionHandler = OnPermissionRequest;
        client.DisconnectedHandler = OnDisconnected;
    }

    /// <summary>Gets every task created since the server started, oldest first.</summary>
    public IEnumerable<DelegatedTask> Tasks => _tasks.Values.OrderBy(task => task.Started);

    /// <summary>Gets the models that the most recent session advertised.</summary>
    public IReadOnlyList<string> KnownModels { get; private set; } = [];

    /// <summary>Gets the thinking levels that the most recent session advertised.</summary>
    public IReadOnlyList<string> KnownThinkingLevels { get; private set; } = [];

    /// <summary>Lists the most recent sessions that a follow-up can continue, also after a restart.</summary>
    /// <param name="count">The most sessions to return.</param>
    /// <returns>The sessions, most recent first.</returns>
    public IReadOnlyList<StoredSession> RecentSessions(int count) => _store.Recent(count);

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
        if (sessionId is null)
        {
            return await StartCoreAsync(prompt, title, workingDirectory, null, permission, model, thinking, cancellationToken).ConfigureAwait(false);
        }

        await _followUpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(prompt, title, workingDirectory, sessionId, permission, model, thinking, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _followUpGate.Release();
        }
    }

    private async Task<DelegatedTask> StartCoreAsync(string prompt, string? title, string? workingDirectory, string? sessionId, PermissionLevel? permission, string? model, string? thinking, CancellationToken cancellationToken)
    {
        Session session;
        List<string> notes = [];
        string text = prompt;
        model ??= sessionId is null ? _settings.DefaultModel : null;

        if (sessionId is not null)
        {
            if (!_sessions.TryGetValue(sessionId, out session!))
            {
                session = await ResumeAsync(sessionId, permission is not null, notes, cancellationToken).ConfigureAwait(false);
            }

            if (session.Current is { State: TaskState.Running } running)
            {
                throw new TaskRequestException($"Session '{sessionId}' is busy with task {running.Id}. Wait for it with gemini_task_status or stop it with gemini_task_cancel.");
            }

            // A task that was cancelled by force can leave its turn running in the agent. A new turn in the
            // same session would mix with it, so wait for the old one to end.
            if (session.Turn is { IsCompleted: false } turn)
            {
                await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false);
                if (!turn.IsCompleted)
                {
                    throw new TaskRequestException($"Session '{sessionId}' is still stopping its previous task. Try again in a few seconds, or omit sessionId to start a new conversation.");
                }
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
            KnownThinkingLevels = AcpClient.DescribeThinkingLevels(info);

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
        _store.Save(new StoredSession(session.Id, session.WorkingDirectory, session.Permission.Value, session.Model, session.Thinking));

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
        session.Turn = Task.Run(() => RunAsync(task, text));
        Prune();
        return task;
    }

    /// <summary>The number of tasks that the server keeps. Beyond it, the oldest finished tasks are forgotten.</summary>
    public const int MaxTasks = 200;

    private void Prune()
    {
        if (_tasks.Count <= MaxTasks)
        {
            return;
        }

        foreach (DelegatedTask old in Tasks.Where(task => task.State != TaskState.Running).Take(_tasks.Count - MaxTasks).ToList())
        {
            _tasks.TryRemove(old.Id, out _);
        }
    }

    /// <summary>Finds a task by its identifier, if the server still keeps it.</summary>
    /// <param name="taskId">The task identifier.</param>
    /// <returns>The task, or <see langword="null"/>.</returns>
    public DelegatedTask? Find(string taskId) => _tasks.GetValueOrDefault(taskId);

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

        task.RequestCancel();
        await StopTurnAsync(task).ConfigureAwait(false);

        // An agent that ignores the cancellation must not keep the task open forever.
        task.Finish(TaskState.Cancelled, "cancelled", null);
    }

    /// <summary>Resumes a session that the server started before the server or the agent restarted.</summary>
    private async Task<Session> ResumeAsync(string sessionId, bool permissionGiven, List<string> notes, CancellationToken cancellationToken)
    {
        if (_store.Find(sessionId) is not { } stored)
        {
            throw new TaskRequestException($"Unknown sessionId '{sessionId}'. Gemini Sidekick continues only sessions that it started. Omit sessionId to start a new conversation.");
        }

        JsonObject info;
        try
        {
            info = await _client.ResumeSessionAsync(stored.Id, stored.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            throw new TaskRequestException($"Session '{sessionId}' ended when the server or the agent restarted, and this agent can't resume sessions. Omit sessionId to start a new conversation.");
        }
        catch (JsonRpcException ex) when (ex.Code != JsonRpcException.MethodNotFound)
        {
            throw new TaskRequestException($"The agent couldn't resume session '{sessionId}' ({ex.Message}). Omit sessionId to start a new conversation.");
        }
        catch (JsonRpcException)
        {
            throw new TaskRequestException($"Session '{sessionId}' ended when the server or the agent restarted, and this agent can't resume sessions. Omit sessionId to start a new conversation.");
        }

        // The list of sessions is a file on disk. A level above the default comes only from the caller.
        PermissionLevel level = stored.Permission <= _settings.DefaultPermission ? stored.Permission : _settings.DefaultPermission;
        if (level != stored.Permission && !permissionGiven)
        {
            notes.Add($"The session last ran at the '{Settings.PermissionName(stored.Permission)}' level. After a restart it continues at the default '{Settings.PermissionName(level)}' level, unless the call gives a permission.");
        }

        var session = new Session(stored.Id, stored.WorkingDirectory, info)
        {
            Permission = level,
            Model = stored.Model,
            Thinking = stored.Thinking,
        };
        session = _sessions.GetOrAdd(session.Id, session);
        KnownModels = AcpClient.DescribeModels(info);
            KnownThinkingLevels = AcpClient.DescribeThinkingLevels(info);
        notes.Add("Gemini Sidekick resumed this session, which started before the server or the agent restarted. Gemini keeps the conversation so far.");
        Log.Info($"Resumed session {session.Id} in {session.WorkingDirectory}.");
        return session;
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
        task.RequestCancel();
        _ = Task.Run(async () =>
        {
            await StopTurnAsync(task).ConfigureAwait(false);
            task.Finish(TaskState.Failed, "cancelled", null);
        });
    }

    /// <summary>Asks the agent to stop the turn of a task, and waits up to 10 seconds for the task to end.</summary>
    /// <remarks>
    /// The request is repeated every 2 seconds, because the server can send the prompt of a resumed turn right
    /// after the first request, which then reaches an idle session.
    /// </remarks>
    private async Task StopTurnAsync(DelegatedTask task)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (task.State == TaskState.Running && DateTime.UtcNow < deadline)
        {
            await _client.CancelAsync(task.SessionId).ConfigureAwait(false);
            await Task.WhenAny(task.Completion, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }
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

    /// <summary>
    /// The number of times that the server resumes a turn that the agent ended on a denied operation. The last
    /// time, the server asks for the final answer instead of more work.
    /// </summary>
    public const int MaxResumes = 3;

    private async Task RunAsync(DelegatedTask task, string text)
    {
        double inputTokens = 0, outputTokens = 0;
        int usageTurns = 0;

        // The usage note goes in with the final state, because a waiting caller renders the task right away.
        void Finish(TaskState state, string? stopReason, string? error)
        {
            string? note = inputTokens > 0 || outputTokens > 0
                ? $"Token usage: {inputTokens:0} input, {outputTokens:0} output{(usageTurns > 1 ? $", in {usageTurns} turns" : "")}."
                : null;
            task.Finish(state, stopReason, error, note);
        }

        try
        {
            while (true)
            {
                task.BeginTurn();
                JsonObject outcome = await _client.PromptAsync(task.SessionId, text, CancellationToken.None).ConfigureAwait(false);
                string stopReason = outcome.Str("stopReason") ?? "end_turn";
                string? error = outcome["error"] is { } node ? node.Str("message") ?? node.ToJsonString() : null;
                TaskState state = stopReason switch
                {
                    "cancelled" => TaskState.Cancelled,
                    "error" or "refusal" => TaskState.Failed,
                    _ => TaskState.Completed,
                };
                if (outcome.Obj("usage") is { } usage)
                {
                    usageTurns++;
                    inputTokens += usage.Num("inputTokens") ?? 0;
                    outputTokens += usage.Num("outputTokens") ?? 0;
                }

                // Antigravity reports a failure of its service as the text of the answer, and ends the turn normally.
                if (state == TaskState.Completed && task.ServiceError() is { } serviceError)
                {
                    state = TaskState.Failed;
                    error = serviceError.Contains("API_KEY_INVALID", StringComparison.Ordinal) || serviceError.Contains("API key not valid", StringComparison.OrdinalIgnoreCase)
                        ? $"Antigravity's service rejected the Gemini API key: {serviceError} Check the key in GEMINI_SIDEKICK_API_KEY, or unset it to use the Google sign-in."
                        : $"Antigravity's service returned an error instead of an answer: {serviceError} Try again, or pick another model.";
                }

                // Antigravity ends the turn without a word when it is denied an operation, even in the middle of
                // the work. The server tells it why and asks it to go on, a few times.
                if (state == TaskState.Completed && task.EndedOnDenial())
                {
                    if (task.TryBeginResume(MaxResumes))
                    {
                        Log.Info($"{task.Id}: the agent stopped on a denied operation. Resuming the turn ({task.Resumes} of {MaxResumes}).");
                        text = ContinuationPrompt(task, final: task.Resumes == MaxResumes);
                        continue;
                    }

                    if (task.CancelRequested)
                    {
                        // The caller cancelled the task while the agent was ending the turn.
                        Finish(task.HasViolation ? TaskState.Failed : TaskState.Cancelled, "cancelled", null);
                        break;
                    }

                    state = TaskState.Failed;
                    error = (task.Resumes == 0
                            ? "Gemini stopped after the denied operation and didn't finish the task. "
                            : $"Gemini stopped after a denied operation again, after the server had asked it {task.Resumes} times to continue without such operations, so the task is incomplete. ")
                        + $"To continue, call gemini_delegate with sessionId \"{task.SessionId}\" and ask Gemini to finish without those operations: the session keeps what Gemini already read. "
                        + "Or rephrase the task so that it fits the permission level, or raise the level if the user agrees.";
                }

                Finish(state, stopReason, error);
                break;
            }
        }
        catch (JsonRpcException ex)
        {
            Finish(TaskState.Failed, null, $"The agent returned an error: {ex.Message} (code {ex.Code}).");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Finish(TaskState.Failed, null, ex.Message);
        }
    }

    /// <summary>Writes the prompt that resumes a turn that the agent ended on a denied operation.</summary>
    /// <param name="task">The task, with the denials of the turn that ended.</param>
    /// <param name="final">Whether to ask for the final answer instead of more work.</param>
    /// <returns>The prompt.</returns>
    private static string ContinuationPrompt(DelegatedTask task, bool final)
    {
        var text = new System.Text.StringBuilder();
        string level = Settings.PermissionName(task.Permission);
        List<(string Title, string? Reason)> denials = [.. task.DenialsThisTurn().TakeLast(5)];
        text.AppendLine($"The server that runs this task denied the following {(denials.Count == 1 ? "operation" : "operations")} because of the task's '{level}' permission level:");
        foreach ((string title, string? reason) in denials)
        {
            text.AppendLine($"- {title}{(reason is null ? "" : $": {reason}")}.");
        }

        text.AppendLine();
        if (final)
        {
            text.Append("This happened several times in a row. Don't run any more commands. Write your final answer now, with what you have found so far, and say what you couldn't check and why.");
        }
        else
        {
            text.Append("The task isn't over. Continue it without that operation: use a form that the permission level accepts, or another way to get the same information, ")
                .Append("and if there is none, describe what you would have done. When you're done, write your final answer.")
                .AppendLine().AppendLine()
                .Append(PermissionPolicy.Instructions(task.Permission));
        }

        return text.ToString();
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
        bool allow = PermissionPolicy.Allows(task.Permission, kind);
        string? reason = null;
        if (!allow && kind == "execute")
        {
            CommandVerdict verdict = commandLine is null
                ? CommandVerdict.Rejected("the server didn't receive the command line, so it can't tell whether the command only reads")
                : PermissionPolicy.CheckCommand(commandLine, task.WorkingDirectory);
            allow = verdict.Allowed;
            reason = verdict.Reason;
            if (verdict.OutsideWorkingDirectory)
            {
                task.AddNote(OutsideNote);
            }
        }
        else if (!allow)
        {
            reason = $"the '{Settings.PermissionName(task.Permission)}' level doesn't allow {DescribeKind(kind)}";
        }

        // What the agent reads goes to its provider, so only full-access reads outside the working directory.
        // The agent's own data directory, where it keeps its plans and the user's skills, stays readable.
        if (allow && task.Permission != PermissionLevel.FullAccess && kind is "read" or "search"
            && RequestedPaths(toolCall).Concat(known?.Paths ?? []).FirstOrDefault(path => !PermissionPolicy.IsInside(path, task.WorkingDirectory) && !DelegatedTask.IsAgentPrivatePath(path, write: false)) is { } outside)
        {
            allow = false;
            reason = $"the path '{outside}' is outside the working directory, and only the full-access level reads there";
            task.AddNote(OutsideNote);
        }

        // Accept-edits changes files only inside the working directory.
        if (allow && task.Permission == PermissionLevel.AcceptEdits && kind is "edit" or "delete" or "move"
            && RequestedPaths(toolCall).Concat(known?.Paths ?? []).FirstOrDefault(path => !PermissionPolicy.IsInside(path, task.WorkingDirectory) && !DelegatedTask.IsAgentPrivatePath(path, write: true)) is { } target)
        {
            allow = false;
            reason = $"the path '{target}' is outside the working directory, and only the full-access level changes files there";
        }

        task.RecordPermission(toolCallId, title, kind, allow, reason);
        Log.Info($"{task.Id}: {(allow ? "allowed" : "denied")} [{kind}] {title}{(reason is null ? "" : $" ({reason})")}");
        return PermissionPolicy.SelectOption(options, allow);
    }

    private const string OutsideNote = "Gemini asked to read a file outside the working directory, which only the full-access level allows. "
        + "To let it read there, use that folder as cwd or delegate with full-access.";

    private static string DescribeKind(string kind) => kind switch
    {
        "edit" => "file edits",
        "delete" => "deleting files",
        "move" => "moving files",
        "execute" => "this command",
        "fetch" => "web fetches",
        _ => "this operation",
    };

    private static IEnumerable<string> RequestedPaths(JsonObject? toolCall)
    {
        foreach (JsonNode? location in toolCall.Arr("locations") ?? [])
        {
            if ((location as JsonObject).Str("path") is { Length: > 0 } path)
            {
                yield return path;
            }
        }

        // Tools name their paths in different ways, so take every argument whose name says that it holds one,
        // also when the value is a list.
        foreach (JsonObject? input in new[] { toolCall.Obj("rawInput"), toolCall.Obj("args") })
        {
            foreach ((string key, JsonNode? value) in input ?? [])
            {
                if (!PathKeyWords.Any(word => key.Contains(word, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (JsonNode? item in value is JsonArray list ? [.. list] : (JsonNode?[])[value])
                {
                    if (item is JsonValue text && text.TryGetValue(out string? path) && path.Length > 0)
                    {
                        yield return path;
                    }
                }
            }
        }
    }

    private static readonly string[] PathKeyWords = ["path", "file", "dir", "folder", "target", "dest", "source", "uri"];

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

        /// <summary>Gets or sets the work that runs the turns of the current task in the agent.</summary>
        public Task? Turn { get; set; }
    }
}
