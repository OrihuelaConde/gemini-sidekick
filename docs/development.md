# Develop Gemini Sidekick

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
