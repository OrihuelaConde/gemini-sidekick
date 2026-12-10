using System.Text;
using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Describes the lifecycle state of a delegated task.</summary>
public enum TaskState
{
    Running,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>Records one tool call that the agent made during a task.</summary>
public sealed class ToolCallRecord
{
    public required string Id { get; init; }

    public string Title { get; set; } = "";

    /// <summary>Gets or sets the agent's name for the tool, such as <c>write_file</c>.</summary>
    public string Name { get; set; } = "";

    public string Kind { get; set; } = "other";

    public string Status { get; set; } = "pending";

    public bool Denied { get; set; }

    /// <summary>Gets or sets a value indicating whether the server approved the call in a permission request.</summary>
    public bool Approved { get; set; }

    /// <summary>Gets or sets a value indicating whether the call ran although the permission level doesn't allow it.</summary>
    public bool Violation { get; set; }

    /// <summary>Gets or sets why the server denied the call, or <see langword="null"/> if it didn't.</summary>
    public string? DenialReason { get; set; }

    /// <summary>Gets or sets the position of the denial in the task's sequence of events.</summary>
    public long DeniedAt { get; set; }

    public List<string> Paths { get; } = [];

    /// <summary>Gets or sets the folder that the agent asked to run the command in, if it named one.</summary>
    public string? Folder { get; set; }

    /// <summary>Gets the file changes that the call reported, as the path, the text before, and the text after.</summary>
    public List<(string Path, string? OldText, string NewText)> Diffs { get; } = [];

    /// <summary>Gets or sets the command line of a shell command, if the agent reported it.</summary>
    public string? CommandLine { get; set; }
}

/// <summary>Tracks one prompt turn that Claude delegated to the agent, and collects what the agent reports.</summary>
/// <remarks>All members are safe to call from multiple threads.</remarks>
public sealed partial class DelegatedTask
{
    private const int MaxResultChars = 60_000;

    // Of a longer answer, the report keeps this much of the start. The end, where the conclusions are, gets the rest.
    private const int HeadChars = 8_000;

    // The most text of file changes that a task keeps for its diff.
    private const int MaxDiffChars = 4_000_000;
    private int _diffChars;

    private readonly Lock _gate = new();
    private readonly List<(string Key, StringBuilder Text)> _messages = [];
    private readonly Dictionary<string, ToolCallRecord> _toolCalls = [];
    private readonly List<string> _toolOrder = [];
    private readonly List<string> _notes = [];
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<string> _plan = [];
    private string _activity = "Starting";
    private DateTime? _finished;
    private long _sequence;
    private long _lastTextAt;
    private long _turnStartedAt;
    private int _turn;
    private int _resumes;
    private bool _cancelRequested;

    public required string Id { get; init; }

    public required string SessionId { get; init; }

    public required string Title { get; init; }

    public required string WorkingDirectory { get; init; }

    public required PermissionLevel Permission { get; init; }

    public string? Model { get; init; }

    /// <summary>Gets the thinking level selected for the task, if any.</summary>
    public string? Thinking { get; init; }

    /// <summary>Gets the directories that the task can read besides its working directory.</summary>
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];

    /// <summary>Gets the exact command lines that the user approved for the task.</summary>
    public IReadOnlyList<string> AllowCommands { get; init; } = [];

    /// <summary>Gets one line for each image and file that the caller attached to the task.</summary>
    public IReadOnlyList<string> Attachments { get; init; } = [];

    /// <summary>Gets a value indicating whether the task asks the user before the server denies an operation.</summary>
    public bool AsksUser { get; init; }

    /// <summary>The most questions that a task asks. The client answers no more than this many.</summary>
    public const int MaxQuestions = 16;

    private readonly Dictionary<string, (string Message, TaskCompletionSource<bool?> Answer)> _questions = [];
    private int _asked;

    /// <summary>Asks the user whether to allow one operation, and waits for the answer.</summary>
    /// <param name="message">The question.</param>
    /// <param name="wait">The longest time to wait.</param>
    /// <returns>
    /// <see langword="true"/> or <see langword="false"/> as the user answers, and <see langword="null"/> if
    /// nobody answers in time, the task ends, or the task already asked too many questions.
    /// </returns>
    public async Task<bool?> AskUserAsync(string message, TimeSpan wait)
    {
        string key;
        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (State != TaskState.Running || _cancelRequested)
            {
                return null;
            }

            if (_asked >= MaxQuestions)
            {
                if (_asked++ == MaxQuestions)
                {
                    AddNote($"Gemini Sidekick asks the user about at most {MaxQuestions} operations per task, so it denies the rest without asking.");
                }

                return null;
            }

            key = $"permission-{++_asked}";
            _questions[key] = (message, answer);
            _activity = "Waiting for the user's answer";
        }

