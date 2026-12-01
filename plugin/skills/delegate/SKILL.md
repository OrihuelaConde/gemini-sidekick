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
| `read-only` | Read and search files, fetch web pages | Reviews, research, questions, plans |
| `accept-edits` | Also create, edit, and delete files | Implementation without running commands |
| `full-access` | Also run shell commands | Tasks that must build, test, or run tools |

Before you use `accept-edits` or `full-access`, confirm that the user asked for Gemini to change files or run commands.

## Run and report

1. Call `gemini_delegate`. Set `cwd` to the project directory when it differs from the server's working directory.
2. If the result says the task is still running, call `gemini_task_status` with `waitSeconds` to wait for it. To work in parallel, start the task with `mode: "async"` and check on it later.
3. If the result lists operations denied by the permission level, tell the user and offer to run the task again with a broader level. Don't broaden it without their consent.
4. Treat Gemini's output as a colleague's report, not as ground truth. Verify claims that matter, and review any file changes before you build on them.
5. To ask a follow-up that needs Gemini's earlier context, call `gemini_delegate` again with the `sessionId` from the result.

If a call fails, run `gemini_status` and relay its diagnosis. A sign-in error means the user must complete the Google sign-in in the browser window that Antigravity opens, then retry.

## If the Gemini Sidekick tools aren't available

The skill doesn't include the server. If no `gemini_delegate` tool is available, don't try to reach Gemini another way. Tell the user that Gemini Sidekick isn't connected, and give them these steps:

1. Install the [Antigravity CLI](https://antigravity.google/docs/getting-started?tab=cli), and run `agy` once to sign in.
2. Download Gemini Sidekick for their system from the [install table](https://github.com/OrihuelaConde/gemini-sidekick#install).
3. In Claude Desktop, open the downloaded `.mcpb` file and click **Install**. In Claude Code, extract the archive and run `claude mcp add gemini-sidekick -- PATH_TO_EXECUTABLE`.
4. Start a new session and ask again.
