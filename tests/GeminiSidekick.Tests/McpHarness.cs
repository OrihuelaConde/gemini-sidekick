using System.Diagnostics;
using System.Text.Json.Nodes;

namespace GeminiSidekick.Tests;

/// <summary>Runs the server as a child process wired to the fake agent, and talks MCP to it.</summary>
public sealed class McpHarness : IAsyncDisposable
{
    private readonly Process _server;
    private int _nextId;

    private McpHarness(Process server) => _server = server;

    /// <summary>Starts the server and completes the MCP handshake.</summary>
    /// <param name="agentArguments">The arguments for the fake agent, such as <c>--protocol 2</c>.</param>
    /// <param name="environment">Extra environment variables for the server.</param>
    /// <returns>A connected harness.</returns>
    public static async Task<McpHarness> StartAsync(string agentArguments = "", Dictionary<string, string>? environment = null, bool handshake = true)
    {
        string directory = AppContext.BaseDirectory;
        // The build workflow sets this variable to run the same tests against the Native AOT executable.
        string? nativeServer = Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_TEST_SERVER");
        var info = new ProcessStartInfo(string.IsNullOrEmpty(nativeServer) ? "dotnet" : nativeServer)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = directory,
        };
        if (string.IsNullOrEmpty(nativeServer))
        {
            info.ArgumentList.Add(Path.Combine(directory, "gemini-sidekick.dll"));
        }

        info.Environment["GEMINI_SIDEKICK_AGY_PATH"] = "dotnet";
        info.Environment["GEMINI_SIDEKICK_AGY_ARGS"] = $"\"{Path.Combine(directory, "FakeAcpAgent.dll")}\" {agentArguments}";
        info.Environment["GEMINI_SIDEKICK_LOG_LEVEL"] = "warn";

        // Keep the list of sessions in memory, unless a test gives a folder for it.
        info.Environment["GEMINI_SIDEKICK_STATE_DIR"] = "none";
        foreach ((string key, string value) in environment ?? [])
        {
            info.Environment[key] = value;
        }

        Process server = Process.Start(info)!;
        _ = server.StandardError.ReadToEndAsync();
        var harness = new McpHarness(server);
        if (!handshake)
        {
            // A client on protocol revision 2026-07-28 sends no initialize request.
            return harness;
        }

        JsonNode result = await harness.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
        });
        Assert.Equal("2025-06-18", (string?)result["protocolVersion"]);
        await harness.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        return harness;
    }

    /// <summary>Sends a request in the way of protocol revision 2026-07-28 and returns the whole response, which can be an error.</summary>
    public async Task<JsonNode> StatelessAsync(string method, JsonObject? parameters = null, bool tasks = true, string version = "2026-07-28")
    {
        parameters ??= [];
        parameters["_meta"] = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = version,
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
            ["io.modelcontextprotocol/clientCapabilities"] = tasks
                ? new JsonObject { ["extensions"] = new JsonObject { ["io.modelcontextprotocol/tasks"] = new JsonObject() } }
                : new JsonObject(),
        };
        int id = ++_nextId;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            string line = await _server.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("The server closed its output.");
            JsonNode message = JsonNode.Parse(line)!;
            if (message["id"] is { } responseId && (int)responseId == id)
            {
                return message;
            }
        }
    }

    /// <summary>Sends a request and returns its result.</summary>
    public async Task<JsonNode> RequestAsync(string method, JsonObject? parameters = null)
    {
        int id = ++_nextId;
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            request["params"] = parameters;
        }

        await SendAsync(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            string line = await _server.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("The server closed its output.");
            JsonNode message = JsonNode.Parse(line)!;
            if (message["id"] is { } responseId && (int)responseId == id)
            {
                Assert.True(message["error"] is null, $"Unexpected JSON-RPC error: {message["error"]}");
                return message["result"]!;
            }
        }
    }

    /// <summary>Calls a tool and returns its text and error flag.</summary>
    public async Task<(string Text, bool IsError)> CallAsync(string tool, JsonObject arguments)
    {
        JsonNode result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() });
        return ((string)result["content"]![0]!["text"]!, (bool)result["isError"]!);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _server.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await _server.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            _server.Kill(entireProcessTree: true);
            throw new TimeoutException("The server didn't exit after its input closed.");
        }
        finally
        {
            _server.Dispose();
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        await _server.StandardInput.WriteLineAsync(message.ToJsonString());
        await _server.StandardInput.FlushAsync();
    }
}
