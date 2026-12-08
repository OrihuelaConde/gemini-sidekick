<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-on-dark.svg">
    <img src="assets/logo-on-light.svg" alt="" width="120">
  </picture>
  <br>
  Gemini Sidekick
</h1>

Gemini Sidekick lets Claude delegate tasks to Google Gemini models. It is a local Model Context Protocol (MCP) server that acts as an Agent Client Protocol (ACP) client of the official Antigravity CLI (`agy acp`), and it uses the Google sign-in that the Antigravity CLI already has on your computer. It works in Claude Desktop and in Claude Code.

```text
Claude Code or Claude Desktop
  └─ gemini-sidekick          MCP server over stdio
       └─ agy acp             official Antigravity ACP agent, unmodified
            └─ Gemini models
```

## Features

- Delegates whole tasks, such as reviews, investigations, and implementations, to Gemini. Antigravity runs each task as an autonomous agent with its own tools.
- Waits for the result, or runs tasks in the background while Claude keeps working.
- Limits what Gemini can do with three permission levels. The default level is read-only, and the server makes Antigravity ask before every edit and command.
- Selects the model and its thinking level per task.
- Keeps Gemini's context between tasks when Claude sends a follow-up to the same session, and forks a session to explore alternatives in parallel.
- Shows Gemini images and files that Claude names by path, without spending Claude's context on them.
- Lets Gemini read other folders, run the build and test commands that you approve, or work in a git worktree, without full access.
- Never reads or stores Google credentials. The Antigravity CLI performs the sign-in and keeps the tokens.
- Ships as one native executable per platform: there's no .NET runtime to install.

## Install

