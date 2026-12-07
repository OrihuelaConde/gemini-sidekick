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

    internal const string Help =
        """
        gemini-sidekick: an MCP server that delegates tasks to Gemini through the Antigravity ACP agent.

        Usage:
          gemini-sidekick                      Runs the MCP server over stdio. MCP clients start it this way.
          gemini-sidekick doctor [options]     Checks the agent installation and, optionally, runs a test prompt.
          gemini-sidekick logout [--yes]       Signs out of Antigravity, to sign in with another Google account.
          gemini-sidekick --version            Prints the version.

        Doctor options:
          --prompt TEXT        Sends TEXT to Gemini in read-only mode and prints the answer.
          --cwd DIRECTORY      Sets the working directory of the test session.

        Environment variables:
          GEMINI_SIDEKICK_AGY_PATH             Agent executable. Default: agy
          GEMINI_SIDEKICK_AGY_ARGS             Agent arguments. Default: acp
          GEMINI_SIDEKICK_AGY_DATA_DIR         Agent data directory under ~/.gemini that the server manages. Default: gemini-sidekick
          GEMINI_SIDEKICK_AUTH_METHOD          ACP sign-in method. Default: oauth-personal, or gemini-api-key with a key
          GEMINI_SIDEKICK_API_KEY              Gemini API key, to sign in with it instead of the Google sign-in.
          GEMINI_SIDEKICK_STATE_DIR            Directory of the list of sessions to resume after a restart. 'none' keeps it in memory.
          GEMINI_SIDEKICK_DEFAULT_PERMISSION   read-only, accept-edits, or full-access. Default: read-only
          GEMINI_SIDEKICK_DEFAULT_MODEL        Model for tasks that don't name one.
          GEMINI_SIDEKICK_DEFAULT_THINKING     Thinking level for new sessions that don't name one, such as low or high.
          GEMINI_SIDEKICK_DEFAULT_WAIT         Seconds that a blocking delegation waits. Default: 240
          GEMINI_SIDEKICK_SESSION_IDLE         Seconds after which an unused session is released in the agent. Default: 1800
          GEMINI_SIDEKICK_ASK_USER             1 makes a background task ask you before the server denies an operation. Experimental.
          GEMINI_SIDEKICK_ASK_USER_WAIT        Seconds that a task waits for your answer. Default: 300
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
        // The settings register the API key as a secret, which must happen before the first line is logged.
        Settings settings = Settings.FromEnvironment();
        Log.Configure(Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_LOG_LEVEL"), Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_LOG_FILE"));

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

            case "logout":
                return await LogoutAsync(settings, args[1..]).ConfigureAwait(false);

            case null or "serve":
                return await ServeAsync(settings).ConfigureAwait(false);

            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                Console.Error.WriteLine(Help);
                return 2;
        }
    }

    /// <summary>Signs the user out of the agent, after a confirmation.</summary>
    /// <remarks>
    /// Antigravity keeps one sign-in for the computer's user, in the system's credential store. Its other
    /// clients, such as the Antigravity app, use the same one, so the sign-out reaches them too.
    /// </remarks>
    private static async Task<int> LogoutAsync(Settings settings, string[] args)
    {
        if (args.Any(arg => arg is "--help" or "-h"))
        {
            Console.WriteLine(Help);
            return 0;
        }

        if (settings.SignsInAtStart)
        {
            Console.Error.WriteLine($"The sign-in method is '{settings.AuthMethod}', which keeps no session to sign out of. Unset GEMINI_SIDEKICK_API_KEY and GEMINI_SIDEKICK_AUTH_METHOD to sign out of the Google account.");
            return 2;
        }

        Console.WriteLine("This signs you out of Antigravity on this computer. The Antigravity app and other tools that use the Antigravity CLI share that sign-in, so they are signed out too.");
        if (!args.Contains("--yes"))
        {
            if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine("Run the command again with --yes to confirm.");
                return 2;
            }

            Console.Write("Continue? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                Console.WriteLine("Nothing changed.");
                return 0;
            }
        }

        await using var client = new AcpClient(settings);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await client.LogoutAsync(timeout.Token).ConfigureAwait(false);
            Console.WriteLine("Signed out. The next task opens the browser for the Google sign-in.");
            return 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or TimeoutException or OperationCanceledException or IOException or NotSupportedException or JsonRpc.JsonRpcException or AuthenticationRequiredException)
        {
            Console.Error.WriteLine($"Could not sign out: {Secrets.Redact(ex.Message)}");
            return 1;
        }
    }

    private static async Task<int> ServeAsync(Settings settings)
    {
        await using var client = new AcpClient(settings);
        var tasks = new TaskManager(client, settings);
        var server = new McpServer(Console.OpenStandardInput(), Console.OpenStandardOutput(), client, tasks, settings);

        // On Windows, a job object ends the agent with the server. Elsewhere, a client that stops the server
        // with a signal would leave the agent running, so stop it first.
        void OnSignal(System.Runtime.InteropServices.PosixSignalContext context)
        {
            context.Cancel = true;
            Log.Info($"Received {context.Signal}. Stopping the agent.");
            try
            {
                client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is AggregateException or ObjectDisposedException)
            {
            }

            Environment.Exit(0);
        }

        using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, OnSignal);
        using var interrupt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, OnSignal);
        using var hangUp = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, OnSignal);

        Log.Info($"Gemini Sidekick {Version} is serving MCP over stdio.");
        await server.RunAsync().ConfigureAwait(false);
        Log.Info("The MCP client disconnected. Stopping the agent.");
        return 0;
    }
}
