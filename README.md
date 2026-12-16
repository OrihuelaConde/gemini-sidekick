<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-on-dark.svg">
    <img src="assets/logo-on-light.svg" alt="" width="120">
  </picture>
  <br>
  Gemini Sidekick
</h1>

Gemini Sidekick lets Claude delegate tasks to Google Gemini models. It is a local Model Context Protocol (MCP) server that acts as an Agent Client Protocol (ACP) client of the official Antigravity CLI (`agy acp`), and it uses the Google sign-in that the Antigravity CLI already has on your computer, or a Gemini API key. It works in Claude Desktop and in Claude Code.

```text
Claude Code or Claude Desktop
  └─ gemini-sidekick          MCP server over stdio
       └─ agy acp             official Antigravity ACP agent, unmodified
            └─ Gemini models
```

## Why delegate through Gemini Sidekick

Gemini Sidekick keeps Claude's tokens for the work that needs Claude, and gives each plan and each change the review of a second model:

- **Claude plans, and Gemini challenges the plan.** Before Claude acts on a plan, Gemini looks for its weak points, and Claude reports the objections that hold.
- **Claude writes the code, and Gemini reviews the diff.** A model that didn't write the code reads it with a context of its own.
- **Claude keeps working, and Gemini investigates in the background.** Claude gets the result as a notification when Gemini ends.
- **Gemini reads the files, and Claude reads one report.** Gemini works in its own session, so what it reads and searches spends its context, not Claude's.

### Why an MCP server and not a skill

A skill can teach Claude to run the Antigravity CLI, and Claude can also run it without help. Both ways spend Claude's tokens on the steps of each delegation. Gemini Sidekick does those steps in the server, so Claude makes one tool call and reads one report.

| | Gemini Sidekick | A skill that runs the CLI | Claude with the CLI by itself |
|---|---|---|---|
| What Claude spends | One tool call and one report | The instructions of the skill, and the commands that Claude builds from them | Trial and error, and the console output |
| Sessions, forks, git worktrees, and background tasks | Tools of the server, which work the same way every time | Steps that Claude carries out from the instructions | Steps that Claude improvises |
| Permission levels | Applied by the server, with `read-only` as the default | Applied only if Claude follows the instructions | None |
| Antigravity terms | Always the unmodified `agy acp`, a supported interface | Depend on what the skill runs | Depend on what Claude runs |

## Features

- Delegates whole tasks, such as reviews, investigations, and implementations, to Gemini. Antigravity runs each task as an autonomous agent with its own tools.
- Waits for the result, or runs tasks in the background while Claude keeps working.
- Limits what Gemini can do with three permission levels. The default level is read-only, and the server makes Antigravity ask before every edit and command.
- Selects the model and its thinking level per task.
- Keeps Gemini's context between tasks when Claude sends a follow-up to the same session, also after a restart of Claude or of the agent, and forks a session to explore alternatives in parallel.
- Shows Gemini images and files that Claude names by path, without spending Claude's context on them.
- Lets Gemini read other folders, run the build and test commands that you approve, or work in a git worktree, without full access.
- Never reads or stores Google credentials. The Antigravity CLI performs the sign-in and keeps the tokens.
- Ships as one native executable per platform: there's no .NET runtime to install.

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
- A completed sign-in in the Antigravity CLI. To sign in, run `agy` once, or run `agy acp --login`. To use a Gemini API key instead of the sign-in, see [Configure Gemini Sidekick](docs/configuration.md).

Gemini Sidekick has been verified with `agy` 1.5.25 on Windows x64. The builds for the other systems pass the same tests against a scripted agent.

## Install

