using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Maps a permission level to the answer for each permission request that the agent sends.</summary>
public static class PermissionPolicy
{
    private static readonly string[] ExecuteTools = ["run_command", "execute", "shell", "terminal", "bash", "powershell"];
    private static readonly string[] EditTools = ["edit_file", "replace_file_content", "multi_replace_file_content", "create_file", "write_to_file", "write_file", "delete_file", "move_file", "rename_file"];
    private static readonly string[] ReadTools = ["view_file", "read_file", "list_dir", "grep_search", "find_by_name", "read_many_files", "glob"];
    private static readonly string[] FetchTools = ["read_url_content", "search_web", "web_fetch", "google_web_search"];

    /// <summary>Classifies a tool call into an ACP tool kind.</summary>
    /// <param name="toolCall">The tool call fields known so far. Any member can be missing.</param>
    /// <param name="title">The title of the permission request, if the request carries one.</param>
    /// <returns>
    /// The declared kind when the agent sends a specific one. Otherwise a kind inferred from the tool name,
    /// or <c>other</c> when nothing matches.
    /// </returns>
    public static string Classify(JsonObject? toolCall, string? title)
    {
        string? kind = toolCall.Str("kind");
        if (!string.IsNullOrEmpty(kind) && kind != "other")
        {
            return kind;
        }

        string haystack = string.Join(' ', toolCall.Str("name"), toolCall.Str("title"), title).ToLowerInvariant();
        JsonObject? input = toolCall.Obj("rawInput");

        if (ExecuteTools.Any(haystack.Contains) || HasKey(input, "CommandLine", "command_line", "command"))
        {
            return "execute";
        }

        if (EditTools.Any(haystack.Contains) || HasKey(input, "TargetFile", "CodeContent", "ReplacementContent"))
        {
            return "edit";
        }

        if (FetchTools.Any(haystack.Contains))
        {
            return "fetch";
        }

        return ReadTools.Any(haystack.Contains) ? "read" : "other";
    }

    /// <summary>Determines whether a permission level allows a tool kind.</summary>
    /// <param name="level">The permission level of the task.</param>
    /// <param name="kind">The ACP tool kind.</param>
    /// <returns><see langword="true"/> if the level allows the kind.</returns>
    public static bool Allows(PermissionLevel level, string kind) => level switch
    {
        PermissionLevel.FullAccess => true,
        PermissionLevel.AcceptEdits => kind is "read" or "search" or "think" or "fetch" or "edit" or "delete" or "move",
        _ => kind is "read" or "search" or "think" or "fetch",
    };

    /// <summary>Determines whether a tool kind changes the user's computer.</summary>
    /// <param name="kind">The ACP tool kind.</param>
    /// <returns><see langword="true"/> for edits, deletions, moves, and commands.</returns>
    public static bool IsMutation(string kind) => kind is "edit" or "delete" or "move" or "execute";

    /// <summary>Writes the instructions that tell the agent what a permission level allows.</summary>
    /// <param name="level">The permission level of the task.</param>
    /// <returns>The instructions, or <see langword="null"/> if the level has no restriction to state.</returns>
    /// <remarks>
    /// The answers to permission requests enforce a level, but an agent that is denied an operation tends to
    /// end its turn without a word. The instructions state the limits up front, so the agent reports what it
    /// would have done instead. They are also the only limit on an agent that doesn't ask before it acts.
    /// </remarks>
    public static string? Instructions(PermissionLevel level) => level switch
    {
        PermissionLevel.ReadOnly =>
            "Permission level for this task: read-only. Don't create, modify, move, or delete any file, and don't run shell commands. " +
            "You can read and search files and fetch web pages. If the task calls for a change or a command, " +
            "describe exactly what you would change or run instead of doing it.",
        PermissionLevel.AcceptEdits =>
            "Permission level for this task: accept-edits. You can create, edit, and delete files in the working directory. " +
            "Don't run shell commands: they are denied. If the task calls for a command, say which command the user should run.",
        _ => null,
    };

    /// <summary>Picks the option that expresses a decision among the options that the agent offers.</summary>
    /// <param name="options">The <c>options</c> member of the permission request.</param>
    /// <param name="allow">The decision to express.</param>
    /// <returns>The identifier of the option, or <see langword="null"/> if no option expresses the decision.</returns>
    /// <remarks>
    /// The method prefers one-time options, so a decision never outlives the request. It never treats an
    /// option of unknown kind as approval.
    /// </remarks>
    public static string? SelectOption(JsonArray? options, bool allow)
    {
        string once = allow ? "allow_once" : "reject_once";
        string always = allow ? "allow_always" : "reject_always";
        return Find(once) ?? Find(always);

        string? Find(string kind) => options?
            .Where(option => option.Str("kind") == kind)
            .Select(option => option.Str("optionId"))
            .FirstOrDefault(id => id is not null);
    }

    private static bool HasKey(JsonObject? input, params string[] keys) => input is not null && keys.Any(input.ContainsKey);
}
