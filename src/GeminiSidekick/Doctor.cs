using System.Text.Json.Nodes;
using GeminiSidekick.Acp;
using GeminiSidekick.Tasks;

namespace GeminiSidekick;

/// <summary>Implements the <c>doctor</c> command, which checks the setup from a terminal without an MCP client.</summary>
public static class Doctor
{
    /// <summary>Runs the checks and prints a report to standard output.</summary>
    /// <param name="settings">The process-wide configuration.</param>
    /// <param name="args">The arguments after <c>doctor</c>.</param>
    /// <returns>0 if every check passes. Otherwise 1.</returns>
    public static async Task<int> RunAsync(Settings settings, string[] args)
    {
        string? prompt = null;
        string? directory = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--help" or "-h" or "/?")
            {
                Console.WriteLine(Program.Help);
                return 0;
            }
            else if (args[i] is "--prompt" or "--cwd" && i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"The doctor option '{args[i]}' needs a value.");
                return 2;
            }
            else if (args[i] == "--prompt")
            {
                prompt = args[++i];
            }
            else if (args[i] == "--cwd")
            {
                directory = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown doctor option '{args[i]}'.");
                return 2;
            }
        }

        if (directory is not null)
        {
            try
            {
                directory = Path.GetFullPath(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                directory = "";
            }

            if (!Directory.Exists(directory))
            {
                Console.Error.WriteLine("The folder given to --cwd doesn't exist.");
                return 2;
            }
        }

        Print($"Gemini Sidekick {Program.Version}");
        Print($"Agent command: {settings.AgentCommand} {string.Join(' ', settings.AgentArguments)}");

        string? path = AgentProcess.Locate(settings.AgentCommand);
        if (path is null)
        {
            bool isPath = settings.AgentCommand.Contains('/') || settings.AgentCommand.Contains('\\');
            Print($"[FAIL] '{settings.AgentCommand}' {(isPath ? "doesn't exist or isn't executable" : "isn't on PATH")}. Install the Antigravity CLI (https://antigravity.google/docs/getting-started?tab=cli), or set GEMINI_SIDEKICK_AGY_PATH to the full path of its executable.");
            return 1;
        }

        Print($"[ OK ] Found the agent executable: {path}");
        if (AgentProcess.Resolve(settings.AgentCommand) is null)
        {
            bool fromT3Code = path.Contains($"{Path.DirectorySeparatorChar}.t3{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
            Print(fromT3Code
                ? "       It isn't on PATH. This copy belongs to T3 Code and moves when T3 Code updates. Install the Antigravity CLI for a stable setup."
                : "       It isn't on PATH. The server found it in the Antigravity installer's default folder.");
        }

        await using var client = new AcpClient(settings);
        var tasks = new TaskManager(client, settings);
        try
        {
            Print("Starting the agent. The first start can take up to a minute.");
            await client.EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
            Print($"[ OK ] Connected to {client.AgentDescription} with ACP protocol version {client.ProtocolVersion}.");
            Print(client.EnforcementSettingsPath is { } enforcement
                ? $"[ OK ] The agent asks before every edit and command: {enforcement}"
                : "[WARN] The agent runs with its own settings, so it may edit files without asking.");

            IEnumerable<string> methods = (client.InitializeResult.Arr("authMethods") ?? []).Select(m => m.Str("methodId") ?? m.Str("id") ?? "?");
            Print($"       Sign-in methods offered: {string.Join(", ", methods)}");

            string sessionDirectory = Path.GetFullPath(directory ?? Environment.CurrentDirectory);
            Print(settings.SignsInAtStart
                ? $"Creating a session to check the sign-in with the '{settings.AuthMethod}' method."
                : "Creating a session to check the sign-in. A browser window opens if the agent needs a Google sign-in.");
            JsonObject session;
            try
            {
                session = await client.NewSessionAsync(sessionDirectory, null, [], CancellationToken.None).ConfigureAwait(false);
            }
            catch (AuthenticationRequiredException) when (!settings.SignsInAtStart)
            {
                Print("The agent needs a Google sign-in, and it didn't finish yet. Complete it in the browser window that Antigravity opened.");
                Print("Waiting up to 5 more minutes for the sign-in to finish.");
                await client.LoginAsync(TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
                session = await client.NewSessionAsync(sessionDirectory, null, [], CancellationToken.None).ConfigureAwait(false);
            }

            Print($"[ OK ] Created session {session.Str("sessionId")}.");
            List<string> models = AcpClient.DescribeModels(session);
            Print($"       Models: {(models.Count == 0 ? "none advertised" : string.Join(", ", models))}");

            if (prompt is null)
            {
                Print("Run 'gemini-sidekick doctor --prompt \"Say hello\"' to test a full round trip.");
                return 0;
            }

            DelegatedTask task = await tasks.StartAsync(new TaskRequest(prompt) { Title = "Doctor test prompt", WorkingDirectory = directory, Permission = PermissionLevel.ReadOnly }, CancellationToken.None).ConfigureAwait(false);
            Print($"Sent the prompt as {task.Id}. Waiting for Gemini.");
            await task.Completion.ConfigureAwait(false);
            Print();
            Print(task.Render());
            return task.State == TaskState.Completed ? 0 : 1;
        }
        catch (Exception ex) when (ex is AuthenticationRequiredException or FileNotFoundException or TimeoutException or IOException or NotSupportedException or InvalidDataException or JsonRpc.JsonRpcException or TaskRequestException)
        {
            Print($"[FAIL] {ex.Message}");
            return 1;
        }
    }

    private static void Print(string text = "") => Console.WriteLine(Secrets.Redact(text));
}