Install the Antigravity CLI and sign in first, as described in [Requirements](#requirements).

In Claude Code, install the plugin, as described in [Claude Code](#claude-code). For Claude Desktop, find your system in the following table and download the extension. The last column has the executable on its own, to register the server yourself. Each link downloads the file from the latest release.

| System | Claude Desktop | Executable only |
|--------|----------------|-----------------|
| Windows (x64) | [Download (.mcpb)][win-x64-mcpb] | [Download (.zip)][win-x64-zip] |
| Windows (arm64) | [Download (.mcpb)][win-arm64-mcpb] | [Download (.zip)][win-arm64-zip] |
| macOS with Apple Silicon | [Download (.mcpb)][osx-arm64-mcpb] | [Download (.tar.gz)][osx-arm64-tgz] |
| macOS with an Intel processor | [Download (.mcpb)][osx-x64-mcpb] | [Download (.tar.gz)][osx-x64-tgz] |
| Linux (x64) | [Download (.mcpb)][linux-x64-mcpb] | [Download (.tar.gz)][linux-x64-tgz] |
| Linux (arm64) | [Download (.mcpb)][linux-arm64-mcpb] | [Download (.tar.gz)][linux-arm64-tgz] |

Claude Desktop for Linux is a beta for Ubuntu and Debian. The executables aren't code-signed, so your system may warn you the first time that you run a downloaded file. For that, and for the other ways to install, see [Install Gemini Sidekick](docs/install.md).

[win-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-win-x64.mcpb
[win-x64-zip]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-win-x64.zip
[win-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-win-arm64.mcpb
[win-arm64-zip]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-win-arm64.zip
[osx-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-osx-arm64.mcpb
[osx-arm64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-osx-arm64.tar.gz
[osx-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-osx-x64.mcpb
[osx-x64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-osx-x64.tar.gz
[linux-x64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-linux-x64.mcpb
[linux-x64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-linux-x64.tar.gz
[linux-arm64-mcpb]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-linux-arm64.mcpb
[linux-arm64-tgz]: https://github.com/OrihuelaConde/gemini-sidekick/releases/download/v1.0.1/gemini-sidekick-1.0.1-linux-arm64.tar.gz

### Claude Desktop

To add Gemini Sidekick to Claude Desktop, install its extension:

1. Download the extension for your system from the table in [Install](#install).
2. Open the file. Claude Desktop shows the extension's details.
3. Click **Install**.
4. Optional: In the extension's settings, set the path of the `agy` executable, the default permission level, the default model and thinking level, and a Gemini API key to use instead of the Google sign-in.

### Claude Code

To add Gemini Sidekick to Claude Code, install the `gemini-sidekick` plugin from the `orihuelaconde` marketplace. The plugin includes the server for your system and three skills, so there's nothing to download. First, add the marketplace:

```bash
claude plugin marketplace add OrihuelaConde/claude-plugins
```

Then install the plugin:

```bash
claude plugin install gemini-sidekick@orihuelaconde
```

To confirm that the server is connected, run `/mcp` in a session and look for `plugin:gemini-sidekick:gemini`.

## Use

Ask Claude to delegate in plain language, for example "ask Gemini to review this diff" or "have Gemini investigate why the import job is slow". Gemini doesn't see Claude's conversation: each task runs in its own Antigravity session with only the task text, and a follow-up to the same session keeps Gemini's context.

The plugin adds three skills to Claude Code:

| Skill | Purpose |
|---|---|
| `/gemini-sidekick:delegate TASK` | Delegates a task and reports the result |
| `/gemini-sidekick:review [TARGET]` | Asks Gemini for a read-only code review |
| `/gemini-sidekick:second-opinion [PLAN]` | Asks Gemini to challenge a plan before Claude acts on it, and reports the objections that hold |

Clients without skills, such as Claude Desktop, get the same three as MCP prompts, which you pick from the client's menu: `delegate`, `review`, and `second-opinion`.

A task runs in the background where the client allows it, as a subagent does, and Claude gets the result when Gemini ends. For the tools and every option of a task, see [Use Gemini Sidekick](docs/usage.md).

### Permission levels

Every task has a permission level, which decides what Gemini may do on your computer:

| Level | Reads and searches | Web fetches | File edits | Shell commands |
|---|---|---|---|---|
| `read-only` (default) | In the working directory and the additional directories | Allowed | Denied | Read-only commands |
| `accept-edits` | In the working directory and the additional directories | Allowed | In the working directory | Read-only commands, and the commands that you approved |
| `full-access` | Anywhere | Allowed | Allowed | Allowed |

What Gemini reads goes to Google, so only `full-access` reads outside the folders of the task. The level is a safeguard, not a sandbox: it depends on Antigravity's behavior, which Google can change. For the details, see [Permission levels](docs/permissions.md).

## Documentation

| Page | Content |
|---|---|
| [Install](docs/install.md) | Verify a download, run the unsigned executables, register the server without the plugin, and check the setup |
| [Use](docs/usage.md) | The tools, sessions and forks, images and files, results in full, background tasks, and limitations |
| [Permission levels](docs/permissions.md) | What each level allows, read-only commands, additional directories, approved commands, git worktrees, and how the server applies the level |
| [Configure](docs/configuration.md) | Environment variables, sign-in with another Google account, and sign-in with an API key |
| [Troubleshoot](docs/troubleshooting.md) | Common problems, and Claude Desktop on Windows |
| [Terms of service](docs/terms-of-service.md) | How the design fits the Antigravity terms, and the limits to keep in your own usage |
| [Develop](docs/development.md) | How the server works, the source layout, and how to build it |
| [Changelog](CHANGELOG.md) | The changes in each release |

## Terms of service

The [Antigravity additional terms](https://antigravity.google/terms) allow running the unmodified Antigravity harness through its supported interfaces, and name "calling it as a tool or subagent from another harness" as a permitted use. Gemini Sidekick starts the unmodified `agy acp`, delegates whole tasks, and never touches Antigravity's credentials. Delegate tasks for the agent to carry out, and don't script the tools into a loop that uses Gemini as a text-generation backend for another agent. For what the terms prohibit and how the project stays clear of it, see [Terms of service](docs/terms-of-service.md).

## Privacy

Gemini Sidekick runs on your computer and has no network code of its own. It passes each task's text and working directory to the Antigravity CLI over standard input and output. The Antigravity CLI sends the task, and the files that the agent reads while it works, to Google under your Antigravity account and Google's terms.

The server collects no telemetry and keeps tasks only in memory. On disk, it keeps only the list of the sessions that it started, with their working directory, additional directories, permission level, model, the title of their first task, and the time of their last use, in `gemini-sidekick-sessions.json`, in a folder of its own outside `~/.gemini` (see [`GEMINI_SIDEKICK_STATE_DIR`](docs/configuration.md)). It writes a log file only if you set `GEMINI_SIDEKICK_LOG_FILE`. At the `trace` level, that log contains the full text of tasks and results.

## License

Gemini Sidekick is released under the [MIT License](LICENSE).

Gemini Sidekick is an independent project, not affiliated with or endorsed by Google or Anthropic. Gemini and Antigravity are trademarks of Google LLC, and Claude is a trademark of Anthropic, PBC. This project uses the names only to say which products it works with.
