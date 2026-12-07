---
name: review
description: Ask Google Gemini for an independent, read-only code review of the current changes through the Gemini Sidekick MCP server. Use when the user wants Gemini to review a diff, a branch, or specific files.
---

# Review code with Gemini

Ask Gemini for an independent code review with the `gemini_delegate` tool of the Gemini Sidekick server. If the user didn't name a review target, review the uncommitted changes of the current repository.

1. Identify the review target: uncommitted changes, a branch compared to its base, a commit range, or specific files. Find the exact git command that shows it, for example `git diff HEAD` or `git diff main...HEAD`.
2. Call `gemini_delegate` with `permission: "read-only"`, `cwd` set to the repository root, and a task that contains:
   - The review target and how to inspect it: the exact git command, which Gemini can run in read-only mode, and the list of changed files. For a small diff, paste the diff into the task.
   - The intent of the change, in one or two sentences.
   - The focus: correctness bugs, edge cases, security, concurrency, error handling, and missing tests. Ask it to skip style remarks.
   - The report format: findings ordered by severity, each with file, line, a concrete failure scenario, and a suggested fix. Ask it to say so plainly when it finds no problems.
   A review takes a few minutes. Recent versions of Claude Code run it as a background task and notify you with the result, so you can go on with other work meanwhile. If the user is waiting only for the review, pass `mode: "wait"`.
   If the result lists operations that the permission level denied, check whether Gemini still answered. If the review is incomplete, call `gemini_delegate` again with the `sessionId` from the result and ask Gemini to finish without those operations.
3. Verify each finding against the code before you present it. Drop the ones that don't hold, and say which ones you confirmed.
4. Present the confirmed findings to the user. Don't apply fixes unless the user asks.

If a call fails, run `gemini_status` and relay its diagnosis. If the Antigravity CLI isn't found, the user must install it from the [Antigravity quickstart](https://antigravity.google/docs/getting-started?tab=cli). A sign-in error means the user must complete the Google sign-in in the browser window that Antigravity opens, then retry.

## If the Gemini Sidekick tools aren't available

This skill is part of the Gemini Sidekick plugin, and the plugin includes the server. A missing `gemini_delegate` tool therefore means that the server didn't start, not that the user skipped an installation step. Don't try to reach Gemini another way. Tell the user that the Gemini Sidekick server isn't connected, and help them find the cause:

1. Ask the user to run `/mcp` and look at the `gemini` server of the `gemini-sidekick` plugin. If the server is listed as failed, `/reload-plugins` or a new session starts it again. If it's disabled, the user can enable it there.
2. If the server isn't listed at all, the installed copy of the plugin has no server. That happens when the plugin is loaded from the source repository instead of the marketplace. The fix is to install it with `claude plugin install gemini-sidekick@orihuelaconde`, after `claude plugin marketplace add OrihuelaConde/claude-plugins`.
3. If the session doesn't run on the user's own computer, the server can't start there. Gemini Sidekick needs Claude Code or Claude Desktop on the computer where the Antigravity CLI is installed.

A missing Antigravity CLI or sign-in doesn't hide the tools. In that case the tools are available and a call fails with an error that says what to install or where to sign in.
