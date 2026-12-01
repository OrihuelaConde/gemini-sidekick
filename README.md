# Gemini Sidekick

Gemini Sidekick is a plugin for Claude Code and Claude Desktop that lets Claude delegate tasks to Google Gemini models. It is a local Model Context Protocol (MCP) server that acts as an Agent Client Protocol (ACP) client of the official Antigravity CLI (`agy acp`), and it uses the Google sign-in that the Antigravity CLI already has on your computer.

The server is a single native Windows executable, built with .NET 10 Native AOT. It needs no runtime, and it never reads or stores Google credentials.

Gemini Sidekick is an independent project. It isn't affiliated with, or endorsed by, Google or Anthropic. Gemini and Antigravity are trademarks of Google LLC, and Claude is a trademark of Anthropic, PBC.

```text
Claude Code or Claude Desktop
  └─ gemini-sidekick.exe      MCP server over stdio
       └─ agy acp             official Antigravity ACP agent, unmodified
            └─ Gemini models
```

## Terms of service

The [Antigravity additional terms](https://antigravity.google/terms) permit this design. Clause 6 allows running the unmodified Antigravity harness through its supported interfaces, and names "calling it as a tool or subagent from another harness" as a permitted use, along with wrapping it through the Agent Client Protocol.

The same clause prohibits three things. Gemini Sidekick is built to stay clear of each one:

| The terms prohibit | What Gemini Sidekick does |
|---|---|
| Using Antigravity credentials, such as OAuth tokens, in third-party software outside the official runtime | It never reads, stores, or forwards credentials. `agy` performs the sign-in and keeps the tokens. |
| Modifying or bypassing the runtime, or using the harness as a raw model proxy for an external agent loop or inference backend | It starts the unmodified `agy acp` binary and delegates whole tasks. Antigravity runs its own agent loop with its own tools, system prompt, and sandbox. The server exposes no completion-style interface and no way to turn the agent's tools off. |
| Sharing, pooling, or reselling individual entitlements across users | It runs on your computer with your own sign-in, for a single user. |

Keep your own usage inside those limits. Delegate tasks for the agent to carry out, and don't script the tools into a loop that uses Gemini as a text-generation backend for another agent.

According to the terms, a violation can lead to a suspension of Antigravity access, with an appeal path, and doesn't affect the rest of the Google account. This section describes the project's design and isn't legal advice. Read the terms yourself, because they change: an earlier version prohibited this usage, and [analisis-viabilidad.md](analisis-viabilidad.md) (in Spanish) records that history.

## Requirements

- Windows 10 or Windows 11, x64.
- The [Antigravity CLI](https://antigravity.google/docs/ide/extensions/acp/) with ACP support, version 1.5 or later. To check it, run `agy acp --help`. The Antigravity desktop app doesn't include the CLI.
- A completed sign-in in the Antigravity CLI.
- To build from source: the .NET 10 SDK and the **Desktop development with C++** workload of Visual Studio, which Native AOT uses to link the executable.

## Build

To build the executable and both packages, run the publish script from the repository root:

```powershell
.\scripts\publish.ps1
```

The script runs the tests and produces three outputs:

| Output | Purpose |
|---|---|
| `artifacts\publish\win-x64\gemini-sidekick.exe` | The standalone MCP server |
| `plugin\server\gemini-sidekick.exe` | The copy that the Claude Code plugin starts |
| `artifacts\gemini-sidekick.mcpb` | The extension bundle for Claude Desktop |

## Check the setup

To verify that the server can reach Antigravity before you install anything, run the `doctor` command:

```powershell
.\artifacts\publish\win-x64\gemini-sidekick.exe doctor
```

The command finds `agy`, starts the ACP agent, and creates a session. If the agent needs a sign-in, it opens a browser window. The first start of the agent can take up to a minute.

To test a full round trip, send a prompt:

```powershell
.\artifacts\publish\win-x64\gemini-sidekick.exe doctor --prompt "Say hello in one sentence"
```

## Install in Claude Code

The repository is a plugin marketplace with a single plugin. To install the plugin from your local clone, follow these steps:

1. Build the executable with `.\scripts\publish.ps1`.
2. In Claude Code, add the marketplace. Replace `REPO_PATH` with the full path of your clone:

   ```text
   /plugin marketplace add REPO_PATH
   ```

3. Install the plugin:

   ```text
   /plugin install gemini-sidekick@gemini-sidekick
   ```

4. Run `/mcp` and confirm that the `plugin:gemini-sidekick:gemini` server is connected.

Claude Code loads a plugin from a local marketplace in place, so a rebuild takes effect after `/reload-plugins`. To try the plugin without installing it, start Claude Code with `claude --plugin-dir REPO_PATH\plugin`.

## Install in Claude Desktop

To install the extension, open **Settings > Extensions > Advanced settings**, click **Install Extension**, and select `artifacts\gemini-sidekick.mcpb`. The extension settings accept the path of `agy.exe`, the default permission level, and the default model.

## Use

Ask Claude to delegate in plain language, for example "ask Gemini to review this diff" or "have Gemini investigate why the import job is slow". The plugin also adds two skills to Claude Code:

| Skill | Purpose |
|---|---|
| `/gemini-sidekick:delegate TASK` | Delegates a task and reports the result |
| `/gemini-sidekick:review [TARGET]` | Asks Gemini for a read-only code review |

### Tools

| Tool | Purpose |
|---|---|
| `gemini_delegate` | Starts a task. Waits for the result by default, or returns immediately with `mode: "async"`. Accepts `task`, `cwd`, `permission`, `model`, `sessionId`, `mode`, and `timeoutSeconds`. |
| `gemini_task_status` | Returns the state, tool activity, and output of a task. `waitSeconds` blocks until the task finishes. |
| `gemini_task_cancel` | Stops a running task. |
| `gemini_status` | Reports the agent installation, the models, the configuration, and every task of the session. |

Gemini doesn't see Claude's conversation. Each task runs in its own Antigravity session with only the task text. To send a follow-up that keeps Gemini's context, Claude passes the `sessionId` of the earlier task.

A wait that times out doesn't cancel the task. The task keeps running, and `gemini_task_status` returns the result later. Tasks live in the memory of the server process, so they end when Claude closes the server.

### Permission levels

Antigravity asks for permission before it changes files or runs commands. Gemini Sidekick answers those requests according to the permission level of the task, and reports every denied operation in the task result.

| Level | Reads, searches, web fetches | File edits | Shell commands |
|---|---|---|---|
| `read-only` (default) | Allowed | Denied | Denied |
| `accept-edits` | Allowed | Allowed | Denied |
| `full-access` | Allowed | Allowed | Allowed |

The server always answers with a one-time option, so a decision never outlives its request. The server allows an operation that it can't classify only at the `full-access` level.

## Configure

The server reads its configuration from environment variables. Set them in your user environment, or in the extension settings of Claude Desktop.

| Variable | Default | Purpose |
|---|---|---|
| `GEMINI_SIDEKICK_AGY_PATH` | `agy` | Agent executable, as a name on `PATH` or a full path |
| `GEMINI_SIDEKICK_AGY_ARGS` | `acp` | Arguments that start the agent in ACP mode |
| `GEMINI_SIDEKICK_AUTH_METHOD` | `oauth-personal` | ACP sign-in method to request when the agent requires a sign-in |
| `GEMINI_SIDEKICK_DEFAULT_PERMISSION` | `read-only` | Permission level for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_MODEL` | Agent's current model | Model for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_WAIT` | `240` | Seconds that a blocking delegation waits |
| `GEMINI_SIDEKICK_START_TIMEOUT` | `120` | Seconds to wait for the agent to start |
| `GEMINI_SIDEKICK_LOG_LEVEL` | `info` | `warn`, `info`, `debug`, or `trace` |
| `GEMINI_SIDEKICK_LOG_FILE` | None | File that receives a copy of the log |

## Troubleshoot

- **`Could not find 'agy' on PATH`:** Claude Desktop and Claude Code don't always inherit your terminal's `PATH`. Set `GEMINI_SIDEKICK_AGY_PATH` to the output of `where.exe agy`. If `agy` isn't on `PATH`, the server falls back to the copy that T3 Code installs under `%USERPROFILE%\.t3\tools\antigravity-acp`.
- **The first delegation is slow:** The agent starts on the first task and stays running for the rest of the session. A cold start can take up to a minute.
- **Sign-in errors:** Complete the Google sign-in in the browser window that Antigravity opens, then retry. Alternatively, run `agy acp --login` in a terminal.
- **Unexpected behavior:** Set `GEMINI_SIDEKICK_LOG_LEVEL` to `trace` and `GEMINI_SIDEKICK_LOG_FILE` to a file path. The log records every JSON-RPC message of both protocols. The agent writes its own log to `%USERPROFILE%\.gemini\antigravity-cli\log`.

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
| `plugin` | Claude Code plugin: manifest, skills, and the executable |
| `mcpb` | Manifest of the Claude Desktop extension |

## Develop

To run the integration tests, which start the server against the scripted agent, run the following command:

```powershell
dotnet test
```

The tests don't need Antigravity or a Google account. The project treats warnings as errors and enables the Native AOT analyzers, so a build fails on code that isn't compatible with Native AOT.

## Limitations

- The plugin supports only the sign-in of the Antigravity CLI. It has no API key mode of its own.
- The packages target Windows x64. The code builds and passes its tests on Linux, but no package exists for other platforms.
- Tasks don't survive a restart of the server.
- Gemini receives text prompts only. The server doesn't forward images or MCP servers to the agent.
