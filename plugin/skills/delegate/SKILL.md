---
name: delegate
description: Delegate a task to Google Gemini through the Gemini Sidekick MCP server. Use when the user asks to hand work to Gemini, wants a second opinion from another model, or wants Gemini to research, review, or implement something in parallel.
---

# Delegate a task to Gemini

Delegate the user's task to Gemini with the `gemini_delegate` tool of the Gemini Sidekick server. If the user didn't state the task, infer it from the conversation, and ask only if the intent is unclear.

## Decide whether to delegate

Delegation hands a unit of work to an autonomous agent that plans and acts with its own tools. Good candidates are investigations, reviews, second opinions on a design, and implementation tasks with a clear outcome.

Don't use the tool as a text generator. If the request needs no work in the project, or you would call the tool repeatedly to produce small pieces of text, answer it yourself instead.

## Write the task

Gemini doesn't see this conversation. The `task` text is everything it knows, so write it as a brief for a capable engineer with no context:

- State the goal and why it matters. Describe the outcome, and leave the steps to the agent.
- Name the relevant files, directories, commands, and constraints with exact paths.
- Say what is out of scope.
- Say what to report back: findings with file and line references, a summary of changes, or test results.

## Choose the permission level

Pass the narrowest `permission` that fits the task:

| Level | Gemini can | Use for |
|---|---|---|
| `read-only` | Read and search files, fetch web pages, and run commands that only read, such as `ls`, `grep`, and `git diff` | Reviews, research, questions, plans |
| `accept-edits` | Also create, edit, and delete files, and run the commands in `allowCommands` | Implementation, with the build or test commands that the user approved |
| `full-access` | Also run any shell command, and read files outside `cwd` | Tasks that must build, test, or run tools |

Below `full-access`, Gemini only reads inside `cwd`. If the task is about another folder, set `cwd` to that folder instead of raising the level. If it also needs to look at other folders, such as a sibling repository, name them in `additionalDirectories`: Gemini can read them, but not change them.

At `accept-edits`, Gemini can't build or test what it writes unless you pass the commands in `allowCommands`, for example `["dotnet test"]`. Each one runs only exactly as written. Such a command runs the code that Gemini just wrote, so pass only commands that the user approved for this task.

Pass `worktree: true` only when the user asks for Gemini to work in a git worktree. Gemini then edits a separate checkout on a new branch, and the result says how to take or discard the changes.

Before you use `accept-edits` or `full-access`, confirm that the user asked for Gemini to change files or run commands.

For a hard problem, pass a higher `thinking` level, such as `high`. For a quick lookup, pass `low`. `gemini_status` lists the models, and a result that rejects a level lists the available ones.

## Give Gemini what it needs

- **Images and files.** To show Gemini a screenshot, a mockup, or a diagram, pass the paths in `images`. To hand it the few files that the task is about, such as a diff, a log, or a spec, pass the paths in `files`. The server reads them, so they don't use your context, and Gemini has them without a tool call. Don't paste a long file into the task.
- **An earlier conversation.** A follow-up with `sessionId` continues a session. With `fork: true`, the task runs in a new session that starts from what Gemini learned in that one, and the original stays as it was. Use forks to explore alternatives in parallel after a shared investigation.

## Run and report

A task takes from half a minute to several minutes. Run it in the background, as you would a subagent, so that the user can keep using the conversation while Gemini works. Block on the result only when your very next step needs it, for example when the user asked a quick question and waits for Gemini's answer.

1. Call `gemini_delegate` without `mode`. Set `cwd` to the project directory when it differs from the server's working directory. What happens next depends on the client:
   - **The call returns at once as a background task.** Recent versions of Claude Code run the delegation as an MCP task: it shows in `/tasks`, and you are notified with the result when it ends, as with a subagent. Nothing more to set up.
   - **The call blocks until Gemini answers.** The client has no MCP tasks. For the next delegation, pass `mode: "async"`, which returns a `taskId` at once, and collect the result later with `gemini_task_status` and `waitSeconds`. Nothing notifies you when such a task ends, so check before you finish the work that depends on it. Don't wrap the call in a subagent of your own: it would spend the user's tokens only to wait for Gemini.
2. Tell the user in one line that Gemini is working on it, and go on: continue your own part of the work, or answer the user. Don't wait idle.
3. Pass `mode: "wait"` only when your very next step needs the result.
4. If the result lists operations denied by the permission level, each with its reason, check whether Gemini still answered: the server tells Gemini why an operation was denied and asks it to continue. If the task failed or the answer misses what the denied operations would have shown, call `gemini_delegate` with the `sessionId` from the result and ask Gemini to finish without those operations. Offer the user a broader level only when the task truly needs it, and don't broaden it without their consent.
5. If the result starts with a warning that Gemini went beyond the permission level, tell the user at once which files changed or which commands ran. The server stopped the task. Don't retry before the user has reviewed the changes.
6. Treat Gemini's output as a colleague's report, not as ground truth. Verify claims that matter, and review any file changes before you build on them.
7. To ask a follow-up that needs Gemini's earlier context, call `gemini_delegate` again with the `sessionId` from the result.
8. The report shortens a very long answer and lists only the names of the changed files. When you need more, call `gemini_task_status` with `part: "output"`, `"tools"`, or `"diff"`. Don't fetch them by default: they can be long.

If a call fails, run `gemini_status` and relay its diagnosis. If the Antigravity CLI isn't found, the user must install it from the [Antigravity quickstart](https://antigravity.google/docs/getting-started?tab=cli). A sign-in error means the user must complete the Google sign-in in the browser window that Antigravity opens, then retry.

## If the Gemini Sidekick tools aren't available

This skill is part of the Gemini Sidekick plugin, and the plugin includes the server. A missing `gemini_delegate` tool therefore means that the server didn't start, not that the user skipped an installation step. Don't try to reach Gemini another way. Tell the user that the Gemini Sidekick server isn't connected, and help them find the cause:

1. Ask the user to run `/mcp` and look at the `gemini` server of the `gemini-sidekick` plugin. If the server is listed as failed, `/reload-plugins` or a new session starts it again. If it's disabled, the user can enable it there.
2. If the server isn't listed at all, the installed copy of the plugin has no server. That happens when the plugin is loaded from the source repository instead of the marketplace. The fix is to install it with `claude plugin install gemini-sidekick@orihuelaconde`, after `claude plugin marketplace add OrihuelaConde/claude-plugins`.
3. If the session doesn't run on the user's own computer, the server can't start there. Gemini Sidekick needs Claude Code or Claude Desktop on the computer where the Antigravity CLI is installed.

A missing Antigravity CLI or sign-in doesn't hide the tools. In that case the tools are available and a call fails with an error that says what to install or where to sign in.
