using GeminiSidekick.Acp;

namespace GeminiSidekick;

/// <summary>Defines how the server answers the agent's permission requests during a task.</summary>
public enum PermissionLevel
{
    /// <summary>Allows reads, searches, and web fetches. Rejects edits and commands.</summary>
    ReadOnly,

    /// <summary>Allows reads and file edits. Rejects shell commands.</summary>
    AcceptEdits,

    /// <summary>Allows every tool call that the agent asks about.</summary>
    FullAccess,
}

/// <summary>Holds the process-wide configuration, read from environment variables.</summary>
public sealed class Settings
{
    /// <summary>Gets the executable that hosts the ACP agent.</summary>
    public string AgentCommand { get; private init; } = "agy";

    /// <summary>Gets the arguments that put the executable in ACP mode.</summary>
    public IReadOnlyList<string> AgentArguments { get; private init; } = ["acp"];

    /// <summary>
    /// Gets the name of the agent's data directory under <c>~/.gemini</c> that the server manages, or
    /// <see langword="null"/> to leave the agent's own directory in use.
    /// </summary>
    /// <remarks>
    /// The server writes a settings file there that makes Antigravity ask before every edit and command.
    /// Without it, Antigravity edits files in the working directory without asking, and no permission
    /// level can stop it.
    /// </remarks>
    public string? AgentDataDirectory { get; private init; } = "gemini-sidekick";

    /// <summary>Explains what a missing agent data directory means for the permission levels, and how to get it back.</summary>
    public const string EnforcementOffReason =
        "The agent runs with its own settings, so it can edit files without asking and the read-only and accept-edits levels can't stop it. "
        + "This happens when GEMINI_SIDEKICK_AGY_DATA_DIR is 'none', or when GEMINI_SIDEKICK_AGY_ARGS is set without it. "
        + "To turn enforcement back on, set GEMINI_SIDEKICK_AGY_DATA_DIR=gemini-sidekick.";

    /// <summary>Gets the identifier of the ACP authentication method to use when the agent requires sign-in.</summary>
    public string AuthMethod { get; private init; } = "oauth-personal";

