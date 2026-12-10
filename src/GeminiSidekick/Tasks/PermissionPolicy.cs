using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Maps a permission level to the answer for each permission request that the agent sends.</summary>
public static partial class PermissionPolicy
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

        // A title can hold the name of a file, such as "Edit Terminal.cs", which says nothing about the
        // tool. Only the words of a title that aren't a file name or a path count.
        static string Words(string? text) => string.Join(' ', (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.TrimEnd('.', '?', '!', ':', ','))
            .Select(word => word.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && word.IndexOfAny(['/', '\\']) < 0 ? word[..^4] : word)
            .Where(word => word.IndexOfAny(['.', '/', '\\']) < 0));

        string haystack = string.Join(' ', toolCall.Str("name"), Words(toolCall.Str("title")), Words(title)).ToLowerInvariant();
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

    /// <summary>Determines whether a path is a directory or a path below it.</summary>
    /// <param name="path">An absolute path, or a path relative to <paramref name="directory"/>.</param>
    /// <param name="directory">The absolute path of the directory.</param>
    /// <returns><see langword="true"/> if <paramref name="path"/> resolves to a place inside <paramref name="directory"/>.</returns>
    /// <remarks>
    /// The comparison works on the text of the paths, for Windows and POSIX forms alike, and doesn't follow
    /// symbolic links.
    /// </remarks>
    public static bool IsInside(string path, string directory)
    {
        List<string>? root = Normalize(directory, null);
        List<string>? target = root is null ? null : Normalize(path, root);
        if (root is null || target is null || target.Count < root.Count)
        {
            return false;
        }

        // A drive letter means Windows, where names don't distinguish case. The usual macOS volume doesn't either.
        StringComparison comparison = (root.Count > 0 && root[0].EndsWith(':')) || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < root.Count; i++)
        {
            if (!string.Equals(root[i], target[i], comparison))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Resolves the symbolic links and junctions in every part of a path.</summary>
    /// <param name="path">An absolute path on this computer.</param>
    /// <returns>The path of the place that <paramref name="path"/> names.</returns>
    /// <exception cref="IOException">A link can't be read, or the links form a loop.</exception>
    public static string RealPath(string path) => RealPath(path, 0);

    private static string RealPath(string path, int depth)
    {
        if (depth > 16)
        {
            throw new IOException($"Too many levels of links in '{path}'.");
        }

        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        string current = root;
        foreach (string part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
            {
                FileSystemInfo target = info.ResolveLinkTarget(returnFinalTarget: true) ?? throw new IOException($"The link '{current}' can't be read.");
                current = RealPath(target.FullName, depth + 1);
            }
        }

        return current;
    }

    private static List<string>? Normalize(string path, List<string>? relativeTo)
    {
        string text = path.Trim().Replace('\\', '/');
        if (text.StartsWith("//", StringComparison.Ordinal))
        {
            // A network path is never inside a local directory.
            return null;
        }

        // Antigravity writes Windows paths in locations as "/C:/dir".
        if (text.Length >= 3 && text[0] == '/' && char.IsAsciiLetter(text[1]) && text[2] == ':')
        {
            text = text[1..];
        }

        bool drive = text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':';
        List<string> segments;
        if (drive || text.StartsWith('/'))
        {
            segments = [];
        }
        else if (relativeTo is not null)
        {
            segments = [.. relativeTo];
        }
        else
        {
            return null;
        }

        foreach (string segment in text.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments;
    }

    /// <summary>Determines whether a path names one of git's own files, such as <c>.git/config</c> or a hook.</summary>
    /// <param name="path">The path that the agent reported.</param>
    /// <returns><see langword="true"/> if a part of the path is <c>.git</c>.</returns>
    /// <remarks>
    /// git runs the programs that its configuration and its hooks name, so a task that can change them can
    /// run any program with a read-only git command. Windows drops the dots and spaces at the end of a name.
    /// </remarks>
    public static bool IsGitInternal(string path) =>
        path.Replace('\\', '/').Split('/').Any(part => part.TrimEnd('.', ' ').Equals(".git", StringComparison.OrdinalIgnoreCase)
            || part.StartsWith(".git:", StringComparison.OrdinalIgnoreCase));

    /// <summary>Determines whether a tool kind changes the user's computer.</summary>
    /// <param name="kind">The ACP tool kind.</param>
    /// <returns><see langword="true"/> for edits, deletions, moves, and commands.</returns>
    public static bool IsMutation(string kind) => kind is "edit" or "delete" or "move" or "execute";

    /// <summary>Writes the instructions that tell the agent what a permission level allows.</summary>
    /// <param name="level">The permission level of the task.</param>
    /// <returns>The instructions.</returns>
    /// <remarks>
    /// The answers to permission requests enforce a level, but an agent that is denied an operation tends to
    /// end its turn without a word. The instructions state the limits up front, so the agent reports what it
    /// would have done instead. They are also the only limit on an agent that doesn't ask before it acts.
    /// </remarks>
    public static string Instructions(PermissionLevel level) => level switch
    {
        PermissionLevel.ReadOnly =>
            "Permission level for this task: read-only. Don't create, modify, move, or delete any file. " +
            "You can read files in the working directory and fetch web pages. " + CommandRules + " If the task " +
            "calls for a change, another command, or a file outside the working directory, describe exactly what you would " +
            "change, run, or read instead of doing it. " + SingleTurn,
        PermissionLevel.AcceptEdits =>
            "Permission level for this task: accept-edits. You can create, edit, and delete files in the working directory. " +
            CommandRules + " If the task calls for another command or for a file outside the working directory, say what " +
            "the user should run or provide. " + SingleTurn,
        _ => SingleTurn,
    };

    /// <summary>Writes the instructions for a permission level and for what a task adds to it.</summary>
    /// <param name="level">The permission level of the task.</param>
    /// <param name="additionalDirectories">The directories that the task can read besides its working directory.</param>
    /// <param name="allowedCommands">The exact command lines that the user approved for the task.</param>
    /// <returns>The instructions.</returns>
    public static string Instructions(PermissionLevel level, IReadOnlyList<string> additionalDirectories, IReadOnlyList<string> allowedCommands, bool asksUser = false)
    {
        string text = Instructions(level);
        if (level != PermissionLevel.FullAccess && additionalDirectories.Count > 0)
        {
            text += " Besides the working directory, you can read, but not change, files in these directories, which you name with absolute paths: "
                + string.Join("; ", additionalDirectories) + ".";
        }

        if (level == PermissionLevel.AcceptEdits && allowedCommands.Count > 0)
        {
            text += " The user also approved these commands, which you can run to check your work. Write each exactly as it is here, alone on the command line, "
                + "from the working directory: " + string.Join("; ", allowedCommands.Select(command => $"`{command}`")) + ".";
        }

        if (asksUser && level != PermissionLevel.FullAccess)
        {
            text += " In this task, when the work truly needs one operation beyond these limits, attempt it once instead of only describing it: "
                + "the user is then asked, and may allow that one operation. If it is denied, go on without it.";
        }

        return text;
    }

    /// <summary>Normalizes a command line for the comparison with the commands that the user approved.</summary>
    /// <param name="commandLine">The command line.</param>
    /// <returns>The line without leading or trailing spaces, and without repeated spaces outside quotes.</returns>
    public static string NormalizeCommand(string commandLine)
    {
        // Spaces inside quotes are part of an argument, so they stay as they are.
        var text = new System.Text.StringBuilder();
        char quote = '\0';
        foreach (char c in commandLine.Trim())
        {
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is ' ' or '\t')
            {
                if (text.Length == 0 || text[^1] != ' ')
                {
                    text.Append(' ');
                }

                continue;
            }

            text.Append(c);
        }

        return text.ToString();
    }

    /// <summary>States the forms of shell command that <see cref="CheckCommand"/> accepts, for the agent.</summary>
    private const string CommandRules =
        "You can run shell commands that only read, to list directories and print and search files. The server checks each " +
        "command line as text before it runs, and accepts it when all of these hold: every command is ls, dir, tree, pwd, cd, " +
        "cat, type, head, tail, wc, stat, file, which, where, echo, grep, findstr, rg, find, sort, Get-ChildItem, Get-Content, " +
        "Select-String, Get-Item, Test-Path, Resolve-Path, Get-Location, Set-Location, Measure-Object, Select-Object, " +
        "Sort-Object, Where-Object, Format-Table, Format-List, Out-String, or git status, diff, log, show, ls-files, ls-tree, " +
        "blame, rev-parse, describe, shortlog, grep, or cat-file; commands are joined only with |, &&, ||, or ;; the line has " +
        "no redirection (> or <), braces or script block, parentheses outside quotes, command substitution, backtick, or " +
        "variable ($name, %NAME%, or ~); no option writes a file or starts a program; and every path stays inside the " +
        "working directory, so use relative paths. Quote search patterns. Backslashes inside a quoted pattern are fine, as " +
        "in git grep -n \"\\.Files\"; put a pattern that contains double quotes in single quotes. In PowerShell, filter " +
        "with Where-Object Path -notmatch 'text' instead of a script block. To explore, prefer one recursive command to many " +
        "small ones: git ls-files or Get-ChildItem -Recurse -Name to list the files, and git grep -n, rg -n, grep -rn, or " +
        "Get-ChildItem -Recurse | Select-String to search them all at once. A denied command doesn't end the task: go on " +
        "with a command that fits these rules.";

    private const string SingleTurn =
        "Complete the task yourself in this turn and report the result in your final message. Don't hand work to a " +
        "subagent or to a background task, because its result doesn't reach the caller.";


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