        using var timer = new CancellationTokenSource();
        try
        {
            Task finished = await Task.WhenAny(answer.Task, Task.Delay(wait, timer.Token)).ConfigureAwait(false);
            if (finished != answer.Task)
            {
                AddNote($"Gemini Sidekick asked the user about an operation and got no answer in {FormatElapsed(wait)}, so it denied the operation.");
                return null;
            }

            return await answer.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                timer.Cancel();
                _questions.Remove(key);
                if (State == TaskState.Running && _questions.Count == 0)
                {
                    _activity = "Working";
                }
            }
        }
    }

    /// <summary>Lists the questions that wait for the user's answer.</summary>
    /// <returns>The key and the text of each question.</returns>
    public List<(string Key, string Message)> PendingQuestions()
    {
        lock (_gate)
        {
            return [.. _questions.Select(question => (question.Key, question.Value.Message))];
        }
    }

    /// <summary>Records the user's answer to a question. An unknown key has no effect.</summary>
    /// <param name="key">The key of the question.</param>
    /// <param name="allow">The answer.</param>
    public void AnswerUser(string key, bool allow)
    {
        lock (_gate)
        {
            if (_questions.TryGetValue(key, out (string Message, TaskCompletionSource<bool?> Answer) question))
            {
                question.Answer.TrySetResult(allow);
            }
        }
    }

    private void DropQuestionsLocked()
    {
        foreach ((string _, TaskCompletionSource<bool?> answer) in _questions.Values)
        {
            answer.TrySetResult(null);
        }

        _questions.Clear();
    }

    /// <summary>Gets the git worktree that the task works in, if it has one.</summary>
    public WorktreeInfo? Worktree { get; init; }

    /// <summary>Determines whether the task can read a path at its permission level.</summary>
    /// <param name="path">The path that the agent asks for.</param>
    /// <returns><see langword="true"/> at full-access, and otherwise for a path in the working directory, in an additional directory, or among the agent's own files.</returns>
    public bool CanRead(string path) =>
        Permission == PermissionLevel.FullAccess
        || PermissionPolicy.IsInside(path, WorkingDirectory)
        || AdditionalDirectories.Any(directory => IsAbsolute(path) && PermissionPolicy.IsInside(path, directory))
        || IsAgentPrivatePath(path, write: false);

    private static bool IsAbsolute(string path)
    {
        string text = NormalizePath(path.Trim());
        return text.StartsWith('/') || (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':');
    }

    /// <summary>
    /// Gets or sets the action to run, once, when the agent changes something that the permission level
    /// doesn't allow. The agent runs some tools without asking, so the server can only react.
    /// </summary>
    public Action<DelegatedTask>? ViolationHandler { get; set; }

    /// <summary>Gets a value indicating whether the agent changed something that the permission level doesn't allow.</summary>
    public bool HasViolation
    {
        get
        {
            lock (_gate)
            {
                return _toolCalls.Values.Any(call => call.Violation);
            }
        }
    }

    public DateTime Started { get; } = DateTime.UtcNow;

    /// <summary>Gets the time when the task reached a final state, or <see langword="null"/> while it runs.</summary>
    public DateTime? Finished
    {
        get
        {
            lock (_gate)
            {
                return _finished;
            }
        }
    }

    /// <summary>Gets the lifecycle state.</summary>
    public TaskState State { get; private set; } = TaskState.Running;

    /// <summary>Gets the ACP stop reason, or <see langword="null"/> while the task runs.</summary>
    public string? StopReason { get; private set; }

    /// <summary>Gets the error that ended the task, or <see langword="null"/> if there is none.</summary>
    public string? Error { get; private set; }

    /// <summary>Gets a task that completes when the delegated task reaches a final state.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Gets a one-line description of what the agent is doing.</summary>
    public string Activity
    {
        get
        {
            lock (_gate)
            {
                return _activity;
            }
        }
    }

    /// <summary>Adds a remark that the report shows to the caller, such as a model that couldn't be selected.</summary>
    /// <param name="note">The remark.</param>
    public void AddNote(string note)
    {
        lock (_gate)
        {
            if (!_notes.Contains(note))
            {
                _notes.Add(note);
            }
        }
    }

    /// <summary>Applies a <c>session/update</c> notification to the task.</summary>
    /// <param name="update">The <c>update</c> member of the notification.</param>
    public void Apply(JsonObject update)
    {
        bool violated;
        lock (_gate)
        {
            bool before = _toolCalls.Values.Any(call => call.Violation);
            ApplyLocked(update);
            violated = !before && _toolCalls.Values.Any(call => call.Violation);
        }

        if (violated)
        {
            ViolationHandler?.Invoke(this);
        }
    }

    private void ApplyLocked(JsonObject update)
    {
        {
            switch (update.Str("sessionUpdate"))
            {
                case "agent_message_chunk":
                    AppendMessage(MessageKey(update), ContentText(update["content"]), replace: false);
                    _activity = "Writing the answer";
                    break;

                case "agent_message":
                    // Version 2 can resend a whole message. The new content replaces the chunks received so far.
                    if (update["content"] is not null)
                    {
                        AppendMessage(MessageKey(update), ContentText(update["content"]), replace: true);
                    }

                    break;

                case "agent_thought_chunk" or "agent_thought":
                    _activity = "Thinking";
                    break;

                case "tool_call" or "tool_call_update":
                    ApplyToolCall(update);
                    break;

                case "plan":
                    _plan = DescribeEntries(update.Arr("entries"));
                    break;

                case "plan_update":
                    JsonObject? plan = update.Obj("plan");
                    _plan = plan.Str("type") == "markdown" ? [plan.Str("content") ?? ""] : DescribeEntries(plan.Arr("entries"));
                    break;
            }
        }
    }

    /// <summary>Returns the tool call fields known for an identifier, for permission decisions.</summary>
    /// <param name="toolCallId">The tool call identifier.</param>
    /// <returns>The record, or <see langword="null"/> if the agent hasn't reported the call.</returns>
    public ToolCallRecord? FindToolCall(string toolCallId)
    {
        lock (_gate)
        {
            return _toolCalls.GetValueOrDefault(toolCallId);
        }
    }

    /// <summary>Copies the paths of a tool call, which the updates of the agent can change at any time.</summary>
    /// <param name="record">A record of this task, or <see langword="null"/>.</param>
    /// <returns>The paths known so far.</returns>
    public string[] PathsOf(ToolCallRecord? record)
    {
        lock (_gate)
        {
            return record is null ? [] : [.. record.Paths];
        }
    }

    /// <summary>Records the answer to a permission request.</summary>
    /// <param name="toolCallId">The tool call that the request refers to, if any.</param>
    /// <param name="title">The description of the operation.</param>
    /// <param name="kind">The ACP tool kind used for the decision.</param>
    /// <param name="allowed">The decision.</param>
    /// <param name="reason">Why the server denied the operation, if it did.</param>
    public void RecordPermission(string? toolCallId, string title, string kind, bool allowed, string? reason = null)
    {
        lock (_gate)
        {
            ToolCallRecord record = GetOrAddToolCall(toolCallId ?? $"permission-{_toolOrder.Count}");
            if (record.Title.Length == 0)
            {
                record.Title = title;
            }

            if (record.Kind == "other")
            {
                record.Kind = kind;
            }

            record.Denied = !allowed;
            record.Approved = allowed;
            record.DenialReason = allowed ? null : reason;
            record.DeniedAt = allowed ? 0 : ++_sequence;
        }
    }

    /// <summary>Marks the start of a prompt turn, so that the task can tell what happened in each turn.</summary>
    public void BeginTurn()
    {
        lock (_gate)
        {
            _turn++;
            _turnStartedAt = ++_sequence;
        }
    }

    /// <summary>Gets the number of turns that the server resumed after the agent stopped on a denied operation.</summary>
    public int Resumes
    {
        get
        {
            lock (_gate)
            {
                return _resumes;
            }
        }
    }

    /// <summary>Gets a value indicating whether the caller or the server asked to stop the task.</summary>
    public bool CancelRequested
    {
        get
        {
            lock (_gate)
            {
                return _cancelRequested;
            }
        }
    }

    /// <summary>Records that the caller or the server asked to stop the task, so that the server resumes no more turns.</summary>
    public void RequestCancel()
    {
        lock (_gate)
        {
            _cancelRequested = true;
            DropQuestionsLocked();
        }
    }

    /// <summary>Counts a resumed turn, unless the task was stopped or reached the limit.</summary>
    /// <param name="limit">The most turns that the server resumes.</param>
    /// <returns><see langword="true"/> if the server can resume the turn.</returns>
    /// <remarks>The check and the count happen together, so that a cancellation can't slip in between them.</remarks>
    public bool TryBeginResume(int limit)
    {
        lock (_gate)
        {
            if (_cancelRequested || State != TaskState.Running || _resumes >= limit || _toolCalls.Values.Any(call => call.Violation))
            {
                return false;
            }

            _resumes++;
            return true;
        }
    }

    /// <summary>Tells whether the agent ended the current turn on a denied operation, without writing anything after it.</summary>
    /// <returns><see langword="true"/> if the last event of the turn that matters is a denial.</returns>
    /// <remarks>Antigravity ends its turn without a word when it is denied an operation, even when it had more to do.</remarks>
    public bool EndedOnDenial()
    {
        lock (_gate)
        {
            long lastDenial = _toolCalls.Values.Select(call => call.DeniedAt).DefaultIfEmpty(0).Max();
            return lastDenial > _turnStartedAt && lastDenial > _lastTextAt;
        }
    }

    /// <summary>Lists the operations denied in the current turn, with the reason for each.</summary>
    /// <returns>The title and reason of each denied operation, oldest first.</returns>
    public List<(string Title, string? Reason)> DenialsThisTurn()
    {
        lock (_gate)
        {
            return [.. _toolCalls.Values.Where(call => call.DeniedAt > _turnStartedAt).OrderBy(call => call.DeniedAt).Select(call => (call.Title, call.DenialReason))];
        }
    }

    /// <summary>Finds a service error that the agent sent as the last message of the turn.</summary>
    /// <returns>The error text, such as <c>NOT_FOUND (code 404): ...</c>, or <see langword="null"/> if the last message is an answer.</returns>
    public string? ServiceError()
    {
        lock (_gate)
        {
            string last = _messages.Count == 0 ? "" : _messages[^1].Text.ToString().Trim();
            System.Text.RegularExpressions.Match match = ServiceErrorPattern().Match(last);
            if (!match.Success)
            {
                match = ExecutorErrorPattern().Match(last);
            }

            if (!match.Success)
            {
                return null;
            }

            string error = match.Groups[1].Value.Trim();
            return error.Length <= 600 ? error : error[..597] + "...";
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:^|\n)\s*⚠\s*([A-Z][A-Z_]+ \(code \d+\)[^\n]*)$")]
    private static partial System.Text.RegularExpressions.Regex ServiceErrorPattern();

    // With an API key, Antigravity reports a rejected request, such as an invalid key, this way.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:^|\n)\s*⚠\s*(agent executor error:.*)$", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex ExecutorErrorPattern();

    /// <summary>Moves the task to a final state. Later calls have no effect.</summary>
    /// <param name="state">The final state.</param>
    /// <param name="stopReason">The ACP stop reason, if the agent reported one.</param>
    /// <param name="error">The error that ended the task, if any.</param>
    /// <param name="note">A note to add with the final state, so that a caller who waits for the task sees it.</param>
    public void Finish(TaskState state, string? stopReason, string? error, string? note = null)
    {
        lock (_gate)
        {
            if (State != TaskState.Running)
            {
                return;
            }

            if (note is not null)
            {
                _notes.Add(note);
            }

            if (state != TaskState.Failed && _toolCalls.Values.Any(call => call.Violation))
            {
                state = TaskState.Failed;
                error ??= $"The task was stopped because Gemini went beyond the '{Settings.PermissionName(Permission)}' permission level.";
            }

            DropQuestionsLocked();
            State = state;
            StopReason = stopReason;
            Error = error;
            _finished = DateTime.UtcNow;
        }

        _completion.TrySetResult();
    }

    /// <summary>Renders the task as the text that an MCP tool returns to Claude.</summary>
    /// <returns>A plain-text report with the state, the tool activity, and the agent's answer.</returns>
    public string Render() => Render(out _);

    /// <summary>Records a request to stop the task, once.</summary>
    /// <returns><see langword="true"/> if the task runs and nothing had asked to stop it yet.</returns>
    public bool TryRequestCancel()
    {
        lock (_gate)
        {
            if (_cancelRequested || State != TaskState.Running)
            {
                return false;
            }

            _cancelRequested = true;
            DropQuestionsLocked();
            return true;
        }
    }

    /// <summary>Renders the task, and reports the state that the text describes.</summary>
    /// <param name="rendered">Receives the state of the task at the time of the rendering.</param>
    /// <returns>A plain-text report with the state, the tool activity, and the agent's answer.</returns>
    public string Render(out TaskState rendered)
    {
        lock (_gate)
        {
            rendered = State;
            var text = new StringBuilder();
            TimeSpan elapsed = (_finished ?? DateTime.UtcNow) - Started;
            string state = State switch
            {
                TaskState.Running => "RUNNING",
                TaskState.Completed => "COMPLETED",
                TaskState.Failed => "FAILED",
                _ => "CANCELLED",
            };

            text.Append($"Task {Id}: {state}");
            if (StopReason is not null && StopReason != "end_turn")
            {
                text.Append($" (stop reason: {StopReason})");
            }

            text.AppendLine($" after {FormatElapsed(elapsed)}");
            text.AppendLine($"Title: {Title}");
            text.AppendLine($"Session: {SessionId}");
            text.AppendLine($"Working directory: {WorkingDirectory}");
            text.AppendLine($"Permission: {Settings.PermissionName(Permission)}{(Model is null ? "" : $" | Model: {Model}")}{(Thinking is null ? "" : $" | Thinking: {Thinking}")}");
            if (Permission != PermissionLevel.FullAccess && AdditionalDirectories.Count > 0)
            {
                text.AppendLine($"Additional directories (read-only): {string.Join("; ", AdditionalDirectories)}");
            }

            if (AllowCommands.Count > 0)
            {
                text.AppendLine($"Approved commands: {string.Join("; ", AllowCommands)}");
            }

            if (Attachments.Count > 0)
            {
                text.AppendLine($"Attached: {string.Join("; ", Attachments)}");
            }

            if (State != TaskState.Running && _toolCalls.Values.Any(call => call.Name.Contains("subagent", StringComparison.OrdinalIgnoreCase)))
            {
                text.AppendLine($"Note: Gemini handed part of the work to a subagent, and the turn may have ended before it finished. If the output below is incomplete, call gemini_delegate with sessionId \"{SessionId}\" and ask for the result.");
            }

            foreach (string note in _notes)
            {
                text.AppendLine($"Note: {note}");
            }

            if (Error is not null)
            {
                text.AppendLine($"Error: {Error}");
            }

            if (State == TaskState.Running)
            {
                text.AppendLine($"Current activity: {_activity}");
            }

            RenderToolCalls(text);

            if (_plan.Count > 0 && State == TaskState.Running)
            {
                text.AppendLine().AppendLine("Agent plan:");
                foreach (string entry in _plan)
                {
                    text.AppendLine($"- {entry}");
                }
            }

            string answer = string.Join("\n\n", _messages.Select(m => m.Text.ToString().Trim()).Where(m => m.Length > 0));
            text.AppendLine();
            if (answer.Length == 0)
            {
                bool denied = _toolCalls.Values.Any(call => call.Denied);
                text.AppendLine(State == TaskState.Running
                    ? "Gemini hasn't written any output yet."
                    : denied
                        ? "Gemini wrote no output."
                        : "Gemini finished without writing any output.");
            }
            else
            {
                text.AppendLine(State == TaskState.Running ? "--- Gemini's output so far ---" : "--- Gemini's output ---");
                if (answer.Length > MaxResultChars)
                {
                    // The start says what the answer is about and the end holds the conclusions, so the middle goes.
                    text.AppendLine(answer[..HeadChars]);
                    text.AppendLine().AppendLine($"[{answer.Length - MaxResultChars} characters are omitted here. To read all of it, call gemini_task_status with taskId \"{Id}\" and part \"output\", or read the MCP resource {ResourceUri("output")}.]").AppendLine();
                    answer = answer[^(MaxResultChars - HeadChars)..];
                }

                text.AppendLine(answer);
            }

            if (State == TaskState.Running)
            {
                text.AppendLine().AppendLine($"The task is still running in the background. Go on with other work or answer the user, and tell them that Gemini is working. When you need the result, call gemini_task_status with taskId \"{Id}\" and waitSeconds. To stop the task, call gemini_task_cancel.");
            }
            else if (State == TaskState.Completed)
            {
                text.AppendLine().AppendLine($"To send a follow-up in the same conversation, call gemini_delegate with sessionId \"{SessionId}\".");
            }

            if (State != TaskState.Running && _toolOrder.Count > 0)
            {
                bool diff = _toolCalls.Values.Any(call => call.Diffs.Count > 0 && !call.Denied && call.Status != "failed");
                text.AppendLine($"For every tool call{(diff ? " or the file changes" : "")}, if you need them, call gemini_task_status with taskId \"{Id}\" and part \"tools\"{(diff ? " or \"diff\"" : "")}.");
            }

            return text.ToString().TrimEnd();
        }
    }

    /// <summary>Gets the address of one of the task's MCP resources.</summary>
    /// <param name="part"><c>output</c>, <c>tools</c>, or <c>diff</c>.</param>
    /// <returns>The address.</returns>
    public string ResourceUri(string part) => $"gemini-sidekick://tasks/{Id}/{part}";

    /// <summary>Gets a value indicating whether the agent reported the content of a file change.</summary>
    public bool HasDiff
    {
        get
        {
            lock (_gate)
            {
                return _toolCalls.Values.Any(call => call.Diffs.Count > 0 && !call.Denied && call.Status != "failed");
            }
        }
    }

    /// <summary>Gets one line that says what the agent is doing and how far the task is, for a list of tasks.</summary>
    public string Progress
    {
        get
        {
            lock (_gate)
            {
                int calls = _toolOrder.Count;
                return calls == 0 ? _activity : $"{_activity} ({calls} tool {(calls == 1 ? "call" : "calls")} so far)";
            }
        }
    }

    /// <summary>Gets everything that the agent wrote, without a limit.</summary>
    /// <returns>The messages of the agent, in order.</returns>
    public string FullOutput()
    {
        lock (_gate)
        {
            return string.Join("\n\n", _messages.Select(m => m.Text.ToString().Trim()).Where(m => m.Length > 0));
        }
    }

    /// <summary>Lists every tool call of the task.</summary>
    /// <returns>One entry per call, with its state, its kind, its files, and the reason if the server denied it.</returns>
    public string ToolLog()
    {
        lock (_gate)
        {
            var text = new StringBuilder();
            text.AppendLine($"Task {Id}: {_toolOrder.Count} tool {(_toolOrder.Count == 1 ? "call" : "calls")}");
            int number = 0;
            foreach (ToolCallRecord call in _toolOrder.Select(id => _toolCalls[id]))
            {
                string outcome = call.Violation ? "ran without asking, beyond the permission level" : call.Denied ? "denied" : call.Status;
                text.AppendLine($"{++number}. [{call.Kind}] {call.Title} ({outcome})");
                if (call.CommandLine is not null && call.CommandLine != call.Title)
                {
                    text.AppendLine($"   Command: {call.CommandLine}");
                }

                foreach (string path in call.Paths)
                {
                    text.AppendLine($"   Path: {path}");
                }

                if (call.DenialReason is not null)
                {
                    text.AppendLine($"   Denied because {call.DenialReason}.");
                }
            }

            return text.ToString().TrimEnd();
        }
    }

    /// <summary>Writes the file changes that the agent reported, as unified diffs.</summary>
    /// <returns>The diffs in the order of the changes, or a line that says that there are none.</returns>
    public string Diff()
    {
        // Comparing large files takes a while, so only the copy of the list is made under the lock.
        List<(string Path, string? OldText, string NewText)> changes;
        lock (_gate)
        {
            changes = [.. _toolOrder.Select(id => _toolCalls[id]).Where(call => !call.Denied && call.Status != "failed").SelectMany(call => call.Diffs)];
        }

        var text = new StringBuilder();
        foreach ((string path, string? oldText, string newText) in changes)
        {
            text.Append(TextDiff.Unified(path, oldText, newText));
        }

        return text.Length == 0
            ? "The agent reported the content of no file change in this task. Use git diff in the working directory to see what changed."
            : text.ToString().TrimEnd();
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s" : $"{Math.Max(0, (int)elapsed.TotalSeconds)}s";

    private static string ContentText(JsonNode? content)
    {
        switch (content)
        {
            case JsonArray blocks:
                return string.Concat(blocks.Select(ContentText));
            case JsonObject block when block.Str("type") is "text" or null:
                return block.Str("text") ?? "";
            case JsonObject block when block.Str("type") == "resource_link":
                return block.Str("uri") ?? "";
            default:
                return "";
        }
    }

    private static List<string> DescribeEntries(JsonArray? entries) =>
        [.. (entries ?? []).Select(entry => $"[{entry.Str("status") ?? "pending"}] {entry.Str("content")}")];

    // Version 1 sends no message identifiers, so the turn keeps the answers of separate turns apart.
    private string MessageKey(JsonObject update) => $"{_turn}:{update.Str("messageId")}";

    private void AppendMessage(string key, string text, bool replace)
    {
        if (text.Trim().Length > 0)
        {
            _lastTextAt = ++_sequence;
        }

        int index = _messages.FindIndex(m => m.Key == key);
        if (index < 0)
        {
            _messages.Add((key, new StringBuilder(text)));
        }
        else if (replace)
        {
            _messages[index].Text.Clear().Append(text);
        }
        else
        {
            _messages[index].Text.Append(text);
        }
    }

    private ToolCallRecord GetOrAddToolCall(string id)
    {
        if (!_toolCalls.TryGetValue(id, out ToolCallRecord? record))
        {
            record = new ToolCallRecord { Id = id };
            _toolCalls[id] = record;
            _toolOrder.Add(id);
        }

        return record;
    }

    private void ApplyToolCall(JsonObject update)
    {
        if (update.Str("toolCallId") is not { } id)
        {
            return;
        }

        ToolCallRecord record = GetOrAddToolCall(id);
        if (update.Str("title") is { Length: > 0 } title)
        {
            record.Title = title;
        }

        if (update.Str("name") is { Length: > 0 } name)
        {
            record.Name = name;
        }

        string kind = PermissionPolicy.Classify(update, null);
        if (kind != "other")
        {
            record.Kind = kind;
        }

        if (update.Str("status") is { } status)
        {
            record.Status = status;
        }

        if ((update.Obj("rawInput").Str("CommandLine") ?? update.Obj("rawInput").Str("command") ?? update.Obj("args").Str("CommandLine")) is { Length: > 0 } commandLine)
        {
            record.CommandLine = commandLine;
        }

        if (new[] { update.Obj("rawInput"), update.Obj("args") }
            .Select(input => input.Str("Cwd") ?? input.Str("cwd") ?? input.Str("WorkingDirectory") ?? input.Str("workdir"))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) is { } folder)
        {
            record.Folder = folder;
        }

        // An edit reports the file before and after. The last report of a call replaces the earlier ones.
        List<(string, string?, string)> diffs = [];
        foreach (JsonNode? item in update.Arr("content") ?? [])
        {
            if (item.Str("type") == "diff" && item.Str("path") is { } diffPath && item.Str("newText") is { } newText)
            {
                diffs.Add((NormalizePath(diffPath), item.Str("oldText"), newText));
            }
        }

        if (diffs.Count > 0)
        {
            _diffChars -= record.Diffs.Sum(diff => (diff.OldText?.Length ?? 0) + diff.NewText.Length);
            record.Diffs.Clear();
            foreach ((string path, string? oldText, string newText) diff in diffs)
            {
                int size = (diff.oldText?.Length ?? 0) + diff.newText.Length;
                if (_diffChars + size <= MaxDiffChars)
                {
                    record.Diffs.Add(diff);
                    _diffChars += size;
                }
            }
        }

        foreach (JsonNode? location in update.Arr("locations") ?? [])
        {
            if (location.Str("path") is { } path)
            {
                // The agent can report one file in two spellings, such as C:\dir\file and /C:/dir/file.
                path = NormalizePath(path);
                if (!record.Paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    record.Paths.Add(path);
                }
            }
        }

        record.Title = TidyTitle(record.Title, record.Paths, WorkingDirectory);

        // The agent runs some tools without a permission request, for example edits inside the working
        // directory. A change that the level doesn't allow and that the server never approved is a violation.
        // At accept-edits, a change outside the working directory is a violation too.
        if (record.Status == "completed"
            && !record.Approved
            && PermissionPolicy.IsMutation(record.Kind)
            && (!PermissionPolicy.Allows(Permission, record.Kind) || (Permission == PermissionLevel.AcceptEdits && record.Paths.Any(path => PermissionPolicy.IsGitInternal(path) || (!PermissionPolicy.IsInside(path, WorkingDirectory) && !IsAgentPrivatePath(path, write: true) && !IsScratchPath(path)))))
            && !(record.Paths.Count > 0 && record.Paths.All(path => IsAgentPrivatePath(path, write: true) || IsScratchPath(path))))
        {
            record.Violation = true;
        }

        if (record.Status is "pending" or "in_progress" && record.Title.Length > 0)
        {
            _activity = record.Title;
        }
    }

    /// <summary>Rewrites a path in the title of a tool call that climbs out of the agent's own folder.</summary>
    /// <param name="title">The title that the agent gave the call, such as <c>File ../../repo/a.txt</c>.</param>
    /// <param name="paths">The paths that the call names.</param>
    /// <param name="workingDirectory">The working directory of the task.</param>
    /// <returns>The title with the path relative to the working directory, or in full if it is outside.</returns>
    /// <remarks>
    /// The agent writes the path relative to the folder that its process started in, which is the server's
    /// folder and not the folder of the task, so the title can start with a long run of <c>../</c>.
    /// </remarks>
    public static string TidyTitle(string title, IEnumerable<string> paths, string workingDirectory)
    {
        // A full path of a file in the folder of the task reads better from that folder.
        string root = NormalizePath(workingDirectory).TrimEnd('/');
        string flat = title.Replace('\\', '/');
        foreach (string path in paths.Select(NormalizePath))
        {
            if (path.Length <= root.Length + 1 || !Path.IsPathRooted(path) || !PermissionPolicy.IsInside(path, workingDirectory))
            {
                continue;
            }

            int at = flat.IndexOf(path, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                continue;
            }

            int from = at > 0 && flat[at - 1] == '/' ? at - 1 : at;
            int to = at + path.Length;
            if ((from > 0 && title[from - 1] != ' ') || (to < title.Length && title[to] != ' '))
            {
                continue;
            }

            return title[..from] + path[(root.Length + 1)..] + title[to..];
        }

        int start = title.IndexOf("../", StringComparison.Ordinal);
        int back = title.IndexOf("..\\", StringComparison.Ordinal);
        start = start < 0 || (back >= 0 && back < start) ? back : start;
        if (start < 0 || (start > 0 && title[start - 1] != ' '))
        {
            return title;
        }

        // The path can hold spaces, so its end comes from a path that the call names, not from the next space.
        string rest = flat[start..];
        int climb = 0;
        while (rest.AsSpan(climb).StartsWith("../", StringComparison.Ordinal))
        {
            climb += 3;
        }

        foreach (string path in paths.Select(NormalizePath))
        {
            for (int slash = path.IndexOf('/'); slash >= 0 && slash + 1 < path.Length; slash = path.IndexOf('/', slash + 1))
            {
                string suffix = path[(slash + 1)..];
                int end = start + climb + suffix.Length;
                if (rest.AsSpan(climb).StartsWith(suffix, StringComparison.OrdinalIgnoreCase) && (end == title.Length || title[end] == ' '))
                {
                    string shown = PermissionPolicy.IsInside(path, workingDirectory) && path.Length > root.Length + 1 ? path[(root.Length + 1)..] : path;
                    return title[..start] + shown + title[end..];
                }
            }
        }

        return title;
    }

    private static string NormalizePath(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (normalized.Length >= 3 && normalized[0] == '/' && char.IsAsciiLetter(normalized[1]) && normalized[2] == ':')
        {
            normalized = normalized[1..];
        }

        return normalized;
    }

    /// <summary>
    /// Gets or sets the name of the agent data directory under <c>~/.gemini</c> that the server manages, or
    /// <see langword="null"/> when the agent runs with its own.
    /// </summary>
    public static string? AgentDataDirectory { get; set; } = "gemini-sidekick";

    /// <summary>Determines whether a path is one of the agent's own files, where it keeps plans, notes, and skills.</summary>
    /// <param name="path">The path that the agent reported.</param>
    /// <param name="write"><see langword="true"/> to ask about a change, <see langword="false"/> about a read.</param>
    /// <returns><see langword="true"/> if the permission level doesn't apply to the path.</returns>
    public static bool IsAgentPrivatePath(string path, bool write) =>
        IsAgentPrivatePath(path, write, Acp.AgentProcess.GeminiHome(), AgentDataDirectory);

    /// <summary>Determines whether a path is one of the agent's own files, for a given home and data directory.</summary>
    /// <param name="path">The path that the agent reported.</param>
    /// <param name="write"><see langword="true"/> to ask about a change, <see langword="false"/> about a read.</param>
    /// <param name="geminiHome">The full path of <c>~/.gemini</c>, or <see langword="null"/> if there is no home directory.</param>
    /// <param name="dataDirectory">The name of the agent data directory that the server manages, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the permission level doesn't apply to the path.</returns>
    /// <remarks>
    /// The agent's own files are the ones in its data directory under <c>~/.gemini</c>. For reads, the folder
    /// of skills and rules, <c>~/.gemini/config</c>, counts too. Everything else under <c>~/.gemini</c> doesn't:
    /// other folders hold the sign-in of other Google tools, a browser profile, and the user's own
    /// conversations. A path that climbs with <c>..</c> doesn't count, and neither does a change to a
    /// <c>settings.json</c> file, because the agent's settings hold the permission mode that the server relies on.
    /// Windows opens that file also by a name with a dot or a space at the end, and by a short name with <c>~</c>.
    /// </remarks>
    public static bool IsAgentPrivatePath(string path, bool write, string? geminiHome, string? dataDirectory)
    {
        string normalized = NormalizePath(path);
        if (geminiHome is null || normalized.Split('/').Any(segment => segment is ".." or ".") || !PermissionPolicy.IsInside(normalized, geminiHome))
        {
            return false;
        }

        string home = NormalizePath(geminiHome).TrimEnd('/');
        string[] rest = normalized.Length > home.Length ? normalized[(home.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries) : [];
        if (rest.Length < 2)
        {
            return false;
        }

        // Without a directory of its own, the agent uses the ones of the Antigravity CLI.
        string[] own = dataDirectory is null ? ["antigravity-cli", "antigravity"] : [dataDirectory];
        bool inOwn = own.Contains(rest[0], StringComparer.OrdinalIgnoreCase);
        return write
            ? inOwn && !rest[^1].StartsWith("settings.json", StringComparison.OrdinalIgnoreCase) && !rest[^1].Contains('~')
            : inOwn || rest[0].Equals("config", StringComparison.OrdinalIgnoreCase);
    }

    // A working directory inside the temporary directory holds the user's files, not the agent's scratch files.
    private bool IsScratchPath(string path) => IsTemporaryPath(path) && !PermissionPolicy.IsInside(path, WorkingDirectory);

    /// <summary>Determines whether a path is in the system's temporary directory, which the agent uses as scratch space without asking.</summary>
    /// <param name="path">The path that the agent reported.</param>
    /// <returns><see langword="true"/> if the path is inside the temporary directory and doesn't climb with <c>..</c>.</returns>
    public static bool IsTemporaryPath(string path)
    {
        string temporary = Path.GetTempPath();
        return !string.IsNullOrEmpty(temporary)
            && !path.Replace('\\', '/').Split('/').Contains("..")
            && PermissionPolicy.IsInside(NormalizePath(path), temporary);
    }

    private void RenderToolCalls(StringBuilder text)
    {
        if (_toolOrder.Count == 0)
        {
            return;
        }

        List<ToolCallRecord> calls = [.. _toolOrder.Select(id => _toolCalls[id])];
        string summary = string.Join(", ", calls.GroupBy(c => c.Kind).Select(g => $"{g.Count()} {g.Key}"));
        text.AppendLine().AppendLine($"Tool calls: {calls.Count} ({summary})");

        List<ToolCallRecord> violations = [.. calls.Where(c => c.Violation)];
        if (violations.Count > 0)
        {
            text.AppendLine($"WARNING: Gemini went beyond the '{Settings.PermissionName(Permission)}' permission level. The agent ran these operations without asking, so the server couldn't deny them, and it stopped the task:");
            foreach (ToolCallRecord call in violations.Take(20))
            {
                text.AppendLine($"- [{call.Kind}] {call.Title}{(call.Paths.Count == 0 ? "" : $" ({string.Join(", ", call.Paths)})")}");
            }

            text.AppendLine("Tell the user, and review or revert these changes before you continue.");
        }

        List<string> edited = [.. calls.Where(c => !c.Denied && c.Status == "completed" && c.Kind is "edit" or "delete" or "move").SelectMany(c => c.Paths).Where(path => !IsAgentPrivatePath(path, write: true)).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (edited.Count > 0)
        {
            text.AppendLine("Files changed:");
            foreach (string path in edited.Take(50))
            {
                text.AppendLine($"- {path}");
            }
        }

        List<ToolCallRecord> denied = [.. calls.Where(c => c.Denied)];
        if (denied.Count > 0)
        {
            text.AppendLine($"Denied by the '{Settings.PermissionName(Permission)}' permission level:");
            foreach (ToolCallRecord call in denied.Take(20))
            {
                text.AppendLine($"- [{call.Kind}] {call.Title}{(call.DenialReason is null ? "" : $" ({call.DenialReason})")}");
            }

            if (Resumes > 0)
            {
                text.AppendLine($"Gemini stopped after a denial, so the server told it why and asked it to continue ({Resumes} {(Resumes == 1 ? "time" : "times")}).");
            }

            text.AppendLine("If the task needs these operations, delegate it again with a broader permission level, if the user agrees.");
        }

        if (State == TaskState.Running)
        {
            text.AppendLine("Latest tool calls:");
            foreach (ToolCallRecord call in calls.TakeLast(5))
            {
                text.AppendLine($"- [{call.Status}] {call.Title}");
            }
        }
    }
}