    /// <summary>
    /// Gets the Gemini API key to give the agent, or <see langword="null"/> to let the agent use its own sign-in.
    /// </summary>
    /// <remarks>
    /// The key reaches the agent only through its environment, as <c>GEMINI_API_KEY</c>. The server never writes
    /// it to a request, a log, or a report.
    /// </remarks>
    public string? ApiKey { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the server signs in to the agent as soon as it starts, with
    /// <see cref="AuthMethod"/>. That is the case for the methods that need no browser: an API key and
    /// Gemini Enterprise Agent Platform.
    /// </summary>
    public bool SignsInAtStart => AuthMethod is "gemini-api-key" or "agent-platform";

    /// <summary>
    /// Gets the directory where the server keeps the list of the sessions that it started, so that it can resume
    /// them after a restart, or <see langword="null"/> to keep them only in memory.
    /// </summary>
    public string? StateDirectory { get; private init; }

    /// <summary>Gets the permission level for tasks that don't specify one.</summary>
    public PermissionLevel DefaultPermission { get; private init; } = PermissionLevel.ReadOnly;

    /// <summary>Gets the model for tasks that don't specify one, or <see langword="null"/> to keep the agent's default.</summary>
    public string? DefaultModel { get; private init; }

    /// <summary>Gets the thinking level for new sessions that don't specify one, or <see langword="null"/> to keep the agent's default.</summary>
    public string? DefaultThinking { get; private init; }

    /// <summary>
    /// Gets a value indicating whether a background task asks the user before the server denies an operation
    /// that the permission level doesn't allow.
    /// </summary>
    /// <remarks>
    /// The question travels as an MCP elicitation of the task. A client that can't show it cancels the task,
    /// so the setting is off unless the user turns it on for a client that can.
    /// </remarks>
    public bool AskUser { get; private init; }

    /// <summary>Gets the time that a task waits for the user's answer before the server denies the operation.</summary>
    public TimeSpan AskUserWait { get; private init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets the time after which the server asks the agent to release a session that no task uses.</summary>
    public TimeSpan SessionIdle { get; private init; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets the time to wait for the agent process to answer <c>initialize</c>.</summary>
    public TimeSpan StartTimeout { get; private init; } = TimeSpan.FromSeconds(120);

    /// <summary>Gets the time that a delegation waits for the user to complete the agent's sign-in.</summary>
    public TimeSpan LoginWait { get; private init; } = TimeSpan.FromSeconds(120);

    /// <summary>Gets the time that a blocking delegation waits when the caller doesn't specify a timeout.</summary>
    public TimeSpan DefaultWait { get; private init; } = TimeSpan.FromSeconds(240);

    /// <summary>Reads the settings from the <c>GEMINI_SIDEKICK_*</c> environment variables.</summary>
    /// <returns>The effective settings.</returns>
    public static Settings FromEnvironment()
    {
        var defaults = new Settings();
        string? arguments = Read("GEMINI_SIDEKICK_AGY_ARGS");
        string? dataDirectory = Environment.GetEnvironmentVariable("GEMINI_SIDEKICK_AGY_DATA_DIR")?.Trim();
        string? apiKey = Read("GEMINI_SIDEKICK_API_KEY");
        Secrets.Register(apiKey);

        // The agent also reads a key that the user set for other tools, so keep that one out of logs and results too.
        Secrets.Register(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

        // Custom arguments mean a custom agent setup, so the managed directory is opt-in there.
        string? managedDirectory = dataDirectory switch
        {
            null => arguments is null ? defaults.AgentDataDirectory : null,
            "" => null,
            _ when dataDirectory.Equals("none", StringComparison.OrdinalIgnoreCase) || dataDirectory.Equals("off", StringComparison.OrdinalIgnoreCase) => null,
            _ => dataDirectory,
        };
        return new Settings
        {
            AgentDataDirectory = managedDirectory,
            AgentCommand = Read("GEMINI_SIDEKICK_AGY_PATH") ?? defaults.AgentCommand,
            AgentArguments = arguments is null ? defaults.AgentArguments : SplitArguments(arguments),
            ApiKey = apiKey,

            // A key of the server's own means an API-key sign-in, unless another method is set explicitly.
            AuthMethod = Read("GEMINI_SIDEKICK_AUTH_METHOD") ?? (apiKey is null ? defaults.AuthMethod : "gemini-api-key"),
            StateDirectory = Read("GEMINI_SIDEKICK_STATE_DIR") is { } state
                ? (state.Equals("none", StringComparison.OrdinalIgnoreCase) || state.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : state)
                : DefaultStateDirectory(),
            DefaultPermission = TryParsePermission(Read("GEMINI_SIDEKICK_DEFAULT_PERMISSION"), out PermissionLevel level) ? level : defaults.DefaultPermission,
            DefaultModel = Read("GEMINI_SIDEKICK_DEFAULT_MODEL"),
            DefaultThinking = Read("GEMINI_SIDEKICK_DEFAULT_THINKING"),
            AskUser = Read("GEMINI_SIDEKICK_ASK_USER")?.ToLowerInvariant() is "1" or "true" or "on" or "yes",
            AskUserWait = ReadSeconds("GEMINI_SIDEKICK_ASK_USER_WAIT") ?? defaults.AskUserWait,
            SessionIdle = ReadSeconds("GEMINI_SIDEKICK_SESSION_IDLE") ?? defaults.SessionIdle,
            StartTimeout = ReadSeconds("GEMINI_SIDEKICK_START_TIMEOUT") ?? defaults.StartTimeout,
            LoginWait = ReadSeconds("GEMINI_SIDEKICK_LOGIN_WAIT") ?? defaults.LoginWait,
            DefaultWait = ReadSeconds("GEMINI_SIDEKICK_DEFAULT_WAIT") ?? defaults.DefaultWait,
        };
    }

    /// <summary>Finds the default folder for the server's own state, outside the folders that the agent uses.</summary>
    /// <returns>
    /// <c>%LOCALAPPDATA%\gemini-sidekick</c> on Windows, <c>~/Library/Application Support/gemini-sidekick</c> on macOS,
    /// and <c>~/.local/share/gemini-sidekick</c> on Linux.
    /// </returns>
    private static string? DefaultStateDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                return null;
            }

            root = Path.Combine(home, ".local", "share");
        }

        return Path.Combine(root, "gemini-sidekick");
    }

    /// <summary>Parses the wire name of a permission level.</summary>
    /// <param name="text">The wire name: <c>read-only</c>, <c>accept-edits</c>, or <c>full-access</c>.</param>
    /// <param name="level">The parsed level.</param>
    /// <returns><see langword="true"/> if <paramref name="text"/> names a permission level.</returns>
    public static bool TryParsePermission(string? text, out PermissionLevel level)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "read-only":
                level = PermissionLevel.ReadOnly;
                return true;
            case "accept-edits":
                level = PermissionLevel.AcceptEdits;
                return true;
            case "full-access":
                level = PermissionLevel.FullAccess;
                return true;
            default:
                level = PermissionLevel.ReadOnly;
                return false;
        }
    }

    /// <summary>Converts a permission level to its wire name.</summary>
    /// <param name="level">The level to convert.</param>
    /// <returns>The wire name.</returns>
    public static string PermissionName(PermissionLevel level) => level switch
    {
        PermissionLevel.AcceptEdits => "accept-edits",
        PermissionLevel.FullAccess => "full-access",
        _ => "read-only",
    };

    private static string? Read(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);

        // Plugin manifests expand unset variables to an empty string or leave the placeholder in place.
        return string.IsNullOrWhiteSpace(value) || value.StartsWith("${", StringComparison.Ordinal) ? null : value.Trim();
    }

    private static TimeSpan? ReadSeconds(string name) =>
        double.TryParse(Read(name), System.Globalization.CultureInfo.InvariantCulture, out double seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static List<string> SplitArguments(string text)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        bool pending = false;

        foreach (char c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                pending = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (pending)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    pending = false;
                }
            }
            else
            {
                current.Append(c);
                pending = true;
            }
        }

        if (pending)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}
