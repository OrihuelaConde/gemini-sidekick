using System.Reflection;
using GeminiSidekick.Acp;
using GeminiSidekick.Mcp;
using GeminiSidekick.Tasks;

namespace GeminiSidekick;

/// <summary>Hosts the entry point of the <c>gemini-sidekick</c> executable.</summary>
public static class Program
{
    /// <summary>Gets the version reported to MCP clients and ACP agents, which is the version of the project file.</summary>
    public static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    private const string Help =
        """
        gemini-sidekick: an MCP server that delegates tasks to Gemini through the Antigravity ACP agent.

        Usage:
          gemini-sidekick                      Runs the MCP server over stdio. MCP clients start it this way.
          gemini-sidekick doctor [options]     Checks the agent installation and, optionally, runs a test prompt.
          gemini-sidekick --version            Prints the version.

        Doctor options:
          --prompt TEXT        Sends TEXT to Gemini in read-only mode and prints the answer.
          --cwd DIRECTORY      Sets the working directory of the test session.

        Environment variables:
          GEMINI_SIDEKICK_AGY_PATH             Agent executable. Default: agy
          GEMINI_SIDEKICK_AGY_ARGS             Agent arguments. Default: acp
          GEMINI_SIDEKICK_AGY_DATA_DIR         Agent data directory under ~/.gemini that the server manages. Default: gemini-sidekick
          GEMINI_SIDEKICK_AUTH_METHOD          ACP sign-in method. Default: oauth-personal
          GEMINI_SIDEKICK_DEFAULT_PERMISSION   read-only, accept-edits, or full-access. Default: read-only
          GEMINI_SIDEKICK_DEFAULT_MODEL        Model for tasks that don't name one.
          GEMINI_SIDEKICK_DEFAULT_WAIT         Seconds that a blocking delegation waits. Default: 240
          GEMINI_SIDEKICK_START_TIMEOUT        Seconds to wait for the agent to start. Default: 120
          GEMINI_SIDEKICK_LOGIN_WAIT           Seconds to wait for the Google sign-in. Default: 120
          GEMINI_SIDEKICK_LOG_LEVEL            warn, info, debug, or trace. Default: info
          GEMINI_SIDEKICK_LOG_FILE             File that receives a copy of the log.
        """;

    /// <summary>Runs the executable.</summary>
    /// <param name="args">The command-line arguments.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        Log.Configure(Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_LOG_LEVEL"), Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_LOG_FILE"));
        Settings settings = Settings.FromEnvironment();

        switch (args.FirstOrDefault())
        {
            case "--version" or "-v":
                Console.WriteLine(Version);
                return 0;

            case "--help" or "-h" or "/?":
                Console.WriteLine(Help);
                return 0;

            case "doctor":
                return await Doctor.RunAsync(settings, args[1..]).ConfigureAwait(false);

            case null or "serve":
                return await ServeAsync(settings).ConfigureAwait(false);

            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                Console.Error.WriteLine(Help);
                return 2;
        }
    }

    private static async Task<int> ServeAsync(Settings settings)
    {
        await using var client = new AcpClient(settings);
        var tasks = new TaskManager(client, settings);
        var server = new McpServer(Console.OpenStandardInput(), Console.OpenStandardOutput(), client, tasks, settings);

        Log.Info($"Gemini Sidekick {Version} is serving MCP over stdio.");
        await server.RunAsync().ConfigureAwait(false);
        Log.Info("The MCP client disconnected. Stopping the agent.");
        return 0;
    }
}
