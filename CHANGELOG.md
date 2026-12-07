# Changelog

This file records the notable changes in each release of Gemini Sidekick. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The release workflow publishes each version's section as its release notes.

## [Unreleased]

## [1.0.0] - 2026-12-07

### Added

- A follow-up with the `sessionId` of an earlier task works after a restart of the server or the agent. The server keeps the list of the sessions that it started in `gemini-sidekick-sessions.json`, in a folder of its own outside `~/.gemini`, and resumes them with `session/resume`. It refuses sessions that it didn't start, and continues a resumed session at no more than the default level unless the call gives one. Several servers can share the list.
- Background delegations. The server speaks MCP protocol revision 2026-07-28 next to the earlier ones, and the [MCP tasks extension](https://modelcontextprotocol.io/extensions/tasks/overview). With a client that runs MCP tasks, such as Claude Code v2.1.304 or later, `gemini_delegate` returns at once, the task runs in the background, and Claude gets the result as a notification, as with a subagent. `mode: "wait"` keeps the call waiting.
- Sign-in with a Gemini API key (`GEMINI_SIDEKICK_API_KEY`, and the optional API key in the Claude Desktop extension) or with Gemini Enterprise Agent Platform (`GEMINI_SIDEKICK_AUTH_METHOD=agent-platform`). The key reaches `agy` only through its environment. A task with an invalid key fails with a message that says so.
- `gemini_status` lists the thinking levels and the most recent sessions that a follow-up can continue.
- `gemini-sidekick doctor --help`, and clearer `doctor` messages for a missing value, an `agy` path that doesn't exist, and each sign-in method.

### Changed

- When Gemini stops after a denied operation, the server tells it what was denied and why, and asks it to continue, up to three times in a row. The third time, it asks for the final answer with what Gemini has found. Before, the task failed without output.
- Each denied operation in the result shows the reason, and a task that still fails says how to continue it with its `sessionId`.
- The instructions for `read-only` and `accept-edits` list the forms of command that the server accepts, and suggest one recursive command, such as `git grep -n` or `Get-ChildItem -Recurse`, instead of many small ones.
- The tool descriptions, the server instructions, and the `delegate` and `review` skills tell Claude to run a delegation in the background, as it does with a subagent, unless its next step needs the result. With a client without MCP tasks, that means `mode: "async"`. Before, Claude almost always blocked the conversation until Gemini answered.
- The server sends no response to a request that the client cancelled, as MCP asks. Before, it answered with error -32800.
- A write that Antigravity makes in the system's temporary directory without asking is no longer a violation of the permission level. The agent uses that directory as scratch space.
- The server recognizes a sign-in error by its message, such as "Authentication required", not by any message that contains "auth" or any error with code -32000.
- The sign-in error no longer mentions a link: Antigravity opens the browser itself and doesn't report one.
- The workflows use `actions/upload-artifact` and `actions/download-artifact` v7, which run on Node.js 24.
- Below `full-access`, the files of Antigravity that the agent may read outside the working directory are now only the server's own data directory and `~/.gemini/config`, and it may write only in the data directory, never to its `settings.json`. Before, the exception covered every folder named `.gemini`.
- The server keeps the last 200 tasks. Before, the list grew for as long as the server ran.
- The server stops `agy` when it receives SIGTERM, SIGINT, or SIGHUP on macOS and Linux.
- The description of `gemini_delegate` asks Claude to confirm with the user before it raises the permission level.

### Fixed

- Read-only commands with a backslash or an escaped quote in a quoted search pattern, such as `git grep -n "\.Files"`, were denied.
- The search pattern of `grep`, `rg`, `git grep`, `findstr`, and `Select-String` was checked as a path, so a pattern such as `\.Votes` was denied as a read outside the working directory, with a note that said so.
- `grep -o`, `rg -o`, and `git grep -o` were denied.
- `Where-Object` with a property and an operator, such as `Where-Object Path -notmatch 'obj'`, is now accepted.
- Some command lines that write files or start programs passed the read-only check: `git grep -O` with a program or inside a group such as `-nO`, `git grep --open-files-in-pager`, `find -fprintf` and `-fprint0`, a group such as `sort -uo`, Windows `sort /o`, PowerShell parentheses outside quotes, and typographic quotes, which PowerShell reads as quotes.
- More gaps in the read-only check, found in a review: non-breaking and other Unicode spaces, abbreviated long options such as `--out=` and `--ext-d`, `git cat-file --filters`, `file -C`, PowerShell provider paths such as `env:NAME` and `HKLM:\`, `cd` without a folder or with `-`, `~` after `=` or a comma, zsh `=name`, `findstr /d:` and `/g:` with folders outside, `rg --files` with a path outside, paths attached to short options such as `-f/etc/passwd`, and `dir /s` or `type /x` in PowerShell, where `/s` is a folder.
- `git --no-pager` and `git -P`, `git log --format=%h%n`, `rg --path-separator=/`, `sort -t/`, and the `-ea` alias of `Select-String` were denied.
- At `accept-edits`, Gemini could edit files outside the working directory. The server now denies it, and stops a task that does it without asking.
- Cancelling a task while the server resumed it after a denial could leave the new turn running. The server now resumes nothing after a cancellation and repeats the cancellation for up to 10 seconds. A task stopped for a violation isn't resumed either.
- The token usage of a turn that reports only part of it, and of turns that end with a state update (ACP version 2), was left out. The turn count counts only turns that report usage.
- The server never writes the API key to its log, its results, or `doctor`'s output, and doesn't pass `GEMINI_SIDEKICK_API_KEY` to the agent.
- On Windows, a read-only command with `%NAME%` in any argument is denied, because `cmd` expands it. Before, the check looked only at arguments that it took for paths.
- A group of short options with a letter that the check doesn't know, and `Sort-Object` with a parameter outside a short list, are denied instead of accepted.
- A follow-up sent while the previous task of the session was still stopping could start a second turn in the same session. The server now waits a few seconds for the first to end, and otherwise refuses the follow-up.
- The plugin's launcher finds the Windows executable from Git Bash, MSYS2, and Cygwin.
- A damaged session list is set aside as `.bad` instead of stopping the server from saving sessions.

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
