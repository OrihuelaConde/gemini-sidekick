---
name: second-opinion
description: Ask Google Gemini to challenge a plan, a design, or a decision before acting on it, through the Gemini Sidekick MCP server, and get back only its objections. Use when the user wants a second opinion, a sanity check, or a devil's advocate on a plan.
---

# Get a second opinion from Gemini

Ask Gemini to challenge a plan before you act on it, with the `gemini_delegate` tool of the Gemini Sidekick server. Gemini reads the code on its own and returns its objections. You check them and decide what changes.

1. Identify the subject: the plan, design, or decision to challenge. If the user didn't state one, use the plan of this conversation. If there is none yet, write the plan first and show it to the user.
2. Call `gemini_delegate` with `permission: "read-only"`, `cwd` set to the project folder, and a task that contains:
   - The whole plan, step by step. Gemini doesn't see this conversation, so a summary isn't enough.
   - The goal behind the plan, and the constraints that it must respect.
   - The paths of the files and folders that the plan touches, so that Gemini checks its claims against the code.
   - The role: a skeptical reviewer who looks for wrong assumptions, cases that the plan misses, risks, and simpler alternatives.
   - The report format: only objections, ordered by severity, each with the evidence, such as a file and a line, and a suggested change. Ask Gemini to say so plainly when it finds none, and not to restate or praise the plan.

   If the plan is in a file, or a diagram or a screenshot explains it, pass the paths in `files` or `images` instead of pasting them. For a hard design question, pass `thinking: "high"`.
3. A second opinion takes a few minutes. Recent versions of Claude Code run it as a background task and notify you with the result, so go on with work that doesn't depend on it. If the user is waiting only for the opinion, pass `mode: "wait"`.
4. Check each objection against the code yourself. Gemini can be wrong, and so can the plan.
5. Tell the user which objections hold, which don't and why, and how the plan should change. Don't change any file before the user agrees to the revised plan.

To compare two alternatives after Gemini has studied the code, send each one as a follow-up with the `sessionId` of the result and `fork: true`. Each fork starts from what Gemini already learned, and the two run at the same time.

If a call fails, run `gemini_status` and relay its diagnosis. If the Antigravity CLI isn't found, the user must install it from the [Antigravity quickstart](https://antigravity.google/docs/getting-started?tab=cli). A sign-in error means the user must complete the Google sign-in in the browser window that Antigravity opens, then retry.

## If the Gemini Sidekick tools aren't available

This skill is part of the Gemini Sidekick plugin, and the plugin includes the server. A missing `gemini_delegate` tool therefore means that the server didn't start, not that the user skipped an installation step. Don't try to reach Gemini another way. Tell the user that the Gemini Sidekick server isn't connected, and help them find the cause:

1. Ask the user to run `/mcp` and look at the `gemini` server of the `gemini-sidekick` plugin. If the server is listed as failed, `/reload-plugins` or a new session starts it again. If it's disabled, the user can enable it there.
2. If the server isn't listed at all, the installed copy of the plugin has no server. That happens when the plugin is loaded from the source repository instead of the marketplace. The fix is to install it with `claude plugin install gemini-sidekick@orihuelaconde`, after `claude plugin marketplace add OrihuelaConde/claude-plugins`.
3. If the session doesn't run on the user's own computer, the server can't start there. Gemini Sidekick needs Claude Code or Claude Desktop on the computer where the Antigravity CLI is installed.

A missing Antigravity CLI or sign-in doesn't hide the tools. In that case the tools are available and a call fails with an error that says what to install or where to sign in.
