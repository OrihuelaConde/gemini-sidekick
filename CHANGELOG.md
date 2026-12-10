# Changelog

This file records the notable changes in each release of Gemini Sidekick. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The release workflow publishes each version's section as its release notes.

## [1.0.1] - 2026-12-10

### Security

- A read-only command could name the root of the disk, as in `ls /`, `grep -rn KEY /`, or `Get-ChildItem \ -Recurse`, and so list and search every folder below the `full-access` level. Version 1.0.0 accepted a lone `/` or `\` anywhere, to allow `sort -t/`. The server now accepts it only as the field separator of `sort`.
- On Windows, a read-only command could reach the folder above the working directory with `".. "`, because Windows drops the spaces at the end of a name, and another drive with a path such as `-fD:file`. In Git Bash, `a/\.\./\.\.` did the same.
- On Windows, `where.exe /r /Windows name` searched a folder at the root of the drive, because the server took `/Windows` for a switch. The server now knows the switches of `where.exe`, `sort.exe`, and `tree`, and reads anything else as a path.
- On Windows, `findstr /rc:text C:\file` and `where.exe ..:*` read outside the working directory. The server now accepts only the plain forms of the `findstr` switches, as in `/si /c:text`, and refuses the `folder:pattern` form of `where.exe`.
- `git diff --no-index` compared a file outside the working directory when an option took the `-S` before it as its own value. The server no longer accepts `git diff --no-index`.
- In PowerShell, a variable that the server didn't recognize, such as `$^` or `$é`, could hide `..` or the name of an option: `Get-Content ".$^./file"` read the folder above, and `git log "--out$^put=file"` wrote a file at the `read-only` level. The server now recognizes the variables of PowerShell and of POSIX shells with any name.
- In PowerShell, a read-only command line could read a file outside the working directory in three more ways: with text right after a closing quote, as in `Select-String "."C:\file`, which PowerShell reads as another argument; with a path that goes through a pipe or a variable, as in `echo C:\file | Get-Content` or `-OutVariable` and `@name`; and with `--%`, after which PowerShell expands `%NAME%`. The server reads a closing quote as PowerShell does, accepts only commands that filter text after a pipe, and refuses `@name`, `--%`, and the parameters that save a value in a variable.
- At `accept-edits`, Gemini could change `.git/config` and then run a program of its choice with a read-only command such as `git diff`. The server no longer lets a task below `full-access` change the files in `.git`.
- In PowerShell, a quoted `"-Pattern"`, a doubled quote, or a comma across a space made the server take a file outside the working directory for the search pattern of `Select-String`. `findstr /f:` read the files that a list named, and `git cat-file --text` ran a text conversion program that the repository configured.
- On Linux and macOS, `tree -Lo` wrote a file, `sort --files0-from` read the files that a pipe named, and in some shells a pattern such as `.[.]` matched the folder above.

### Fixed

- A file whose name holds the name of a tool, such as `Terminal.cs` or `ShellHelper.cs`, made the server take a read or an edit of it for a shell command, and deny it or stop the task. The server classifies a tool call by its kind and its tool, and no longer by a file name in its title.
- The progress and the list of tool calls of a task showed a path with a run of `../` when the task ran in another folder than the server. They show the path from the working directory of the task.
- A session that the server resumed lost its git worktree, so its tasks no longer reported the changes there.
- After a refused follow-up or a fork of a session that the server had just resumed, the next task ran with Antigravity's default model and thinking level instead of the session's.
- `worktree: true` failed in a repository whose path has a character outside ASCII, such as an accent, on Windows.
- An error of the agent with code -32601 or -32602 reached the client as a protocol error. It is now the result of the tool, which Claude can read.
- On Linux, two additional directories whose names differ only in case counted as one.
- `gemini-sidekick doctor --cwd` with a folder that doesn't exist ended with a stack trace.
- The server took the command line of a permission request only from the request. It also uses the one that the tool call reported before.
- The description of `thinking` named the agent's level as the default also with `GEMINI_SIDEKICK_DEFAULT_THINKING` set.
- The note about the permission level of a resumed session said "after a restart" also for a session that the server had released for lack of use.

## [1.0.0] - 2026-12-08

### Added

- A follow-up with the `sessionId` of an earlier task works after a restart of the server or the agent. The server keeps the list of the sessions that it started in `gemini-sidekick-sessions.json`, in a folder of its own outside `~/.gemini`, and resumes them with `session/resume`. It refuses sessions that it didn't start, and continues a resumed session with the model and the thinking level that it had, at no more than the default permission level unless the call gives one. Several servers can share the list.
- Background delegations. The server speaks MCP protocol revision 2026-07-28 next to the earlier ones, and the [MCP tasks extension](https://modelcontextprotocol.io/extensions/tasks/overview). With a client that runs MCP tasks, such as Claude Code v2.1.304 or later, `gemini_delegate` returns at once, the task runs in the background, and Claude gets the result as a notification, as with a subagent. `mode: "wait"` keeps the call waiting.
- Sign-in with a Gemini API key (`GEMINI_SIDEKICK_API_KEY`, and the optional API key in the Claude Desktop extension) or with Gemini Enterprise Agent Platform (`GEMINI_SIDEKICK_AUTH_METHOD=agent-platform`). The key reaches `agy` only through its environment, and the server never writes it to its log, its results, or `doctor`'s output. A task with an invalid key fails with a message that says so.
- Forks. With `fork: true` and a `sessionId`, a task runs in a new session that branches from that one, so Claude can explore alternatives in parallel from what Gemini already learned. The original session stays as it was.
- Images and files. `images` and `files` take the paths of screenshots, diagrams, diffs, logs, or specs, which the server reads and sends with the task. Their content doesn't go through Claude's context, and Gemini has them without a tool call.
- Additional directories. `additionalDirectories` names other folders that a task below `full-access` can read, but not change, such as a sibling repository.
- Approved commands. At `accept-edits`, `allowCommands` names the exact build, lint, or test command lines that Gemini can run to check its work, without `full-access`.
- Git worktree. When the user asks for it, `worktree: true` makes Gemini work in a worktree and a branch of its own, so its edits don't touch the user's checkout.
- Results in full, on request. `gemini_task_status` with `part` returns everything that Gemini wrote, every tool call, or the file changes as unified diffs. The same parts are MCP resources.
- The `second-opinion` skill, which asks Gemini to challenge a plan before Claude acts on it. For clients without skills, such as Claude Desktop, the server offers `delegate`, `review`, and `second-opinion` as MCP prompts.
- `gemini_status` reports the sign-in state, the plan, the models, and the thinking levels before the first task, and lists the recent sessions with their title, model, and last use, the ones of the current folder first. It warns about the Orchestrator and Claude models that Antigravity offers.
- `GEMINI_SIDEKICK_DEFAULT_THINKING`, and a matching setting in the Claude Desktop extension, sets the thinking level of new sessions.
- `gemini-sidekick logout` signs out of Antigravity, to sign in with another Google account.
- Experimental: with `GEMINI_SIDEKICK_ASK_USER=1`, a background task asks you before the server denies an operation, through an elicitation of its MCP task, and you allow it once or deny it.
- The status of a background task says what Gemini is doing and how many tool calls it made.
- `gemini-sidekick doctor --help`, and clearer `doctor` messages for a missing value, an `agy` path that doesn't exist, and each sign-in method.

### Changed

- When Gemini stops after a denied operation, the server tells it what was denied and why, and asks it to continue, up to three times in a row. The third time, it asks for the final answer with what Gemini has found. Before, the task failed without output.
- Each denied operation in the result shows the reason, and a task that still fails says how to continue it with its `sessionId`.
- The instructions for `read-only` and `accept-edits` list the forms of command that the server accepts, and suggest one recursive command, such as `git grep -n` or `Get-ChildItem -Recurse`, instead of many small ones.
- The tool descriptions, the server instructions, and the `delegate` and `review` skills tell Claude to run a delegation in the background, as it does with a subagent, unless its next step needs the result. With a client without MCP tasks, that means `mode: "async"`. Before, Claude almost always blocked the conversation until Gemini answered.
- The read-only check accepts `Where-Object` with a property and an operator, such as `Where-Object Path -notmatch 'obj'`.
- The server sends no response to a request that the client cancelled, as MCP asks. Before, it answered with error -32800.
- A write that Antigravity makes in the system's temporary directory without asking is no longer a violation of the permission level. The agent uses that directory as scratch space.
- The server recognizes a sign-in error by its message, such as "Authentication required", not by any message that contains "auth" or any error with code -32000.
- The sign-in error no longer mentions a link: Antigravity opens the browser itself and doesn't report one.
- The workflows use `actions/upload-artifact` and `actions/download-artifact` v7, which run on Node.js 24.
- Below `full-access`, the files of Antigravity that the agent may read outside the working directory are now only the server's own data directory and `~/.gemini/config`, and it may write only in the data directory, never to its `settings.json`. Before, the exception covered every folder named `.gemini`.
- The server asks Antigravity to release a session that no task used for 30 minutes (`GEMINI_SIDEKICK_SESSION_IDLE`). A follow-up resumes it.
- The report of a very long answer keeps its start and its end. Before, it kept only the end.
- The server keeps the last 200 tasks. Before, the list grew for as long as the server ran.
- The server stops `agy` when it receives SIGTERM, SIGINT, or SIGHUP on macOS and Linux.
- The description of `gemini_delegate` asks Claude to confirm with the user before it raises the permission level.
- The README is an overview with the installation and the first steps. The reference moved to one page per subject in `docs`.

### Fixed

- Read-only commands with a backslash or an escaped quote in a quoted search pattern, such as `git grep -n "\.Files"`, were denied.
- The search pattern of `grep`, `rg`, `git grep`, `findstr`, and `Select-String` was checked as a path, so a pattern such as `\.Votes` was denied as a read outside the working directory, with a note that said so.
- `grep -o`, `rg -o`, and `git grep -o` were denied.
- Some command lines that write files or start programs passed the read-only check: `git grep -O` with a program or inside a group such as `-nO`, `git grep --open-files-in-pager`, `find -fprintf` and `-fprint0`, a group such as `sort -uo`, Windows `sort /o`, PowerShell parentheses outside quotes, and typographic quotes, which PowerShell reads as quotes.
- More gaps in the read-only check, found in a review: non-breaking and other Unicode spaces, abbreviated long options such as `--out=` and `--ext-d`, `git cat-file --filters`, `file -C`, PowerShell provider paths such as `env:NAME` and `HKLM:\`, `cd` without a folder or with `-`, `~` after `=` or a comma, zsh `=name`, `findstr /d:` and `/g:` with folders outside, `rg --files` with a path outside, paths attached to short options such as `-f/etc/passwd`, and `dir /s` or `type /x` in PowerShell, where `/s` is a folder.
- `git --no-pager` and `git -P`, `git log --format=%h%n`, `rg --path-separator=/`, `sort -t/`, and the `-ea` alias of `Select-String` were denied.
- At `accept-edits`, Gemini could edit files outside the working directory. The server now denies it, and stops a task that does it without asking.
- The token usage of a turn that reports only part of it, and of turns that end with a state update (ACP version 2), was left out.
- On Windows, a read-only command with `%NAME%` in any argument is denied, because `cmd` expands it. Before, the check looked only at arguments that it took for paths.
- A group of short options with a letter that the check doesn't know, and `Sort-Object` with a parameter outside a short list, are denied instead of accepted.
- A follow-up sent while the previous task of the session was still stopping could start a second turn in the same session. The server now waits a few seconds for the first to end, and otherwise refuses the follow-up.
- A start of the agent that failed halfway, for example on a timeout, left the `agy` process running until the server exited.
- The plugin's launcher finds the Windows executable from Git Bash, MSYS2, and Cygwin.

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