Before you install Gemini Sidekick, install the Antigravity CLI and sign in, as described in [Requirements](#requirements).

In Claude Code, install the plugin, as described in [Claude Code](#claude-code). For Claude Desktop, find your system in the following table and download the extension. The last column has the executable on its own, to register the server yourself. Each link downloads the file from the latest release.

| System | Claude Desktop | Executable only |
|--------|----------------|-----------------|
| Windows (x64) | [Download (.mcpb)][win-x64-mcpb] | [Download (.zip)][win-x64-zip] |
| Windows (arm64) | [Download (.mcpb)][win-arm64-mcpb] | [Download (.zip)][win-arm64-zip] |
| macOS with Apple Silicon | [Download (.mcpb)][osx-arm64-mcpb] | [Download (.tar.gz)][osx-arm64-tgz] |
| macOS with an Intel processor | [Download (.mcpb)][osx-x64-mcpb] | [Download (.tar.gz)][osx-x64-tgz] |
| Linux (x64) | [Download (.mcpb)][linux-x64-mcpb] | [Download (.tar.gz)][linux-x64-tgz] |
| Linux (arm64) | [Download (.mcpb)][linux-arm64-mcpb] | [Download (.tar.gz)][linux-arm64-tgz] |

To check which Mac you have, choose **Apple menu > About This Mac**. A **Chip** line that starts with Apple, such as Apple M2, means Apple Silicon. A **Processor** line that names Intel means an Intel processor.

Claude Desktop for Linux is a beta for Ubuntu and Debian.

To verify a download, compare its SHA-256 hash with the one in `SHA256SUMS.txt`, on the [releases page](https://github.com/OrihuelaConde/gemini-sidekick/releases/latest).

The executables aren't code-signed, so your system may warn you the first time that you run a downloaded file:

- **Windows:** If Microsoft Defender SmartScreen shows "Windows protected your PC", click **More info**, and then click **Run anyway**.
- **macOS:** If macOS says that it can't verify the developer of a downloaded executable, remove the quarantine attribute with `xattr -d com.apple.quarantine PATH_TO_EXECUTABLE`.

The Claude Code plugin doesn't trigger these warnings, because Claude Code installs it with Git.

[win-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-win-x64.mcpb
[win-x64-zip]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-win-x64.zip
[win-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-win-arm64.mcpb
[win-arm64-zip]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-win-arm64.zip
[osx-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-osx-arm64.mcpb
[osx-arm64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-osx-arm64.tar.gz
[osx-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-osx-x64.mcpb
[osx-x64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-osx-x64.tar.gz
[linux-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-linux-x64.mcpb
[linux-x64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-linux-x64.tar.gz
[linux-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-linux-arm64.mcpb
[linux-arm64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v0.1.0/gemini-sidekick-0.1.0-linux-arm64.tar.gz

### Claude Desktop

To add Gemini Sidekick to Claude Desktop, install its extension:

1. Download the extension for your system from the table in [Install](#install).
2. Open the file. Claude Desktop shows the extension's details.
3. Click **Install**.
4. Optional: In the extension's settings, set the path of the `agy` executable, the default permission level, the default model, and a Gemini API key to use instead of the Google sign-in.

### Claude Code

To add Gemini Sidekick to Claude Code, install the `gemini-sidekick` plugin from the `orihuelaconde` marketplace. The plugin includes the server for your system and two skills, so there's nothing to download. First, add the marketplace:

```bash
claude plugin marketplace add OrihuelaConde/claude-plugins
```

Then install the plugin:

```bash
claude plugin install gemini-sidekick@orihuelaconde
```

To confirm that the server is connected, run `/mcp` in a session and look for `plugin:gemini-sidekick:gemini`.

The skills tell Claude how to write a task for Gemini and which permission level to choose. The server works without them.

### Claude Code without the plugin

To register only the server, without the skills, follow these steps:

1. Download the archive for your system from the table in [Install](#install), and extract it to a folder that you keep.
2. Run the following command:

   ```bash
   claude mcp add gemini-sidekick -- PATH_TO_EXECUTABLE
   ```

   Replace `PATH_TO_EXECUTABLE` with the full path of `gemini-sidekick` (or `gemini-sidekick.exe` on Windows) in that folder.

### Check the setup

To verify that the server can reach Antigravity, run the `doctor` command of the executable. This applies to a manual installation, where you know the path of the executable. With the Claude Code plugin or the Claude Desktop extension, ask Claude to call `gemini_status` instead, which makes the same checks.

```bash
gemini-sidekick doctor
```

The command finds `agy`, starts the ACP agent, and creates a session. If the agent needs a sign-in, it opens a browser window. The first start of the agent can take up to a minute.

To test a full round trip, send a prompt:

```bash
gemini-sidekick doctor --prompt "Say hello in one sentence"
```

## Use

Ask Claude to delegate in plain language, for example "ask Gemini to review this diff" or "have Gemini investigate why the import job is slow". The plugin adds three skills to Claude Code:

| Skill | Purpose |
|---|---|
| `/gemini-sidekick:delegate TASK` | Delegates a task and reports the result |
| `/gemini-sidekick:review [TARGET]` | Asks Gemini for a read-only code review |
| `/gemini-sidekick:second-opinion [PLAN]` | Asks Gemini to challenge a plan before Claude acts on it, and reports the objections that hold |

Clients without skills, such as Claude Desktop, get the same three as MCP prompts, which you pick from the client's menu: `delegate`, `review`, and `second-opinion`.

### Tools

| Tool | Purpose |
|---|---|
| `gemini_delegate` | Starts a task. Runs it in the background where the client supports MCP tasks, and waits for the result elsewhere; `mode` chooses `wait` or `async`. Accepts `task`, `title`, `cwd`, `permission`, `model`, `thinking`, `sessionId`, `fork`, `images`, `files`, `additionalDirectories`, `allowCommands`, `worktree`, `mode`, and `timeoutSeconds`. |
| `gemini_task_status` | Returns the state, tool activity, and output of a task. `waitSeconds` blocks until the task finishes. `part` returns one part in full: `output`, `tools`, or `diff`. |
| `gemini_task_cancel` | Stops a running task. |
| `gemini_status` | Reports the agent installation, the models and thinking levels, the configuration, every task of the session, and the recent sessions that a follow-up can continue. |

Gemini doesn't see Claude's conversation. Each task runs in its own Antigravity session with only the task text. To send a follow-up that keeps Gemini's context, Claude passes the `sessionId` of the earlier task. The server keeps a list of the sessions that it started, so a follow-up also works after Claude or the agent restarts: the server resumes the session in Antigravity, which keeps the conversation. A `sessionId` that Gemini Sidekick didn't start, such as one of your own Antigravity conversations, is refused. After a restart, a session continues at the level of its last task, capped at the default level. To continue at a higher level, Claude passes `permission` again.

#### Sessions and forks

`gemini_status` lists the recent sessions with their title, model, and last use, and the ones of the current folder first. After a restart, Antigravity resumes a session with its default model and thinking level, so the server selects again the ones that the session used, unless the follow-up names others. The server asks Antigravity to release a session that no task used for 30 minutes (`GEMINI_SIDEKICK_SESSION_IDLE`). A follow-up resumes it.

With `fork: true` and a `sessionId`, a task runs in a new session that branches from that one. Gemini keeps what it learned there, and the original session stays as it was. Claude can so ask for two approaches from the same investigation, and run them at the same time. Antigravity sends the earlier conversation to the model again for the fork, which counts as input tokens.

#### Images and files

Claude passes the paths of up to 5 images (PNG, JPEG, WebP, or GIF, up to 4 MB each) in `images`, and of up to 10 text files (up to 256 KB each) in `files`. The server reads them and sends them with the task, so their content doesn't go through Claude's context, and Gemini has them without a tool call. An attachment goes to Google like anything that Gemini reads, so below `full-access` it must be inside the working directory or an additional directory, and a symbolic link or a junction in its path must not lead outside them.

#### Results in full

The report of a task shortens an answer of more than 60,000 characters: it keeps the start and the end. It lists the files that Gemini changed, not their content. The rest is available on request, so that it doesn't fill Claude's context: `gemini_task_status` with `part: "output"` returns everything that Gemini wrote, `"tools"` every tool call with its command, files, and denial, and `"diff"` the file changes that Antigravity reported, as unified diffs. The same parts are MCP resources, at `gemini-sidekick://tasks/TASK_ID/output`, `/tools`, and `/diff`.

#### Background tasks

A task takes from half a minute to several minutes, so a delegation runs in the background where the client allows it, as a subagent does:

- **Claude Code v2.1.304 or later, and the desktop app v2.1.331 or later**: the server answers `gemini_delegate` with an [MCP task](https://modelcontextprotocol.io/extensions/tasks/overview). The call returns at once, the task shows in `/tasks`, where you can stop it, and Claude gets the result as a notification when Gemini ends. You keep using the conversation meanwhile. Claude passes `mode: "wait"` when its next step needs the result. This uses MCP protocol revision 2026-07-28, which Claude Code negotiates by itself; see [MCP tasks in Claude Code](https://code.claude.com/docs/en/mcp) for the conditions and for the settings that make Claude wait instead.
- **Other clients**: the call waits for the result. The tool descriptions and the `delegate` skill tell Claude to call it with `mode: "async"`, which returns a `taskId` at once, and not to wrap the call in a subagent of its own, which would spend your Claude tokens only to wait. Nothing notifies Claude when such a task ends, so Claude collects the result with `gemini_task_status`, or you ask it for the result. Claude Code also moves any MCP call that runs longer than two minutes to the background by itself.

A wait that times out doesn't cancel the task. The task keeps running, and `gemini_task_status` returns the result later. Tasks live in the memory of the server process, so they end when Claude closes the server.

### Permission levels

Every task has a permission level, which decides what Gemini may do on your computer:

| Level | Reads and searches | Web fetches | File edits | Shell commands |
|---|---|---|---|---|
| `read-only` (default) | In the working directory and the additional directories | Allowed | Denied | Read-only commands |
| `accept-edits` | In the working directory and the additional directories | Allowed | In the working directory | Read-only commands, and the commands that you approved |
| `full-access` | Anywhere | Allowed | Allowed | Allowed |

What Gemini reads goes to Google. Below `full-access`, the server therefore denies a read outside the working directory of the task, and a read-only command that names a path outside it, including `..`, a home directory, or an environment variable. To let Gemini read another folder, use that folder as the working directory, name it in `additionalDirectories`, or delegate with `full-access`. Two places are exceptions: Antigravity reads its own data directory, `~/.gemini/gemini-sidekick`, and your skills and rules in `~/.gemini/config`, and it reads the system's temporary directory without asking, so the server can't deny that. Antigravity also writes its scratch files to the temporary directory without asking, at every level. That is how the agent works, so the server lets it: such a write isn't a violation of the level, and the result lists the file under the files changed. Files in a working directory that is itself inside the temporary directory get no such exception. The rest of `~/.gemini`, where Antigravity and other Google tools keep sign-ins, a browser profile, and your own conversations, isn't part of the exception. At `accept-edits`, the server also denies an edit, move, or deletion outside the working directory.

Antigravity has no tool to list or search files, and uses the shell for both. Below `full-access`, the server therefore allows a fixed list of commands that only read: commands that list directories and print or search files, such as `ls`, `dir`, `cat`, `grep`, `rg`, `find`, `Get-ChildItem`, `Get-Content`, and `Select-String`, and `git status`, `diff`, `log`, `show`, `ls-files`, and `blame`. It denies every other command, and any command line with a redirection, a command substitution, a script block, parentheses outside quotes, a variable, a space other than a plain space or tab, a PowerShell provider path such as `env:NAME`, or an option that writes a file or starts another program, also when the option is abbreviated, as GNU tools and git allow. The server reads each command line both as a POSIX shell does and as PowerShell does, and accepts it only if both readings pass, so a quote that one shell treats as text and the other doesn't can't hide a second command. The search pattern of `grep`, `rg`, `git grep`, `findstr`, and `Select-String` isn't checked as a path, so a pattern such as `"\.Files"` is accepted.

**Additional directories.** A task below `full-access` can name up to 8 other folders in `additionalDirectories`, such as a sibling repository or a shared library. Gemini can read them, and can't change them. The server refuses a drive, a network path, your home folder or a folder above it, and Antigravity's own folder, also when a symbolic link or a junction leads there. Gemini names the files there with absolute paths: a command can't move to an additional directory, and runs in the working directory or a folder below it. A follow-up keeps the folders of its session.

**Approved commands.** At `accept-edits`, Gemini writes code that it can't build or test. To let it check its work without `full-access`, a task can name up to 10 exact command lines in `allowCommands`, such as `dotnet test` or `npm run lint`. The server allows a command only when its line is equal to one of them, apart from repeated spaces outside quotes, and only to run in the working directory itself. Each must be one plain command, without `;`, `|`, `&`, a redirection, braces, `$(`, or backticks. A build or a test run executes the project's code, which Gemini can edit at this level, so an approved command gives Gemini a way to run code in the working directory. Claude is told to pass only commands that you approved.

**Git worktree.** When you ask for it, a new task at `accept-edits` or `full-access` works in a git worktree and a branch of its own (`worktree: true`), made from the last commit, so Gemini's edits don't touch your checkout while you or Claude work in it. The worktrees are in the `worktrees` folder of the server's state directory. The result says where the worktree is, what changed in it, and how to take or discard the changes. The server doesn't remove a worktree.

**Asking you instead of denying (experimental).** With `GEMINI_SIDEKICK_ASK_USER=1`, a background task asks you before the server denies an operation: Claude Code shows a dialog with the operation and the reason, and you allow it once or deny it. The task waits up to 5 minutes for the answer (`GEMINI_SIDEKICK_ASK_USER_WAIT`), and then the server denies the operation. The question is an elicitation of the MCP task, which Claude Code shows in interactive terminal sessions. In `claude -p`, the Agent SDK, and VS Code, Claude Code can't show it and cancels the task instead, so turn the setting on only where you can answer. A task asks at most 16 times.

When the server denies an operation, Antigravity ends its turn without an answer. The server then tells Gemini what was denied and why, and asks it to continue without it. It does so up to three times in a row; the third time, it asks Gemini for its final answer with what it has found. If Gemini still stops without an answer, the task fails, and the result names the `sessionId` that continues it. The result lists each denied operation with its reason.

Gemini Sidekick applies the level in three ways:

1. **It makes Antigravity ask.** On its own, Antigravity edits files in the working directory without asking. The server therefore starts the agent with a data directory of its own, `~/.gemini/gemini-sidekick`, whose `settings.json` sets `toolPermission` to `strict`. With that setting, Antigravity asks for permission before every edit and command, and the server answers each request according to the level. Your sign-in, skills, and rules are shared with your other Antigravity sessions. Your interactive Antigravity settings aren't affected, and delegated tasks don't read them: a default model or permission rules in the `settings.json` of your Antigravity CLI don't apply to delegated tasks. Antigravity also keeps the conversations and logs of delegated tasks in that directory, which stays on disk if you remove Gemini Sidekick. Delete `~/.gemini/gemini-sidekick` to remove them.
2. **It tells Gemini the level.** The task starts with instructions that state what the level allows, including the forms of command that the server accepts, so Gemini describes a change that it can't make instead of stopping without a word.
3. **It watches the task.** If the agent changes a file or runs a command that the level doesn't allow, and didn't ask first, the server stops the task and reports the operations in the result, marked as a warning.

The server always answers with a one-time option, so a decision never outlives its request. The server allows an operation that it can't classify only at the `full-access` level.

Gemini is told not to use subagents. Antigravity doesn't forward a subagent's permission requests to the server, so a subagent can't read, edit, or run anything in this mode, and its result arrives after the task ended.

The first two measures depend on Antigravity's behavior, which Google can change. The level is a safeguard, not a sandbox. For work on files that you can't afford to lose, use version control, and review what Gemini changed.

## Configure

The server reads its configuration from environment variables. In Claude Desktop, the extension's settings cover the agent path, the default permission level, the default model, and the API key. In Claude Code, set them in your user environment, because the plugin's server inherits the environment of Claude Code.

| Variable | Default | Purpose |
|---|---|---|
| `GEMINI_SIDEKICK_AGY_PATH` | `agy` | Agent executable, as a name on `PATH` or a full path |
| `GEMINI_SIDEKICK_AGY_ARGS` | `acp` | Arguments that start the agent in ACP mode |
| `GEMINI_SIDEKICK_AGY_DATA_DIR` | `gemini-sidekick` | Agent data directory under `~/.gemini` where the server writes the settings that make Antigravity ask for permission. Must be a plain folder name that Antigravity doesn't use itself; if the server can't prepare the directory, it starts no task. `none` leaves Antigravity's own settings in use, which disables that safeguard. Custom `GEMINI_SIDEKICK_AGY_ARGS` also disable it unless you set this variable. While it's disabled, `gemini_status` and each task result show a warning. |
| `GEMINI_SIDEKICK_AUTH_METHOD` | `oauth-personal` | ACP sign-in method. `oauth-personal` and `oauth-business` sign in with Google in the browser when the agent asks. `gemini-api-key` and `agent-platform` sign in as soon as the agent starts; see [Sign in with an API key](#sign-in-with-an-api-key) |
| `GEMINI_SIDEKICK_API_KEY` | None | Gemini API key for the `gemini-api-key` method, which it selects unless `GEMINI_SIDEKICK_AUTH_METHOD` says otherwise |
| `GEMINI_SIDEKICK_STATE_DIR` | `%LOCALAPPDATA%\gemini-sidekick` on Windows, `~/Library/Application Support/gemini-sidekick` on macOS, `~/.local/share/gemini-sidekick` on Linux | Directory of `gemini-sidekick-sessions.json`, the list of sessions that the server can resume after a restart. `none` keeps the list in memory only |
| `GEMINI_SIDEKICK_DEFAULT_PERMISSION` | `read-only` | Permission level for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_MODEL` | Agent's current model | Model for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_THINKING` | Agent's current level | Thinking level for new sessions that don't specify one, such as `low` or `high` |
| `GEMINI_SIDEKICK_DEFAULT_WAIT` | `240` | Seconds that a blocking delegation waits |
| `GEMINI_SIDEKICK_SESSION_IDLE` | `1800` | Seconds after which the server asks the agent to release a session that no task uses |
| `GEMINI_SIDEKICK_ASK_USER` | Off | `1` makes a background task ask you before the server denies an operation. Experimental; see [Permission levels](#permission-levels) |
| `GEMINI_SIDEKICK_ASK_USER_WAIT` | `300` | Seconds that a task waits for your answer |
| `GEMINI_SIDEKICK_START_TIMEOUT` | `120` | Seconds to wait for the agent to start |
| `GEMINI_SIDEKICK_LOGIN_WAIT` | `120` | Seconds that a delegation waits for you to complete the Google sign-in |
| `GEMINI_SIDEKICK_LOG_LEVEL` | `info` | `warn`, `info`, `debug`, or `trace` |
| `GEMINI_SIDEKICK_LOG_FILE` | None | File that receives a copy of the log |

### Sign in with another Google account

Antigravity keeps one sign-in for your user on the computer. To change the account, sign out and let the next task open the browser for the new sign-in:

```bash
gemini-sidekick logout
```

The Antigravity app and other tools that use the Antigravity CLI share that sign-in, so the command signs them out too. It asks before it does so; `--yes` skips the question.

### Sign in with an API key

By default, Antigravity uses your Google sign-in, and the usage counts against your Antigravity plan. To use a Gemini API key instead, which bills the requests to its Google Cloud project, set `GEMINI_SIDEKICK_API_KEY` to a key from [Google AI Studio](https://aistudio.google.com/apikey). The server passes the key to `agy` through the environment of the agent process, as `GEMINI_API_KEY`, and never writes it to a request, a log, or a result. Your Google sign-in stays as it is for your other Antigravity sessions.

To use Gemini Enterprise Agent Platform, formerly Vertex AI, set `GEMINI_SIDEKICK_AUTH_METHOD` to `agent-platform`, set `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION`, and sign in with `gcloud auth application-default login`.

Antigravity accepts any API key at sign-in and checks it with the first request. A task with an invalid key fails, and the result says that the service rejected the key.

## Terms of service

The [Antigravity additional terms](https://antigravity.google/terms) permit this design. Clause 6 allows running the unmodified Antigravity harness through its supported interfaces, and names "calling it as a tool or subagent from another harness" as a permitted use, along with wrapping it through the Agent Client Protocol.

The same clause prohibits three things. Gemini Sidekick is built to stay clear of each one:

| The terms prohibit | What Gemini Sidekick does |
|---|---|
| Using Antigravity credentials, such as OAuth tokens, in third-party software outside the official runtime | It never reads, stores, or forwards Antigravity's credentials. `agy` performs the Google sign-in and keeps the tokens. A Gemini API key that you set goes only to `agy`, through its environment. |
| Modifying or bypassing the runtime, or using the harness as a raw model proxy for an external agent loop or inference backend | It starts the unmodified `agy acp` binary and delegates whole tasks. Antigravity runs its own agent loop with its own tools, system prompt, and sandbox. The server exposes no completion-style interface and no way to turn the agent's tools off. |
| Sharing, pooling, or reselling individual entitlements across users | It runs on your computer with your own sign-in, for a single user. |

Keep your own usage inside those limits. Delegate tasks for the agent to carry out, and don't script the tools into a loop that uses Gemini as a text-generation backend for another agent.

According to the terms, a violation can lead to a suspension of Antigravity access, with an appeal path, and doesn't affect the rest of the Google account. This section describes the project's design and isn't legal advice. Read the terms yourself, because they change.

## Privacy

Gemini Sidekick runs on your computer and has no network code of its own. It passes each task's text and working directory to the Antigravity CLI over standard input and output. The Antigravity CLI sends the task, and the files that the agent reads while it works, to Google under your Antigravity account and Google's terms.

The server collects no telemetry and keeps tasks only in memory. On disk, it keeps only the list of the sessions that it started, with their working directory, additional directories, permission level, model, the title of their first task, and the time of their last use, in `gemini-sidekick-sessions.json`, in a folder of its own outside `~/.gemini` (see `GEMINI_SIDEKICK_STATE_DIR`). It writes a log file only if you set `GEMINI_SIDEKICK_LOG_FILE`. At the `trace` level, that log contains the full text of tasks and results.

## Requirements

- Windows 10 or later, macOS, or Linux, on an x64 or arm64 processor.
- The [Antigravity CLI](https://antigravity.google/docs/getting-started?tab=cli) for your system, with ACP support. The Antigravity desktop app doesn't include the CLI. To install it on macOS or Linux, run the following command:

  ```bash
  curl -fsSL https://antigravity.google/cli/install.sh | bash
  ```

  To install it on Windows, run the following command in PowerShell:

  ```powershell
  irm https://antigravity.google/cli/install.ps1 | iex
  ```

  To check the installation, run `agy acp --help`.
- A completed sign-in in the Antigravity CLI. To sign in, run `agy` once, or run `agy acp --login`.

Gemini Sidekick has been verified with `agy` 1.5.14 on Windows x64. The builds for the other systems pass the same tests against a scripted agent.

### Claude Desktop on Windows keeps its own `%LOCALAPPDATA%`

Claude Desktop for Windows is a packaged app. Windows redirects the new files and folders that a packaged app and the programs that it starts create in `%LOCALAPPDATA%`: they land in `%LOCALAPPDATA%\Packages\Claude_...\LocalCache\Local`, and other programs don't see them. The packaged app still reads what was already in the real folder. Two things follow:

- Install the Antigravity CLI from your own terminal, not from a Claude session. An `agy` that a Claude session installs exists only for Claude Desktop.
- The server that Claude Desktop starts keeps its list of sessions and its git worktrees in that private folder. A server that another client starts, such as Claude Code in a terminal, has its own list, so a follow-up from one doesn't find a session of the other. `git worktree list` shows the real path of a worktree. To share the folder, set `GEMINI_SIDEKICK_STATE_DIR` to a folder outside `%LOCALAPPDATA%`.

## Troubleshoot

- **`Could not find 'agy'`:** The server looks for `agy` on the `PATH`, and then in the folder where the Antigravity installer puts it: `%LOCALAPPDATA%\agy\bin` on Windows, and `~/.local/bin` on macOS and Linux. If your copy is elsewhere, set `GEMINI_SIDEKICK_AGY_PATH`, or the agent path in the extension's settings, to the full path of the executable. To find it, run `where.exe agy` on Windows or `which agy` on macOS and Linux.
- **The first delegation is slow:** The agent starts on the first task and stays running for the rest of the session. A cold start can take up to a minute.
- **Sign-in errors:** If the Antigravity CLI has no sign-in, the first delegation opens a browser window for it and waits up to two minutes. Complete the Google sign-in there. If the wait runs out, the sign-in stays open, and the next delegation works once you finish it. Alternatively, run `agy acp --login` in a terminal.
- **Unexpected behavior:** Set `GEMINI_SIDEKICK_LOG_LEVEL` to `trace` and `GEMINI_SIDEKICK_LOG_FILE` to a file path. The log records every JSON-RPC message of both protocols. The agent writes its own log in its data directory, `~/.gemini/gemini-sidekick`.

Optional: if you use T3 Code on Windows and haven't installed the Antigravity CLI, the server finds the copy of `agy` that T3 Code keeps under `%USERPROFILE%\.t3\tools\antigravity-acp`. That copy moves when T3 Code updates, so install the Antigravity CLI for a stable setup.

## How it works

- **One process, two protocols.** `JsonRpcConnection` implements newline-delimited JSON-RPC 2.0 once. The MCP server side and the ACP client side both use it.
- **ACP versions 1 and 2.** The client offers protocol version 2 and follows the version that the agent selects. If the agent rejects the offer, the client restarts it and offers version 1.
- **One agent, many sessions.** A single `agy acp` process serves every task. It starts on first use and restarts after a crash.
- **Process lifetime.** On Windows the agent joins a job object, so it can't outlive the server. On a normal shutdown the server stops the agent's worker processes first, which gives the launcher the chance to delete its temporary files.
- **No client-side tools.** The client declares no file system or terminal capability. Antigravity uses its own tools and its own sandbox, and asks for permission through the protocol.

The source is organized as follows:

| Path | Content |
|---|---|
| `src/GeminiSidekick/JsonRpc` | JSON-RPC transport |
| `src/GeminiSidekick/Mcp` | MCP server and tool definitions |
| `src/GeminiSidekick/Acp` | ACP client and agent process management |
| `src/GeminiSidekick/Tasks` | Task registry, permission policy, and result rendering |
| `tests/FakeAcpAgent` | Scripted ACP agent that speaks versions 1 and 2 |
| `tests/GeminiSidekick.Tests` | Integration tests that drive the server over MCP |
| `plugin` | Claude Code plugin: manifest and skills |
| `packaging/plugin` | Launcher and script that add the server for every system to the plugin |
| `packaging/mcpb` | Manifest and pack script of the Claude Desktop extension |

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and the [Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) for your system. To run the tests, publish the server, and pack the Claude Desktop extension, run these commands from the repository root:

```bash
dotnet test
```

```bash
dotnet publish src/GeminiSidekick -c Release -r win-x64 -o out
```

```bash
pwsh packaging/mcpb/pack.ps1 -Rid win-x64 -PublishDir out
```

The `dist` branch holds the plugin as Claude Code installs it. A workflow rebuilds it from each published release: the content of `plugin`, plus the executables and the MCP configuration that starts them.

Replace `win-x64` with the runtime identifier of your system: `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, or `linux-arm64`. Native AOT builds only for the system it runs on.

On Windows, the Native AOT linker finds Visual Studio through `vswhere.exe`. If `dotnet publish` fails with error MSB3073 and says that `vswhere.exe` isn't recognized, add `C:\Program Files (x86)\Microsoft Visual Studio\Installer` to `PATH` and publish again.

The tests start the server against a scripted ACP agent, so they don't need Antigravity or a Google account. The project treats warnings as errors and enables the Native AOT analyzers, so a build fails on code that isn't compatible with Native AOT.

## Limitations

- Tasks don't survive a restart of the server. Their sessions do: a follow-up with the `sessionId` of an earlier task resumes it.
- The server doesn't forward MCP servers to the agent.
- The diff of a task holds the file changes that Antigravity reports. A change that a command makes isn't in it.

## License

Gemini Sidekick is released under the [MIT License](LICENSE).

Gemini Sidekick is an independent project, not affiliated with or endorsed by Google or Anthropic. Gemini and Antigravity are trademarks of Google LLC, and Claude is a trademark of Anthropic, PBC. This project uses the names only to say which products it works with.
