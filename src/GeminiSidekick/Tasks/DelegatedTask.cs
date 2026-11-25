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

    public string Kind { get; set; } = "other";

    public string Status { get; set; } = "pending";

    public bool Denied { get; set; }

    public List<string> Paths { get; } = [];
}

/// <summary>Tracks one prompt turn that Claude delegated to the agent, and collects what the agent reports.</summary>
/// <remarks>All members are safe to call from multiple threads.</remarks>
public sealed class DelegatedTask
{
    private const int MaxResultChars = 60_000;

    private readonly Lock _gate = new();
    private readonly List<(string Key, StringBuilder Text)> _messages = [];
    private readonly Dictionary<string, ToolCallRecord> _toolCalls = [];
    private readonly List<string> _toolOrder = [];
    private readonly List<string> _notes = [];
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<string> _plan = [];
    private string _activity = "Starting";
    private DateTime? _finished;

    public required string Id { get; init; }

    public required string SessionId { get; init; }

    public required string Title { get; init; }

    public required string WorkingDirectory { get; init; }

    public required PermissionLevel Permission { get; init; }

    public string? Model { get; init; }

    public DateTime Started { get; } = DateTime.UtcNow;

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
            _notes.Add(note);
        }
    }

    /// <summary>Applies a <c>session/update</c> notification to the task.</summary>
    /// <param name="update">The <c>update</c> member of the notification.</param>
    public void Apply(JsonObject update)
    {
        lock (_gate)
        {
            switch (update.Str("sessionUpdate"))
            {
                case "agent_message_chunk":
                    AppendMessage(update.Str("messageId") ?? "", ContentText(update["content"]), replace: false);
                    _activity = "Writing the answer";
                    break;

                case "agent_message":
                    // Version 2 can resend a whole message. The new content replaces the chunks received so far.
                    if (update["content"] is not null)
                    {
                        AppendMessage(update.Str("messageId") ?? "", ContentText(update["content"]), replace: true);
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

    /// <summary>Records the answer to a permission request.</summary>
    /// <param name="toolCallId">The tool call that the request refers to, if any.</param>
    /// <param name="title">The description of the operation.</param>
    /// <param name="kind">The ACP tool kind used for the decision.</param>
    /// <param name="allowed">The decision.</param>
    public void RecordPermission(string? toolCallId, string title, string kind, bool allowed)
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
        }
    }

    /// <summary>Moves the task to a final state. Later calls have no effect.</summary>
    /// <param name="state">The final state.</param>
    /// <param name="stopReason">The ACP stop reason, if the agent reported one.</param>
    /// <param name="error">The error that ended the task, if any.</param>
    public void Finish(TaskState state, string? stopReason, string? error)
    {
        lock (_gate)
        {
            if (State != TaskState.Running)
            {
                return;
            }

            State = state;
            StopReason = stopReason;
            Error = error;
            _finished = DateTime.UtcNow;
        }

        _completion.TrySetResult();
    }

    /// <summary>Renders the task as the text that an MCP tool returns to Claude.</summary>
    /// <returns>A plain-text report with the state, the tool activity, and the agent's answer.</returns>
    public string Render()
    {
        lock (_gate)
        {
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
            text.AppendLine($"Permission: {Settings.PermissionName(Permission)}{(Model is null ? "" : $" | Model: {Model}")}");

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
                text.AppendLine(State == TaskState.Running ? "Gemini hasn't written any output yet." : "Gemini finished without writing any output.");
            }
            else
            {
                text.AppendLine(State == TaskState.Running ? "--- Gemini's output so far ---" : "--- Gemini's output ---");
                if (answer.Length > MaxResultChars)
                {
                    text.AppendLine($"[The first {answer.Length - MaxResultChars} characters are omitted.]");
                    answer = answer[^MaxResultChars..];
                }

                text.AppendLine(answer);
            }

            if (State == TaskState.Running)
            {
                text.AppendLine().AppendLine($"The task is still running. Call gemini_task_status with taskId \"{Id}\" to wait for the result, or gemini_task_cancel to stop it.");
            }
            else if (State == TaskState.Completed)
            {
                text.AppendLine().AppendLine($"To send a follow-up in the same conversation, call gemini_delegate with sessionId \"{SessionId}\".");
            }

            return text.ToString().TrimEnd();
        }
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

    private void AppendMessage(string key, string text, bool replace)
    {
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

        string kind = PermissionPolicy.Classify(update, null);
        if (kind != "other")
        {
            record.Kind = kind;
        }

        if (update.Str("status") is { } status)
        {
            record.Status = status;
        }

        foreach (JsonNode? location in update.Arr("locations") ?? [])
        {
            if (location.Str("path") is { } path && !record.Paths.Contains(path))
            {
                record.Paths.Add(path);
            }
        }

        if (record.Status is "pending" or "in_progress" && record.Title.Length > 0)
        {
            _activity = record.Title;
        }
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

        List<string> edited = [.. calls.Where(c => !c.Denied && c.Status == "completed" && c.Kind is "edit" or "delete" or "move").SelectMany(c => c.Paths).Distinct()];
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
                text.AppendLine($"- [{call.Kind}] {call.Title}");
            }

            text.AppendLine("If the task needs these operations, delegate it again with a broader permission level.");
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
