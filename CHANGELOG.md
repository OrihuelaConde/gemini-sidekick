# Changelog

This file records the notable changes in each release of Gemini Sidekick. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The release workflow publishes each version's section as its release notes.

## [Unreleased]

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
