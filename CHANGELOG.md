# Changelog

This file records the notable changes in each release of Gemini Sidekick. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The release workflow publishes each version's section as its release notes.

## [Unreleased]

### Added

- A follow-up with the `sessionId` of an earlier task works after a restart of the server or the agent. The server keeps the list of the sessions that it started in `gemini-sidekick-sessions.json` and resumes them with `session/resume`. It refuses sessions that it didn't start.
- Sign-in with a Gemini API key (`GEMINI_SIDEKICK_API_KEY`, and the optional API key in the Claude Desktop extension) or with Gemini Enterprise Agent Platform (`GEMINI_SIDEKICK_AUTH_METHOD=agent-platform`). The key reaches `agy` only through its environment. A task with an invalid key fails with a message that says so.

### Changed

- When Gemini stops after a denied operation, the server tells it what was denied and why, and asks it to continue, up to three times in a row. The third time, it asks for the final answer with what Gemini has found. Before, the task failed without output.
- Each denied operation in the result shows the reason, and a task that still fails says how to continue it with its `sessionId`.
- The instructions for `read-only` and `accept-edits` list the forms of command that the server accepts, and suggest one recursive command, such as `git grep -n` or `Get-ChildItem -Recurse`, instead of many small ones.
- The server recognizes a sign-in error by its message, such as "Authentication required", not by any message that contains "auth" or any error with code -32000.
- The sign-in error no longer mentions a link: Antigravity opens the browser itself and doesn't report one.
- The workflows use `actions/upload-artifact` and `actions/download-artifact` v7, which run on Node.js 24.

### Fixed

- Read-only commands with a backslash or an escaped quote in a quoted search pattern, such as `git grep -n "\.Files"`, were denied.
- The search pattern of `grep`, `rg`, `git grep`, `findstr`, and `Select-String` was checked as a path, so a pattern such as `\.Votes` was denied as a read outside the working directory, with a note that said so.
- `grep -o`, `rg -o`, and `git grep -o` were denied.
- `Where-Object` with a property and an operator, such as `Where-Object Path -notmatch 'obj'`, is now accepted.
- Some command lines that write files or start programs passed the read-only check: `git grep -O` with a program or inside a group such as `-nO`, `git grep --open-files-in-pager`, `find -fprintf` and `-fprint0`, a group such as `sort -uo`, Windows `sort /o`, PowerShell parentheses outside quotes, and typographic quotes, which PowerShell reads as quotes.

## [0.1.0] - 2026-12-01

### Added

- MCP server that delegates tasks to Google Gemini through the official Antigravity CLI (`agy acp`), over the Agent Client Protocol, versions 1 and 2.
- Tools `gemini_delegate`, `gemini_task_status`, `gemini_task_cancel`, and `gemini_status`.
- Permission levels `read-only`, `accept-edits`, and `full-access`, which decide how the server answers the agent's permission requests.
- `doctor` command that checks the Antigravity installation and sign-in.
- Native executables and Claude Desktop extensions (`.mcpb`) for Windows, macOS, and Linux, on x64 and arm64.
- Claude Code plugin with the server for every system and the `delegate` and `review` skills.
- The Gemini Sidekick icon in the README, the Claude Desktop extension, and the plugin's listing.
- `thinking` parameter in `gemini_delegate`, which selects how much the model reasons.
- Permission enforcement for Antigravity, which edits files in the working directory without asking. The server starts the agent with its own data directory, where `toolPermission` is `strict`, tells Gemini the permission level of each task, and stops a task that changes something beyond its level. If the server can't prepare that directory, it starts no task instead of running without the safeguard. When the safeguard is off, `gemini_status` and the result of each task say so.
- Below `full-access`, reads and read-only commands stay in the working directory of the task.
- Commands that only read, such as `ls`, `grep`, and `git diff`, are allowed at every permission level, because Antigravity lists and searches files through the shell.
