using System.Text.Json.Nodes;

namespace GeminiSidekick.Mcp;

/// <summary>Defines the MCP tools that the server exposes and their input schemas.</summary>
public static class ToolCatalog
{
    public const string Delegate = "gemini_delegate";
    public const string TaskStatus = "gemini_task_status";
    public const string TaskCancel = "gemini_task_cancel";
    public const string Status = "gemini_status";

    /// <summary>Builds the <c>tools</c> array for the <c>tools/list</c> response.</summary>
    /// <param name="settings">The process-wide configuration, which supplies the documented defaults.</param>
    /// <returns>The tool definitions.</returns>
    public static JsonArray Build(Settings settings)
    {
        string defaultPermission = Settings.PermissionName(settings.DefaultPermission);
        int defaultWait = (int)settings.DefaultWait.TotalSeconds;
        string defaultThinking = settings.DefaultThinking is { } level ? $"{System.Text.Json.JsonEncodedText.Encode(level)} for a new session, which the user configured" : "the agent's current level";
        string defaultModel = settings.DefaultModel is { } model ? $"{System.Text.Json.JsonEncodedText.Encode(model)}, which the user configured" : "the agent's current model";

        return new JsonArray(
            Tool(
                Delegate,
                "Delegate a task to Gemini",
                "Delegates a self-contained task to Google Antigravity, an autonomous coding agent that runs a Gemini " +
                "model on this computer. The agent plans and carries out the task on its own, with its own tools to " +
                "read, search, and edit files, run commands, and browse the web inside the working directory. Use it " +
                "to hand off a unit of work: an investigation, a code review, a second opinion on a design, or an " +
                "implementation task. Describe the outcome you want and let the agent decide the steps. It isn't a " +
                "text-completion endpoint, so don't call it in a loop to generate snippets or to answer questions " +
                "that need no work in the project. The agent doesn't see this conversation, so the task text must " +
                "contain every detail, path, and constraint it needs, and say what to report back. " +
                "Treat a delegation like a subagent that you start in the background: a task takes from half a " +
                "minute to several minutes, and a call that waits blocks the conversation for that long. Unless " +
                "your very next step needs the result, don't block on it. Where the client runs MCP tasks in the " +
                "background, as Claude Code does, the call does that by default: it returns at once, the task shows " +
                "among the background tasks, and the result arrives as a notification, so just omit mode and go on. " +
                "If the call blocks instead, the client has no MCP tasks: next time, pass mode \"async\", keep " +
                "working or answer the user, and collect the result with gemini_task_status when you need it. " +
                "Don't wrap the call in a subagent of your own, which spends the user's tokens only to wait. Pass mode \"wait\" only " +
                "when you can't continue without the result. If a wait times out, the task keeps running and the result is available " +
                "through gemini_task_status. The first call can take up to a minute while the agent starts.",
                $$"""
                {
                  "type": "object",
                  "properties": {
                    "task": {
                      "type": "string",
                      "description": "The complete brief for the agent: the goal, the relevant paths, the constraints, and what to report back. Write it for a capable engineer who has no other context."
                    },
                    "title": {
                      "type": "string",
                      "description": "A short label for the task, shown in status reports."
                    },
                    "cwd": {
                      "type": "string",
                      "description": "The absolute path of the directory where Gemini works. Defaults to the server's working directory, which is normally the current project. Ignored when sessionId is set."
                    },
                    "permission": {
                      "type": "string",
                      "enum": ["read-only", "accept-edits", "full-access"],
                      "description": "What Gemini may do. read-only: read and search files, fetch web pages, and run commands that only read, such as ls, grep, and git diff. accept-edits: also create, edit, and delete files. full-access: also run any shell command and read files outside cwd; the other levels only read inside cwd, so set cwd to the folder that the task is about. Defaults to {{defaultPermission}}, and a follow-up keeps the level of its session. Pick the narrowest level that fits the task. The server denies what the level doesn't allow and tells Gemini why, so that Gemini continues another way, and it stops the task and reports it if the agent changes something anyway."
                    },
                    "model": {
                      "type": "string",
                      "description": "The Gemini model to use, matched against the names that the agent offers (see gemini_status). Defaults to {{defaultModel}}."
                    },
                    "thinking": {
                      "type": "string",
                      "description": "How much the model reasons before it answers, matched against the levels that the agent offers, such as low, medium, high, or xhigh. Defaults to {{defaultThinking}}. Use a higher level for hard problems and a lower one for simple, fast tasks."
                    },
                    "sessionId": {
                      "type": "string",
                      "description": "The session of an earlier task, to send a follow-up that keeps Gemini's conversation context. Works after a restart of the server too, for sessions that this server started. Omit it to start a new conversation."
                    },
                    "fork": {
                      "type": "boolean",
                      "description": "With sessionId: run the task in a new session that branches from that one, instead of continuing it. Gemini keeps everything it learned there, and the original session stays as it was, so you can explore two approaches from the same starting point, in parallel. The result names the new sessionId. The agent sends the earlier conversation to the model again, so fork after an investigation worth keeping, not after a short exchange."
                    },
                    "images": {
                      "type": "array",
                      "items": { "type": "string" },
                      "description": "Paths of up to {{Tasks.Attachments.MaxImages}} images (PNG, JPEG, WebP, or GIF, up to 4 MB each) to show Gemini with the task: a screenshot, a mockup, a diagram. The server reads the files, so they don't use your context. Below full-access, they must be inside cwd or additionalDirectories."
                    },
                    "files": {
                      "type": "array",
                      "items": { "type": "string" },
                      "description": "Paths of up to {{Tasks.Attachments.MaxFiles}} text files (up to 256 KB each) whose content goes with the task, such as a diff, a log, or a spec, so that Gemini has them without a tool call. Use it for the few files the task is about. Gemini reads the rest itself. Below full-access, they must be inside cwd or additionalDirectories."
                    },
                    "additionalDirectories": {
                      "type": "array",
                      "items": { "type": "string" },
                      "description": "Absolute paths of other folders that Gemini may read, but not change, in a new session below full-access: a sibling repository, a shared library, the docs. Use it instead of full-access when the task only needs to look at them. What Gemini reads there goes to Google, so name only folders that the task needs. Drives, the home folder, and Antigravity's own folder are refused. A follow-up keeps the folders of its session."
                    },
                    "allowCommands": {
                      "type": "array",
                      "items": { "type": "string" },
                      "description": "At accept-edits only: exact command lines that Gemini may run to check its work, such as \"dotnet test\" or \"npm run lint\", so that it can build and test what it edits without full-access. Each runs only exactly as written, alone, from cwd. A command that runs the project's code runs whatever Gemini wrote, so pass only commands that the user approved for this. A follow-up keeps them, and an empty list removes them."
                    },
                    "worktree": {
                      "type": "boolean",
                      "description": "Only when the user asks for it: in a new session at accept-edits or full-access, Gemini works in a new git worktree and branch made from the last commit, so its edits don't touch the user's checkout. The result says where the worktree is and how to take or discard the changes. Uncommitted changes aren't in the worktree."
                    },
                    "mode": {
                      "type": "string",
                      "enum": ["wait", "async"],
                      "description": "Omit it for the default: a background task whose result arrives as a notification where the client runs MCP tasks, and a call that waits elsewhere. async: return immediately, so that the conversation and other work continue while Gemini works; without MCP tasks, the result comes from gemini_task_status. wait: block until Gemini finishes or timeoutSeconds elapses. Use it only when the next step needs the result."
                    },
                    "timeoutSeconds": {
                      "type": "integer",
                      "minimum": 1,
                      "maximum": 3600,
                      "description": "The longest time to wait in wait mode. Defaults to {{defaultWait}}. A timeout doesn't cancel the task."
                    }
                  },
                  "required": ["task"]
                }
                """,
                readOnly: false,
                openWorld: true),
            Tool(
                TaskStatus,
                "Check a Gemini task",
                "Returns the state of a delegated task: its progress, tool activity, and Gemini's output. " +
                "Set waitSeconds to block until the task finishes instead of polling. Set part to read one part in full: " +
                "everything Gemini wrote, every tool call, or the file changes. The same parts are MCP resources.",
                """
                {
                  "type": "object",
                  "properties": {
                    "taskId": { "type": "string", "description": "The identifier that gemini_delegate returned." },
                    "part": {
                      "type": "string",
                      "enum": ["report", "output", "tools", "diff"],
                      "description": "What to return. report (default): the state and the output, shortened if it is very long. output: everything that Gemini wrote. tools: every tool call, with commands, files, and denials. diff: the file changes that Gemini reported, as unified diffs. Ask for the other parts only when you need them."
                    },
                    "waitSeconds": {
                      "type": "integer",
                      "minimum": 0,
                      "maximum": 3600,
                      "description": "The longest time to wait for the task to finish. Defaults to 0, which returns the current state immediately."
                    }
                  },
                  "required": ["taskId"]
                }
                """,
                readOnly: true),
            Tool(
                TaskCancel,
                "Cancel a Gemini task",
                "Stops a running delegated task. File changes that Gemini already made stay in place.",
                """
                {
                  "type": "object",
                  "properties": {
                    "taskId": { "type": "string", "description": "The identifier that gemini_delegate returned." }
                  },
                  "required": ["taskId"]
                }
                """,
                readOnly: false),
            Tool(
                Status,
                "Gemini Sidekick status",
                "Reports whether the Antigravity agent is installed and reachable, the available Gemini models, " +
                "the configuration in effect, and every task of this session. Use it to diagnose a failed delegation.",
                """
                { "type": "object", "properties": {} }
                """,
                readOnly: true));
    }

    private static JsonObject Tool(string name, string title, string description, string schema, bool readOnly, bool openWorld = false) => new()
    {
        ["name"] = name,
        ["title"] = title,
        ["description"] = description,
        ["inputSchema"] = JsonNode.Parse(schema),
        ["annotations"] = new JsonObject
        {
            ["title"] = title,
            ["readOnlyHint"] = readOnly,

            // Only a delegation reaches beyond this computer. The other tools read or stop the server's own tasks.
            ["openWorldHint"] = openWorld,
        },
    };
}
