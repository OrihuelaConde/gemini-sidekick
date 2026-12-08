namespace GeminiSidekick.Tasks;

/// <summary>Describes a task that a caller wants to delegate.</summary>
/// <param name="Prompt">The task description to send to the agent.</param>
public sealed record TaskRequest(string Prompt)
{
    /// <summary>Gets a short label for the task, or <see langword="null"/> to derive one from the prompt.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the directory for a new session. Ignored for follow-ups.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the session to continue or to fork, or <see langword="null"/> to create a session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets a value indicating whether the task runs in a new session that branches from <see cref="SessionId"/>.</summary>
    public bool Fork { get; init; }

    /// <summary>Gets the permission level, or <see langword="null"/> to use the session's or the default one.</summary>
    public PermissionLevel? Permission { get; init; }

    /// <summary>Gets the model to select, or <see langword="null"/> to keep the current one.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the thinking level to select, or <see langword="null"/> to keep the current one.</summary>
    public string? Thinking { get; init; }

    /// <summary>Gets the paths of the images to send with the prompt.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>Gets the paths of the text files to send with the prompt.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>
    /// Gets the directories that the session can read besides its working directory, or <see langword="null"/>
    /// to keep the ones of the session.
    /// </summary>
    public IReadOnlyList<string>? AdditionalDirectories { get; init; }

    /// <summary>
    /// Gets the exact command lines that the user approved for the accept-edits level, or <see langword="null"/>
    /// to keep the ones of the session.
    /// </summary>
    public IReadOnlyList<string>? AllowCommands { get; init; }

    /// <summary>
    /// Gets a value indicating whether the task can ask the user, through its MCP task, before the server
    /// denies an operation.
    /// </summary>
    public bool AskUser { get; init; }

    /// <summary>Gets a value indicating whether a new session works in a git worktree of its own.</summary>
    public bool Worktree { get; init; }
}
