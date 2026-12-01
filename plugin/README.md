# Gemini Sidekick

Skills that have Claude delegate tasks to Google Gemini through Gemini Sidekick, an MCP server that runs the official Antigravity CLI on your own computer.

## What the plugin does

The plugin carries two skills and no code. The skills tell Claude the following:

- When to delegate: when you ask for Gemini's help, a second opinion, or an independent code review.
- How to brief Gemini, which doesn't see your conversation, and which permission level to choose. Claude asks you before it lets Gemini change files or run commands.
- What to tell you when the server isn't reachable: the steps to connect it.

## Install

The plugin doesn't include the server, so install Gemini Sidekick on your computer first:

1. Install the [Antigravity CLI](https://antigravity.google/docs/getting-started?tab=cli), and run `agy` once to sign in with your Google account.
2. Download Gemini Sidekick for your system from the [install table](https://github.com/OrihuelaConde/gemini-sidekick#install).
3. In the Claude desktop app, open the downloaded `.mcpb` file and click **Install**. In Claude Code, register the server as described in the [Claude Code guide](https://github.com/OrihuelaConde/gemini-sidekick#claude-code).

Then add the plugin in Claude Code:

```bash
claude plugin marketplace add OrihuelaConde/claude-plugins
```

```bash
claude plugin install gemini-sidekick@orihuelaconde
```

## Use

Ask Claude in your own words. For example:

- "Ask Gemini to review my uncommitted changes."
- "Have Gemini investigate why the import job is slow, and compare its answer with yours."
- `/gemini-sidekick:review` for a read-only code review.
- `/gemini-sidekick:delegate` followed by a task.

## Data

The plugin runs nothing, makes no network requests, and stores nothing. It only instructs Claude to call the Gemini Sidekick tools on your computer. The server passes each task to the Antigravity CLI, which sends it to Google under your Antigravity account. For details, see [Privacy](https://github.com/OrihuelaConde/gemini-sidekick#privacy).

## License

Released under the [MIT License](LICENSE).
