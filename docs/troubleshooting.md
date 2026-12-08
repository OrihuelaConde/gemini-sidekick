# Troubleshoot Gemini Sidekick

## Common problems

- **`Could not find 'agy'`:** The server looks for `agy` on the `PATH`, and then in the folder where the Antigravity installer puts it: `%LOCALAPPDATA%\agy\bin` on Windows, and `~/.local/bin` on macOS and Linux. If your copy is elsewhere, set `GEMINI_SIDEKICK_AGY_PATH`, or the agent path in the extension's settings, to the full path of the executable. To find it, run `where.exe agy` on Windows or `which agy` on macOS and Linux.
- **The first delegation is slow:** The agent starts on the first task and stays running for the rest of the session. A cold start can take up to a minute.
- **Sign-in errors:** If the Antigravity CLI has no sign-in, the first delegation opens a browser window for it and waits up to two minutes. Complete the Google sign-in there. If the wait runs out, the sign-in stays open, and the next delegation works once you finish it. Alternatively, run `agy acp --login` in a terminal.
- **Unexpected behavior:** Set `GEMINI_SIDEKICK_LOG_LEVEL` to `trace` and `GEMINI_SIDEKICK_LOG_FILE` to a file path. The log records every JSON-RPC message of both protocols. The agent writes its own log in its data directory, `~/.gemini/gemini-sidekick`.

## Claude Desktop on Windows keeps its own `%LOCALAPPDATA%`

Claude Desktop for Windows is a packaged app. Windows redirects the new files and folders that a packaged app and the programs that it starts create in `%LOCALAPPDATA%`: they land in `%LOCALAPPDATA%\Packages\Claude_...\LocalCache\Local`, and other programs don't see them. The packaged app still reads what was already in the real folder. Two things follow:

- Install the Antigravity CLI from your own terminal, not from a Claude session. An `agy` that a Claude session installs exists only for Claude Desktop.
- The server that Claude Desktop starts keeps its list of sessions and its git worktrees in that private folder. A server that another client starts, such as Claude Code in a terminal, has its own list, so a follow-up from one doesn't find a session of the other. `git worktree list` shows the real path of a worktree. To share the folder, set `GEMINI_SIDEKICK_STATE_DIR` to a folder outside `%LOCALAPPDATA%`.
