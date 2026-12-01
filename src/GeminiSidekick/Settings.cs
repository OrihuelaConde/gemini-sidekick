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

    /// <summary>Gets the permission level for tasks that don't specify one.</summary>
    public PermissionLevel DefaultPermission { get; private init; } = PermissionLevel.ReadOnly;

    /// <summary>Gets the model for tasks that don't specify one, or <see langword="null"/> to keep the agent's default.</summary>
    public string? DefaultModel { get; private init; }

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
        return new Settings
        {
            // Custom arguments mean a custom agent setup, so the managed directory is opt-in there.
            AgentDataDirectory = dataDirectory switch
            {
                null => arguments is null ? defaults.AgentDataDirectory : null,
                "" or "none" or "off" => null,
                _ => dataDirectory,
            },
            AgentCommand = Read("GEMINI_SIDEKICK_AGY_PATH") ?? defaults.AgentCommand,
            AgentArguments = arguments is null ? defaults.AgentArguments : SplitArguments(arguments),
            AuthMethod = Read("GEMINI_SIDEKICK_AUTH_METHOD") ?? defaults.AuthMethod,
            DefaultPermission = TryParsePermission(Read("GEMINI_SIDEKICK_DEFAULT_PERMISSION"), out PermissionLevel level) ? level : defaults.DefaultPermission,
            DefaultModel = Read("GEMINI_SIDEKICK_DEFAULT_MODEL"),
            StartTimeout = ReadSeconds("GEMINI_SIDEKICK_START_TIMEOUT") ?? defaults.StartTimeout,
            LoginWait = ReadSeconds("GEMINI_SIDEKICK_LOGIN_WAIT") ?? defaults.LoginWait,
            DefaultWait = ReadSeconds("GEMINI_SIDEKICK_DEFAULT_WAIT") ?? defaults.DefaultWait,
        };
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
