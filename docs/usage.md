# Use Gemini Sidekick

This page describes the tools that Gemini Sidekick gives Claude and what each option of a task does. For what Gemini may do during a task, see [Permission levels](permissions.md).

## Tools

| Tool | Purpose |
|---|---|
| `gemini_delegate` | Starts a task. Runs it in the background where the client supports MCP tasks, and waits for the result elsewhere; `mode` chooses `wait` or `async`. Accepts `task`, `title`, `cwd`, `permission`, `model`, `thinking`, `sessionId`, `fork`, `images`, `files`, `additionalDirectories`, `allowCommands`, `worktree`, `mode`, and `timeoutSeconds`. |
| `gemini_task_status` | Returns the state, tool activity, and output of a task. `waitSeconds` blocks until the task finishes. `part` returns one part in full: `output`, `tools`, or `diff`. |
| `gemini_task_cancel` | Stops a running task. |
| `gemini_status` | Reports the agent installation, the models and thinking levels, the configuration, every task of the session, and the recent sessions that a follow-up can continue. |

Gemini doesn't see Claude's conversation. Each task runs in its own Antigravity session with only the task text. To send a follow-up that keeps Gemini's context, Claude passes the `sessionId` of the earlier task. The server keeps a list of the sessions that it started, so a follow-up also works after Claude or the agent restarts: the server resumes the session in Antigravity, which keeps the conversation. A `sessionId` that Gemini Sidekick didn't start, such as one of your own Antigravity conversations, is refused. A session that the server resumes, after a restart or after the server released it for lack of use, continues at the level of its last task, capped at the default level, and without its approved commands. To continue at a higher level, Claude passes `permission` again, and `allowCommands` if the task needs them.

### Sessions and forks

`gemini_status` lists the recent sessions with their title, model, and last use, and the ones of the current folder first. After a restart, Antigravity resumes a session with its default model and thinking level, so the server selects again the ones that the session used, unless the follow-up names others. The server asks Antigravity to release a session that no task used for 30 minutes (`GEMINI_SIDEKICK_SESSION_IDLE`). A follow-up resumes it.

With `fork: true` and a `sessionId`, a task runs in a new session that branches from that one. Gemini keeps what it learned there, and the original session stays as it was. Claude can so ask for two approaches from the same investigation, and run them at the same time. Antigravity sends the earlier conversation to the model again for the fork, which counts as input tokens.

### Images and files

Claude passes the paths of up to 5 images (PNG, JPEG, WebP, or GIF, up to 4 MB each) in `images`, and of up to 10 text files (up to 256 KB each) in `files`. The server reads them and sends them with the task, so their content doesn't go through Claude's context, and Gemini has them without a tool call. An attachment goes to Google like anything that Gemini reads, so below `full-access` it must be inside the working directory or an additional directory, and a symbolic link or a junction in its path must not lead outside them.

### Results in full

The report of a task shortens an answer of more than 60,000 characters: it keeps the start and the end. It lists the files that Gemini changed, not their content. The rest is available on request, so that it doesn't fill Claude's context: `gemini_task_status` with `part: "output"` returns everything that Gemini wrote, `"tools"` every tool call with its command, files, and denial, and `"diff"` the file changes that Antigravity reported, as unified diffs. The same parts are MCP resources, at `gemini-sidekick://tasks/TASK_ID/output`, `/tools`, and `/diff`.

### Background tasks

A task takes from half a minute to several minutes, so a delegation runs in the background where the client allows it, as a subagent does:

- **Claude Code v2.1.304 or later, and the desktop app v2.1.331 or later**: the server answers `gemini_delegate` with an [MCP task](https://modelcontextprotocol.io/extensions/tasks/overview). The call returns at once, the task shows in `/tasks`, where you can stop it, and Claude gets the result as a notification when Gemini ends. You keep using the conversation meanwhile. Claude passes `mode: "wait"` when its next step needs the result. This uses MCP protocol revision 2026-07-28, which Claude Code negotiates by itself; see [MCP tasks in Claude Code](https://code.claude.com/docs/en/mcp) for the conditions and for the settings that make Claude wait instead.
- **Other clients**: the call waits for the result. The tool descriptions and the `delegate` skill tell Claude to call it with `mode: "async"`, which returns a `taskId` at once, and not to wrap the call in a subagent of its own, which would spend your Claude tokens only to wait. Nothing notifies Claude when such a task ends, so Claude collects the result with `gemini_task_status`, or you ask it for the result. Claude Code also moves any MCP call that runs longer than two minutes to the background by itself.

A wait that times out doesn't cancel the task. The task keeps running, and `gemini_task_status` returns the result later. Tasks live in the memory of the server process, so they end when Claude closes the server.

## Limitations

- Tasks don't survive a restart of the server. Their sessions do: a follow-up with the `sessionId` of an earlier task resumes it.
- The server doesn't forward MCP servers to the agent.
- The diff of a task holds the file changes that Antigravity reports. A change that a command makes isn't in it.
