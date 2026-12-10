# Permission levels

Every task has a permission level, which decides what Gemini may do on your computer:

| Level | Reads and searches | Web fetches | File edits | Shell commands |
|---|---|---|---|---|
| `read-only` (default) | In the working directory and the additional directories | Allowed | Denied | Read-only commands |
| `accept-edits` | In the working directory and the additional directories | Allowed | In the working directory | Read-only commands, and the commands that you approved |
| `full-access` | Anywhere | Allowed | Allowed | Allowed |

## Reads outside the working directory

What Gemini reads goes to Google. Below `full-access`, the server therefore denies a read outside the working directory of the task, and a read-only command that names a path outside it, including `..`, a home directory, or an environment variable. To let Gemini read another folder, use that folder as the working directory, name it in `additionalDirectories`, or delegate with `full-access`. Two places are exceptions: Antigravity reads its own data directory, `~/.gemini/gemini-sidekick`, and your skills and rules in `~/.gemini/config`, and it reads the system's temporary directory without asking, so the server can't deny that. Antigravity also writes its scratch files to the temporary directory without asking, at every level. That is how the agent works, so the server lets it: such a write isn't a violation of the level, and the result lists the file under the files changed. Files in a working directory that is itself inside the temporary directory get no such exception. The rest of `~/.gemini`, where Antigravity and other Google tools keep sign-ins, a browser profile, and your own conversations, isn't part of the exception. At `accept-edits`, the server also denies an edit, move, or deletion outside the working directory.

## Read-only commands

Antigravity has no tool to list or search files, and uses the shell for both. Below `full-access`, the server therefore allows a fixed list of commands that only read: commands that list directories and print or search files, such as `ls`, `dir`, `cat`, `grep`, `rg`, `find`, `Get-ChildItem`, `Get-Content`, and `Select-String`, and `git status`, `diff`, `log`, `show`, `ls-files`, and `blame`. It denies every other command, and any command line with a redirection, a command substitution, a script block, parentheses outside quotes, a variable, a space other than a plain space or tab, a PowerShell provider path such as `env:NAME`, or an option that writes a file or starts another program, also when the option is abbreviated, as GNU tools and git allow. The server reads each command line both as a POSIX shell does and as PowerShell does, and accepts it only if both readings pass, so a quote that one shell treats as text and the other doesn't can't hide a second command. The search pattern of `grep`, `rg`, `git grep`, `findstr`, and `Select-String` isn't checked as a path, so a pattern such as `"\.Files"` is accepted. After a pipe, only commands that filter text pass, such as `Select-String`, `grep`, `sort`, and `Select-Object`, because a command such as `Get-Content` takes the names of the files to read from the pipe, where the server can't check them. `findstr` takes only its plain switches, such as `/si /c:text`, and `git diff --no-index` isn't accepted. At `accept-edits`, Gemini can't change the files in `.git`, because git runs the programs that its configuration and its hooks name.

## Additional directories

A task below `full-access` can name up to 8 other folders in `additionalDirectories`, such as a sibling repository or a shared library. Gemini can read them, and can't change them. The server refuses a drive, a network path, your home folder or a folder above it, and Antigravity's own folder, also when a symbolic link or a junction leads there. Gemini names the files there with absolute paths: a command can't move to an additional directory, and runs in the working directory or a folder below it. A follow-up keeps the folders of its session.

## Approved commands

At `accept-edits`, Gemini writes code that it can't build or test. To let it check its work without `full-access`, a task can name up to 10 exact command lines in `allowCommands`, such as `dotnet test` or `npm run lint`. The server allows a command only when its line is equal to one of them, apart from repeated spaces outside quotes, and only to run in the working directory itself. Each must be one plain command, without `;`, `|`, `&`, a redirection, braces, `$(`, or backticks. A build or a test run executes the project's code, which Gemini can edit at this level, so an approved command gives Gemini a way to run code in the working directory. Claude is told to pass only commands that you approved.

## Git worktree

When you ask for it, a new task at `accept-edits` or `full-access` works in a git worktree and a branch of its own (`worktree: true`), made from the last commit, so Gemini's edits don't touch your checkout while you or Claude work in it. The worktrees are in the `worktrees` folder of the server's state directory. The result says where the worktree is, what changed in it, and how to take or discard the changes. The server doesn't remove a worktree.

## Ask you instead of denying (experimental)

With `GEMINI_SIDEKICK_ASK_USER=1`, a background task asks you before the server denies an operation: Claude Code shows a dialog with the operation and the reason, and you allow it once or deny it. The task waits up to 5 minutes for the answer (`GEMINI_SIDEKICK_ASK_USER_WAIT`), and then the server denies the operation. The question is an elicitation of the MCP task, which Claude Code shows in interactive terminal sessions. In `claude -p`, the Agent SDK, and VS Code, Claude Code can't show it and cancels the task instead, so turn the setting on only where you can answer. A task asks at most 16 times.

## What happens after a denial

When the server denies an operation, Antigravity ends its turn without an answer. The server then tells Gemini what was denied and why, and asks it to continue without it. It does so up to three times in a row; the third time, it asks Gemini for its final answer with what it has found. If Gemini still stops without an answer, the task fails, and the result names the `sessionId` that continues it. The result lists each denied operation with its reason.

## How the server applies the level

Gemini Sidekick applies the level in three ways:

1. **It makes Antigravity ask.** On its own, Antigravity edits files in the working directory without asking. The server therefore starts the agent with a data directory of its own, `~/.gemini/gemini-sidekick`, whose `settings.json` sets `toolPermission` to `strict`. With that setting, Antigravity asks for permission before every edit and command, and the server answers each request according to the level. Your sign-in, skills, and rules are shared with your other Antigravity sessions. Your interactive Antigravity settings aren't affected, and delegated tasks don't read them: a default model or permission rules in the `settings.json` of your Antigravity CLI don't apply to delegated tasks. Antigravity also keeps the conversations and logs of delegated tasks in that directory, which stays on disk if you remove Gemini Sidekick. Delete `~/.gemini/gemini-sidekick` to remove them.
2. **It tells Gemini the level.** The task starts with instructions that state what the level allows, including the forms of command that the server accepts, so Gemini describes a change that it can't make instead of stopping without a word.
3. **It watches the task.** If the agent changes a file or runs a command that the level doesn't allow, and didn't ask first, the server stops the task and reports the operations in the result, marked as a warning.

The server always answers with a one-time option, so a decision never outlives its request. The server allows an operation that it can't classify only at the `full-access` level.

Gemini is told not to use subagents. Antigravity doesn't forward a subagent's permission requests to the server, so a subagent can't read, edit, or run anything in this mode, and its result arrives after the task ended.

The first two measures depend on Antigravity's behavior, which Google can change. The level is a safeguard, not a sandbox. For work on files that you can't afford to lose, use version control, and review what Gemini changed.
