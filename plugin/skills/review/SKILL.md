---
name: review
description: Ask Google Gemini for an independent, read-only code review of the current changes through the Gemini Sidekick MCP server. Use when the user wants Gemini to review a diff, a branch, or specific files.
argument-hint: "[what to review, defaults to the uncommitted changes]"
---

# Review code with Gemini

Ask Gemini for an independent code review with the `gemini_delegate` tool. Review target: $ARGUMENTS

If no target is given above, review the uncommitted changes of the current repository.

1. Identify the review target: uncommitted changes, a branch compared to its base, a commit range, or specific files. Find the exact git command that shows it, for example `git diff HEAD` or `git diff main...HEAD`.
2. Call `gemini_delegate` with `permission: "read-only"`, `cwd` set to the repository root, and a task that contains:
   - The review target and how to inspect it. Read-only mode can't run commands, so list the changed files and tell Gemini to read them. For a small diff, paste the diff into the task.
   - The intent of the change, in one or two sentences.
   - The focus: correctness bugs, edge cases, security, concurrency, error handling, and missing tests. Ask it to skip style remarks.
   - The report format: findings ordered by severity, each with file, line, a concrete failure scenario, and a suggested fix. Ask it to say so plainly when it finds no problems.
3. Verify each finding against the code before you present it. Drop the ones that don't hold, and say which ones you confirmed.
4. Present the confirmed findings to the user. Don't apply fixes unless the user asks.
