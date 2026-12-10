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
    public IReadOnlyList<StoredSession> RecentSessions(int count) => _store.Recent(count, Environment.CurrentDirectory);

    /// <summary>Starts a task in a new session, as a follow-up turn of a session, or in a fork of a session.</summary>
    /// <param name="request">The task.</param>
    /// <param name="cancellationToken">A token that abandons the start before the prompt is sent.</param>
    /// <returns>The running task.</returns>
    /// <exception cref="TaskRequestException">The request doesn't describe a valid task.</exception>
    public async Task<DelegatedTask> StartAsync(TaskRequest request, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _sweeping, 1) == 0)
        {
            _ = Task.Run(CloseIdleSessionsAsync, CancellationToken.None);
        }

        if (request.SessionId is null)
        {
            return await StartCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }

        await _followUpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _followUpGate.Release();
        }
    }

    // 1 while a sweep of the idle sessions runs or waits, so that the calls don't queue one sweep each.
    private int _sweeping;

    private async Task<DelegatedTask> StartCoreAsync(TaskRequest request, CancellationToken cancellationToken)
    {
        Session session;
        List<string> notes = [];
        string text = request.Prompt;
        string? model = request.Model;
        string? thinking = request.Thinking;

        // What the session used before, selected again without a remark if the agent no longer offers it.
        bool quietModel = false, quietThinking = false;
        List<string> attached = [];
        List<JsonObject> attachments;

        if (request.SessionId is { } sessionId)
        {
            if (request.Worktree)
            {
                throw new TaskRequestException("worktree applies to a new session. Omit sessionId, or omit worktree to continue the session where it is.");
            }

            bool resumed = false;
            if (!_sessions.TryGetValue(sessionId, out session!))
            {
                session = await ResumeAsync(sessionId, request.Permission is not null, notes, cancellationToken).ConfigureAwait(false);
                resumed = true;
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
                cancellationToken.ThrowIfCancellationRequested();
                if (!turn.IsCompleted)
                {
                    throw new TaskRequestException($"Session '{sessionId}' is still stopping its previous task. Try again in a few seconds, or omit sessionId to start a new conversation.");
                }
            }

            IReadOnlyList<string> readable = session.AdditionalDirectories;
            if (request.AdditionalDirectories is { } wanted)
            {
                readable = ResolveAdditional(wanted, session.WorkingDirectory);
                if (!request.Fork && !SameList(readable, session.AdditionalDirectories))
                {
                    throw new TaskRequestException("additionalDirectories applies when a session starts. To give this conversation other directories, pass fork: true with them, or omit sessionId to start a new conversation.");
                }
            }

            // Check the rest of the request before the fork exists and before the session changes, so that a
            // refused request leaves the session as it was.
            PermissionLevel next = request.Permission ?? session.Permission ?? _settings.DefaultPermission;
            ResolveCommands(request.AllowCommands ?? [], next, []);
            attachments = Attachments.Build(request, session.WorkingDirectory, readable, next, _client.AcceptsImages, _client.AcceptsEmbeddedContext, attached);

            if (request.Fork)
            {
                session = await ForkAsync(session, readable, notes, cancellationToken).ConfigureAwait(false);
                resumed = true;
            }

            // A resumed or forked session starts with the agent's defaults, so select again what the
            // session used, unless the call gives something else.
            if (resumed || session.SelectAgain)
            {
                quietModel = model is null;
                quietThinking = thinking is null;
                model ??= session.Model;
                thinking ??= session.Thinking;
            }
        }
        else
        {
            if (request.Fork)
            {
                throw new TaskRequestException("fork needs the sessionId of the session to branch from.");
            }

            string directory = ResolveDirectory(request.WorkingDirectory);
            PermissionLevel initial = request.Permission ?? _settings.DefaultPermission;
            IReadOnlyList<string> directories = ResolveAdditional(request.AdditionalDirectories ?? [], directory);
            WorktreeInfo? worktree = null;
            if (request.Worktree && initial == PermissionLevel.ReadOnly)
            {
                throw new TaskRequestException("worktree needs the accept-edits or full-access level, because a read-only task changes no files.");
            }

            // Check everything that can be wrong with the request before the session and the worktree
            // exist, so that a refused request leaves nothing behind. The attachments are read from the
            // folder that the caller named, also when the task then works in a worktree.
            ResolveCommands(request.AllowCommands ?? [], initial, []);
            await _client.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            attachments = Attachments.Build(request, directory, directories, initial, _client.AcceptsImages, _client.AcceptsEmbeddedContext, attached);

            if (request.Worktree)
            {

                worktree = await Worktree.CreateAsync(directory, _settings.StateDirectory, cancellationToken).ConfigureAwait(false);
                directory = worktree.WorkingDirectory;
            }

            JsonObject info;
            try
            {
                info = await _client.NewSessionAsync(directory, PermissionPolicy.Instructions(initial), directories, cancellationToken).ConfigureAwait(false);
            }
            catch when (worktree is not null)
            {
                // Without a session, nothing would ever use the worktree.
                await Worktree.RemoveAsync(worktree).ConfigureAwait(false);
                throw;
            }

            session = new Session(info.Str("sessionId")!, directory, info) { AdditionalDirectories = directories, Worktree = worktree };
            _sessions[session.Id] = session;
            Remember(info);
            model ??= _settings.DefaultModel;
            thinking ??= _settings.DefaultThinking;

            // The agent can run commands in a different root than the session directory, so state it in the prompt.
            text = $"Working directory for this task: {directory}\n\n{request.Prompt}";
            if (worktree is not null)
            {
                notes.Add($"Gemini works in a git worktree of its own, at {worktree.Path}, on the new branch {worktree.Branch}, so the user's checkout stays as it is. "
                    + (worktree.Dirty ? "The repository has uncommitted changes, which the worktree doesn't hold: it starts from the last commit. " : "")
                    + $"To see the result: git -C \"{worktree.Path}\" status, and git -C \"{worktree.Path}\" diff HEAD. To take it: commit there and merge the branch, or apply the diff. "
                    + $"To discard it: git worktree remove --force \"{worktree.Path}\", then git branch -D {worktree.Branch}.");
            }
        }

        if (model is not null)
        {
            try
            {
                string? selected = await _client.SelectModelAsync(session.Id, session.Info, model, cancellationToken).ConfigureAwait(false);
                if (selected is not null)
                {
                    session.Model = selected;
                }
                else if (!quietModel)
                {
                    notes.Add($"Model '{model}' isn't available, so the agent's current model was used. Available models: {Shorten(AcpClient.DescribeModels(session.Info))}.");
                }
            }
            catch (JsonRpcException ex)
            {
                if (!quietModel)
                {
                    notes.Add($"The agent rejected model '{model}' ({ex.Message}), so its current model was used.");
                }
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
                    if (!quietThinking)
                    {
                        notes.Add(levels.Count == 0
                            ? $"The agent doesn't offer a thinking level, so '{thinking}' was ignored."
                            : $"Thinking level '{thinking}' isn't available, so the current level was used. Available levels: {string.Join(", ", levels)}.");
                    }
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
                if (!quietThinking)
                {
                    notes.Add($"The agent rejected thinking level '{thinking}' ({ex.Message}), so its current level was used.");
                }
            }
        }

        session.SelectAgain = false;
        session.Permission = request.Permission ?? session.Permission ?? _settings.DefaultPermission;
        if (request.AllowCommands is { } commands)
        {
            session.AllowCommands = ResolveCommands(commands, session.Permission.Value, notes);
        }
        else if (session.Permission != PermissionLevel.AcceptEdits)
        {
            session.AllowCommands = [];
        }

        if (_settings.AgentDataDirectory is null && session.Permission != PermissionLevel.FullAccess)
        {
            notes.Add($"Permission enforcement is off. {Settings.EnforcementOffReason}");
        }

        // State the level in every prompt as well: a follow-up can change the level of a session, and
        // agents other than Antigravity don't take system instructions.
        text = $"{PermissionPolicy.Instructions(session.Permission.Value, session.AdditionalDirectories, session.AllowCommands, request.AskUser)}\n\n{text}";
        var blocks = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (JsonObject attachment in attachments)
        {
            blocks.Add((JsonNode)attachment);
        }

        var task = new DelegatedTask
        {
            Id = $"task-{Interlocked.Increment(ref _nextTask)}",
            SessionId = session.Id,
            Title = string.IsNullOrWhiteSpace(request.Title) ? Summarize(request.Prompt) : request.Title.Trim(),
            WorkingDirectory = session.WorkingDirectory,
            Permission = session.Permission.Value,
            Model = session.Model,
            Thinking = session.Thinking,
            AdditionalDirectories = session.AdditionalDirectories,
            AllowCommands = session.AllowCommands,
            Attachments = attached,
            Worktree = session.Worktree,
            AsksUser = request.AskUser && session.Permission != PermissionLevel.FullAccess,
            ViolationHandler = OnViolation,
        };

        foreach (string note in notes)
        {
            task.AddNote(note);
        }

        session.Title ??= task.Title;
        session.TaskCount++;
        session.LastUsed = DateTime.UtcNow;
        _store.Save(new StoredSession(session.Id, session.WorkingDirectory, session.Permission.Value, session.Model, session.Thinking)
        {
            Title = Secrets.Redact(session.Title),
            LastUsed = session.LastUsed,
            Tasks = session.TaskCount,
            AdditionalDirectories = session.AdditionalDirectories,
            ForkedFrom = session.ForkedFrom,
            Worktree = session.Worktree,
        });

        _tasks[task.Id] = task;
        session.Current = task;
        session.Turn = Task.Run(() => RunAsync(task, session, blocks));
        Prune();
        return task;
    }

    private void Remember(JsonObject info)
    {
        KnownModels = AcpClient.DescribeModels(info);
        KnownThinkingLevels = AcpClient.DescribeThinkingLevels(info);
        KnownTier = AcpClient.DescribeTier(info) ?? KnownTier;
    }

    /// <summary>Gets the name of the user's plan, if the agent reported one.</summary>
    public string? KnownTier { get; private set; }

    /// <summary>Learns the models and the thinking levels from a session that it creates and closes, without ever starting a sign-in.</summary>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns><see langword="null"/> on success or when there is nothing to learn, and otherwise why the agent refused.</returns>
    /// <remarks>The server only does this for an agent that can close a session, so that the probe leaves nothing behind.</remarks>
    public async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        if (KnownModels.Count > 0 || !_client.CanCloseSessions)
        {
            return null;
        }

        try
        {
            JsonObject info = await _client.ProbeSessionAsync(Environment.CurrentDirectory, cancellationToken).ConfigureAwait(false);
            Remember(info);
            if (info.Str("sessionId") is { } id)
            {
                await _client.CloseSessionAsync(id).ConfigureAwait(false);
            }

            return null;
        }
        catch (JsonRpcException ex)
        {
            return AcpClient.IsAuthenticationError(ex.Code, ex.Message) ? "not signed in" : ex.Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException)
        {
            return ex.Message;
        }
    }

    // Releases the sessions that no task used for a while. A follow-up resumes them from the list on disk.
    private async Task CloseIdleSessionsAsync()
    {
        if (!_client.CanCloseSessions || !_client.CanResumeSessions || _settings.StateDirectory is null)
        {
            Volatile.Write(ref _sweeping, 0);
            return;
        }

        // Follow-ups hold the same gate, so a session can't be closed while one resumes it.
        await _followUpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _sweeping, 0);
            DateTime limit = DateTime.UtcNow - _settings.SessionIdle;
            foreach (Session session in _sessions.Values.Where(s => s.LastUsed < limit && s.Current is not { State: TaskState.Running } && s.Turn is not { IsCompleted: false }).ToList())
            {
                if (_sessions.TryRemove(new KeyValuePair<string, Session>(session.Id, session)) && await _client.CloseSessionAsync(session.Id).ConfigureAwait(false))
                {
                    Log.Info($"Closed session {session.Id}, which was idle. A follow-up resumes it.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _followUpGate.Release();
        }
    }

    private async Task<Session> ForkAsync(Session parent, IReadOnlyList<string> directories, List<string> notes, CancellationToken cancellationToken)
    {
        JsonObject info;
        try
        {
            info = await _client.ForkSessionAsync(parent.Id, parent.WorkingDirectory, directories, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            throw new TaskRequestException("This agent can't fork sessions. Omit fork to continue the session, or omit sessionId to start a new conversation.");
        }
        catch (JsonRpcException ex)
        {
            throw new TaskRequestException($"The agent couldn't fork session '{parent.Id}' ({ex.Message}). Omit fork to continue the session, or omit sessionId to start a new conversation.");
        }

        // The fork answers with the options of the new session, or with nothing but its identifier.
        var session = new Session(info.Str("sessionId")!, parent.WorkingDirectory, info.ContainsKey("configOptions") || info.ContainsKey("models") ? info : parent.Info)
        {
            Permission = parent.Permission,
            Model = parent.Model,
            Thinking = parent.Thinking,
            AdditionalDirectories = directories,
            AllowCommands = parent.AllowCommands,
            Worktree = parent.Worktree,
            ForkedFrom = parent.Id,
            SelectAgain = true,
        };
        _sessions[session.Id] = session;
        notes.Add($"This task runs in a new session that branches from session {parent.Id}. Gemini keeps what it learned there, and session {parent.Id} stays as it was.");
        Log.Info($"Forked session {parent.Id} into {session.Id}.");
        return session;
    }

    private static bool SameList(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Count == b.Count && a.All(item => b.Contains(item, PathNames));

    // Linux tells folder names apart by case, and Windows and the usual macOS volume don't.
    private static StringComparer PathNames => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The most directories that a task can add to its working directory.</summary>
    public const int MaxAdditionalDirectories = 8;

    /// <summary>Checks the directories that a task adds to its working directory.</summary>
    /// <remarks>
    /// A directory that would open the whole disk, the home directory, or the agent's own files defeats the
    /// purpose of the levels below full-access, so the server refuses it.
    /// </remarks>
    private static IReadOnlyList<string> ResolveAdditional(IReadOnlyList<string> given, string workingDirectory)
    {
        if (given.Count > MaxAdditionalDirectories)
        {
            throw new TaskRequestException($"A task takes at most {MaxAdditionalDirectories} additional directories, and this one has {given.Count}.");
        }

        List<string> result = [];
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string item in given)
        {
            // A network or device path, such as \\server\share or \\?\C:\, doesn't compare like a local folder.
            if (item.Trim().Replace('\\', '/').StartsWith("//", StringComparison.Ordinal))
            {
                throw new TaskRequestException($"The additional directory '{item}' must be a folder on a local drive, written without a \\\\ prefix.");
            }

            string directory, real;
            try
            {
                directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Trim()));
                real = Directory.Exists(directory) ? Path.TrimEndingDirectorySeparator(PermissionPolicy.RealPath(directory)) : directory;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                throw new TaskRequestException($"The additional directory '{item}' isn't a valid path.");
            }

            if (!Path.IsPathFullyQualified(item.Trim()))
            {
                throw new TaskRequestException($"The additional directory '{item}' must be an absolute path.");
            }

            if (!Directory.Exists(directory))
            {
                throw new TaskRequestException($"The additional directory '{directory}' doesn't exist.");
            }

            // A link can name a broad folder under a narrow name, so the place that it leads to counts too.
            if (new[] { directory, real }.Any(folder => Path.GetPathRoot(folder) == folder || Path.GetDirectoryName(folder) is null
                || folder.Replace('\\', '/').StartsWith("//", StringComparison.Ordinal)
                || (home.Length > 0 && PermissionPolicy.IsInside(home, folder))
                || (Acp.AgentProcess.GeminiHome() is { } gemini && (PermissionPolicy.IsInside(folder, gemini) || PermissionPolicy.IsInside(gemini, folder)))))
            {
                throw new TaskRequestException($"The additional directory '{directory}' is too broad: it is a drive, the home directory or a folder above it, or Antigravity's own folder. Name the project folder that the task needs.");
            }

            if (!PermissionPolicy.IsInside(directory, workingDirectory) && !result.Contains(directory, PathNames))
            {
                result.Add(directory);
            }
        }

        return result;
    }

    /// <summary>The most command lines that the user can approve for a task.</summary>
    public const int MaxAllowedCommands = 10;

    private static IReadOnlyList<string> ResolveCommands(IReadOnlyList<string> given, PermissionLevel permission, List<string> notes)
    {
        List<string> result = [.. given.Select(PermissionPolicy.NormalizeCommand).Where(command => command.Length > 0).Distinct(StringComparer.Ordinal)];
        if (result.Count == 0)
        {
            return [];
        }

        if (permission == PermissionLevel.ReadOnly)
        {
            throw new TaskRequestException("allowCommands needs the accept-edits level: a build or a test run writes files, which read-only doesn't allow. Use accept-edits if the user agrees, or omit allowCommands.");
        }

        if (permission == PermissionLevel.FullAccess)
        {
            notes.Add("allowCommands has no effect at the full-access level, which already runs any command.");
            return [];
        }

        if (result.Count > MaxAllowedCommands)
        {
            throw new TaskRequestException($"A task takes at most {MaxAllowedCommands} approved commands, and this one has {result.Count}.");
        }

        foreach (string command in result)
        {
            // The line must mean the same in every shell, so nothing in it can chain, redirect, or substitute,
            // and no character can pass for a space or a quote without being one.
            if (command.Length > 300 || command.Contains("$(", StringComparison.Ordinal)
                || command.Any(c => char.IsControl(c) || c is '`' or ';' or '|' or '&' or '<' or '>' or '{' or '}' or '\u2018' or '\u2019' or '\u201C' or '\u201D'
                    || (c != ' ' && (char.IsSeparator(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))))
            {
                throw new TaskRequestException($"The approved command '{command}' must be one plain command line of at most 300 characters, without ;, |, &, <, >, braces, $(, backticks, or typographic quotes and spaces.");
            }
        }

        return result;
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

        // The list of sessions is a file on disk, so its directories pass the same check as a caller's.
        IReadOnlyList<string> directories;
        try
        {
            directories = ResolveAdditional(stored.AdditionalDirectories, stored.WorkingDirectory);
        }
        catch (TaskRequestException ex)
        {
            throw new TaskRequestException($"Session '{sessionId}' can't continue: {ex.Message} Omit sessionId to start a new conversation.");
        }

        JsonObject info;
        try
        {
            info = await _client.ResumeSessionAsync(stored.Id, stored.WorkingDirectory, directories, cancellationToken).ConfigureAwait(false);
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
            notes.Add($"The session last ran at the '{Settings.PermissionName(stored.Permission)}' level. A session that the server resumes continues at the default '{Settings.PermissionName(level)}' level, unless the call gives a permission.");
        }

        var session = new Session(stored.Id, stored.WorkingDirectory, info)
        {
            Permission = level,
            Model = stored.Model,
            Thinking = stored.Thinking,
            Title = stored.Title,
            TaskCount = stored.Tasks,
            AdditionalDirectories = directories,
            ForkedFrom = stored.ForkedFrom,

            // The list of sessions is a file on disk, so the worktree counts only where the session works in it.
            Worktree = stored.Worktree is { } worktree && PermissionPolicy.IsInside(stored.WorkingDirectory, worktree.Path)
                && PermissionPolicy.IsInside(worktree.Path, Path.Combine(_settings.StateDirectory ?? Path.Combine(Path.GetTempPath(), "gemini-sidekick"), "worktrees")) && Directory.Exists(worktree.Path) ? worktree : null,
            SelectAgain = true,
        };
        session = _sessions.GetOrAdd(session.Id, session);
        Remember(info);
        notes.Add("Gemini Sidekick resumed this session, which started before a restart or was released after a time without use. Gemini keeps the conversation so far.");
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

    private async Task RunAsync(DelegatedTask task, Session session, JsonArray prompt)
    {
        JsonArray blocks = prompt;
        double inputTokens = 0, outputTokens = 0;
        int usageTurns = 0;

        // The usage note goes in with the final state, because a waiting caller renders the task right away.
        async Task FinishAsync(TaskState state, string? stopReason, string? error)
        {
            if (session.Worktree is { } worktree && await Worktree.ChangesAsync(worktree).ConfigureAwait(false) is { } changes)
            {
                task.AddNote(changes.Count == 0
                    ? $"The worktree {worktree.Path} has no changes."
                    : $"Changes in the worktree {worktree.Path} (git status --short): {string.Join("; ", changes.Take(30))}{(changes.Count > 30 ? $"; and {changes.Count - 30} more" : "")}.");
            }

            session.LastUsed = DateTime.UtcNow;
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
                JsonObject outcome = await _client.PromptAsync(task.SessionId, blocks, CancellationToken.None).ConfigureAwait(false);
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
                        blocks = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ContinuationPrompt(task, final: task.Resumes == MaxResumes) });
                        continue;
                    }

                    if (task.CancelRequested)
                    {
                        // The caller cancelled the task while the agent was ending the turn.
                        await FinishAsync(task.HasViolation ? TaskState.Failed : TaskState.Cancelled, "cancelled", null).ConfigureAwait(false);
                        break;
                    }

                    state = TaskState.Failed;
                    error = (task.Resumes == 0
                            ? "Gemini stopped after the denied operation and didn't finish the task. "
                            : $"Gemini stopped after a denied operation again, after the server had asked it {task.Resumes} times to continue without such operations, so the task is incomplete. ")
                        + $"To continue, call gemini_delegate with sessionId \"{task.SessionId}\" and ask Gemini to finish without those operations: the session keeps what Gemini already read. "
                        + "Or rephrase the task so that it fits the permission level, or raise the level if the user agrees.";
                }

                await FinishAsync(state, stopReason, error).ConfigureAwait(false);
                break;
            }
        }
        catch (JsonRpcException ex)
        {
            await FinishAsync(TaskState.Failed, null, $"The agent returned an error: {ex.Message} (code {ex.Code}).").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            await FinishAsync(TaskState.Failed, null, ex.Message).ConfigureAwait(false);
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
                .Append(PermissionPolicy.Instructions(task.Permission, task.AdditionalDirectories, task.AllowCommands));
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

    private async Task<string?> OnPermissionRequest(string sessionId, JsonObject request)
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
        string[] knownPaths = task.PathsOf(known);
        string title = request.Str("title") ?? toolCall.Str("title") ?? known?.Title ?? subject.Str("command") ?? "Unnamed operation";

        // The kind comes from the title as the agent wrote it, before the paths in it are shortened.
        string kind = subject.Str("type") == "command" ? "execute" : PermissionPolicy.Classify(toolCall, title);
        title = DelegatedTask.TidyTitle(title, RequestedPaths(toolCall).Concat(knownPaths), task.WorkingDirectory);
        if (kind == "other" && known is not null)
        {
            kind = known.Kind;
        }

        // The agent explores with the shell, so a command that only reads is allowed at every level.
        string? commandLine = toolCall.Obj("rawInput").Str("CommandLine") ?? toolCall.Obj("args").Str("CommandLine")
            ?? toolCall.Obj("rawInput").Str("command_line") ?? toolCall.Obj("rawInput").Str("command") ?? subject.Str("command")
            ?? known?.CommandLine;
        bool allow = PermissionPolicy.Allows(task.Permission, kind);
        string? reason = null;
        if (!allow && kind == "execute")
        {
            // The agent can ask to run a command in another folder. The checks assume the working directory
            // of the task or a folder below it, and an approved command runs only where the user approved it.
            string? folder = new[] { toolCall.Obj("rawInput"), toolCall.Obj("args") }
                .Select(input => input.Str("Cwd") ?? input.Str("cwd") ?? input.Str("WorkingDirectory") ?? input.Str("workdir"))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? subject.Str("cwd") ?? known?.Folder;
            bool below = folder is null || PermissionPolicy.IsInside(folder, task.WorkingDirectory);
            bool same = folder is null || (below && PermissionPolicy.IsInside(task.WorkingDirectory, folder));
            CommandVerdict verdict = commandLine is null
                ? CommandVerdict.Rejected("the server didn't receive the command line, so it can't tell whether the command only reads")
                : !below
                    ? CommandVerdict.Rejected($"the command would run in '{folder}', which is outside the working directory. Run it in the working directory, and name other files with absolute paths", outside: true)
                    : PermissionPolicy.CheckCommand(commandLine, task.WorkingDirectory, task.AdditionalDirectories);
            allow = verdict.Allowed;
            reason = verdict.Reason;

            // A command that the user approved for the task runs as it is, and only as it is.
            if (!allow && commandLine is not null && same && task.Permission == PermissionLevel.AcceptEdits
                && task.AllowCommands.Contains(PermissionPolicy.NormalizeCommand(commandLine), StringComparer.Ordinal))
            {
                allow = true;
                reason = null;
            }
            else if (!allow && task.AllowCommands.Count > 0)
            {
                reason += $". The commands approved for this task run only exactly as written: {string.Join("; ", task.AllowCommands)}";
            }
            else if (verdict.OutsideWorkingDirectory)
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
            && RequestedPaths(toolCall).Concat(knownPaths).FirstOrDefault(path => !task.CanRead(path)) is { } outside)
        {
            allow = false;
            reason = $"the path '{outside}' is outside the working directory, and only the full-access level reads there";
            task.AddNote(OutsideNote);
        }

        // Accept-edits changes files only inside the working directory.
        if (allow && task.Permission == PermissionLevel.AcceptEdits && kind is "edit" or "delete" or "move"
            && RequestedPaths(toolCall).Concat(knownPaths).FirstOrDefault(path => !PermissionPolicy.IsInside(path, task.WorkingDirectory) && !DelegatedTask.IsAgentPrivatePath(path, write: true)) is { } target)
        {
            allow = false;
            reason = $"the path '{target}' is outside the working directory, and only the full-access level changes files there";
        }

        // git runs the programs that its configuration and its hooks name.
        if (allow && task.Permission == PermissionLevel.AcceptEdits && kind is "edit" or "delete" or "move"
            && RequestedPaths(toolCall).Concat(knownPaths).FirstOrDefault(PermissionPolicy.IsGitInternal) is { } internalFile)
        {
            allow = false;
            reason = $"the path '{internalFile}' is one of git's own files, and only the full-access level changes them";
        }

        // With the user's consent to be asked, a denial becomes a question, and the user decides this one operation.
        if (!allow && task.AsksUser)
        {
            List<string> targets = [.. RequestedPaths(toolCall).Concat(knownPaths).Distinct(StringComparer.OrdinalIgnoreCase).Take(5)];
            string wanted = commandLine is not null
                ? $"run the command `{commandLine}`"
                : $"{DescribeRequest(kind)}: {title}{(targets.Count == 0 ? "" : $" ({string.Join(", ", targets)})")}";
            bool? answer = await task.AskUserAsync(
                $"Gemini asks to {wanted}\n\nThe '{Settings.PermissionName(task.Permission)}' permission level of the task \"{task.Title}\" doesn't allow it: {reason}.\n\nAllow it this once?",
                _settings.AskUserWait).ConfigureAwait(false);
            if (answer == true)
            {
                allow = true;
                reason = null;
                task.AddNote($"The user allowed an operation beyond the '{Settings.PermissionName(task.Permission)}' level: [{kind}] {title}");
            }
            else if (answer == false)
            {
                reason = "the user was asked and denied it";
            }
        }

        task.RecordPermission(toolCallId, title, kind, allow, reason);
        Log.Info($"{task.Id}: {(allow ? "allowed" : "denied")} [{kind}] {title}{(reason is null ? "" : $" ({reason})")}");
        return PermissionPolicy.SelectOption(options, allow);
    }

    private const string OutsideNote = "Gemini asked to read a file outside the working directory, which only the full-access level allows. "
        + "To let it read there, use that folder as cwd or delegate with full-access.";

    private static string DescribeRequest(string kind) => kind switch
    {
        "edit" => "change a file",
        "delete" => "delete a file",
        "move" => "move a file",
        "read" or "search" => "read outside the working directory",
        "fetch" => "fetch a web page",
        _ => "do this",
    };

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
        public string? Title { get; set; }

        public int TaskCount { get; set; }

        public DateTime LastUsed { get; set; } = DateTime.UtcNow;

        public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];

        public IReadOnlyList<string> AllowCommands { get; set; } = [];

        public WorktreeInfo? Worktree { get; init; }

        public string? ForkedFrom { get; init; }

        /// <summary>
        /// Gets or sets a value indicating whether the agent runs the session with its default model and
        /// thinking level, because the server resumed or forked it and selected nothing since.
        /// </summary>
        public bool SelectAgain { get; set; }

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
