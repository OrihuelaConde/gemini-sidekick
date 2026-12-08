# Gemini Sidekick

Lets Claude delegate tasks to Google Gemini. The plugin carries the Gemini Sidekick MCP server, which runs each task in the official Antigravity CLI on your own computer, and three skills that tell Claude how to use it.

## What the plugin does

- **MCP server.** The `gemini` server adds four tools: `gemini_delegate`, `gemini_task_status`, `gemini_task_cancel`, and `gemini_status`. It is a native executable, included for Windows, macOS, and Linux. It starts the Antigravity CLI (`agy acp`) that is installed on your computer and passes each task to it.
- **Skills.** `/gemini-sidekick:delegate` hands a task to Gemini, `/gemini-sidekick:review` asks for a read-only code review, and `/gemini-sidekick:second-opinion` asks Gemini to challenge a plan before Claude acts on it. The skills tell Claude how to brief Gemini, which doesn't see your conversation, and which permission level to choose. Claude asks you before it lets Gemini change files or run commands.

## Install

1. Install the [Antigravity CLI](https://antigravity.google/docs/getting-started?tab=cli), and run `agy` once to sign in with your Google account. To use a Gemini API key instead of the sign-in, set `GEMINI_SIDEKICK_API_KEY` in your environment.
2. Add the marketplace and install the plugin in Claude Code:

   ```bash
   claude plugin marketplace add OrihuelaConde/claude-plugins
   ```

   ```bash
   claude plugin install gemini-sidekick@orihuelaconde
   ```

The plugin needs Claude Code on your own computer. For Claude Desktop, install the extension from the [install table](https://github.com/OrihuelaConde/gemini-sidekick#install).

## Use

Ask Claude in your own words. For example:

- "Ask Gemini to review my uncommitted changes."
- "Have Gemini investigate why the import job is slow, and compare its answer with yours."

## Data

The server runs on your computer and has no network code of its own. It passes each task's text and working directory to the Antigravity CLI, which sends the task, and the files that the agent reads, to Google under your Antigravity account. The server never reads or stores Google credentials, and it collects no telemetry. For details, see [Privacy](https://github.com/OrihuelaConde/gemini-sidekick#privacy).

## Source

The executables are built from the source in the [repository](https://github.com/OrihuelaConde/gemini-sidekick) by its release workflow, and each release lists their SHA-256 hashes.

## License

Released under the [MIT License](LICENSE).
