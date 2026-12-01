using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Maps a permission level to the answer for each permission request that the agent sends.</summary>
public static partial class PermissionPolicy
{
    [System.Text.RegularExpressions.GeneratedRegex("%[A-Za-z_][A-Za-z0-9_()]*%")]
    private static partial System.Text.RegularExpressions.Regex EnvironmentReference();

    [System.Text.RegularExpressions.GeneratedRegex(@"\$[A-Za-z_{]")]
    private static partial System.Text.RegularExpressions.Regex VariableReference();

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

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "tree", "pwd", "cd", "cat", "type", "head", "tail", "wc", "stat", "file", "which", "where", "echo",
        "grep", "findstr", "rg", "find", "sort",
        "get-childitem", "gci", "get-content", "gc", "select-string", "sls", "get-item", "test-path", "resolve-path",
        "get-location", "set-location", "measure-object", "select-object", "sort-object", "format-table", "format-list", "out-string",
    };

    private static readonly HashSet<string> ReadOnlyGitCommands = new(StringComparer.Ordinal)
    {
        "status", "diff", "log", "show", "ls-files", "ls-tree", "blame", "rev-parse", "describe", "shortlog", "grep", "cat-file",
    };

    // Options that make an otherwise read-only command write a file or start another program.
    private static readonly string[] UnsafeOptions = ["-exec", "-execdir", "-ok", "-okdir", "-delete", "-fprint", "-fls", "-o", "--output", "--pre", "--ext-diff", "--textconv", "-outfile", "-out"];

    /// <summary>Determines whether a shell command line only reads, so that it is safe at every permission level.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <returns><see langword="true"/> if every command in the line is on the read-only list.</returns>
    /// <remarks>
    /// Antigravity has no tool to list or search files, and uses the shell for both. Without this list, a
    /// read-only task could only read files whose paths it already knows. The check is deliberately
    /// narrow: it rejects redirections, substitutions, script blocks, and any command or option that it
    /// doesn't know, and an unexpected quote can only cause a rejection.
    /// </remarks>
    public static bool IsReadOnlyCommand(string? commandLine) => IsReadOnlyCommand(commandLine, null);

    /// <summary>Determines whether a shell command line only reads, and only inside a directory.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <param name="workingDirectory">
    /// The directory that the paths in the command line must stay in, or <see langword="null"/> to accept any path.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if every command in the line is on the read-only list and no argument names
    /// a path outside <paramref name="workingDirectory"/>.
    /// </returns>
    public static bool IsReadOnlyCommand(string? commandLine, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || ParseCommands(commandLine) is not { Count: > 0 } commands)
        {
            return false;
        }

        return commands.All(tokens => IsReadOnlySimpleCommand(tokens) && (workingDirectory is null || StaysInside(tokens, workingDirectory)));
    }

    /// <summary>Splits a command line into its simple commands, and each command into its arguments without quotes.</summary>
    /// <returns>The commands, or <see langword="null"/> if the line holds something that the check doesn't accept.</returns>
    /// <remarks>
    /// Separators and redirections inside quotes are text, which matters for search patterns such as
    /// <c>"a|b"</c>. Anything that could make the shell read the line differently is rejected: substitutions,
    /// escaped quotes, an unclosed quote, and a single ampersand.
    /// </remarks>
    private static List<List<string>>? ParseCommands(string commandLine)
    {
        if (commandLine.IndexOfAny(['`', '\n', '\r']) >= 0 || commandLine.Contains("$(") || commandLine.Contains("\\\"") || commandLine.Contains("\\'"))
        {
            return null;
        }

        List<List<string>> commands = [[]];
        var token = new System.Text.StringBuilder();
        bool inToken = false;
        char quote = '\0';

        void EndToken()
        {
            if (inToken)
            {
                commands[^1].Add(token.ToString());
                token.Clear();
                inToken = false;
            }
        }

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    token.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    inToken = true;
                    break;
                case ' ' or '\t':
                    EndToken();
                    break;
                case '>' or '<' or '{' or '}':
                    return null;
                case '&' or '|' or ';':
                    if (c != ';' && i + 1 < commandLine.Length && commandLine[i + 1] == c)
                    {
                        i++;
                    }
                    else if (c == '&')
                    {
                        // A single ampersand starts a background job or calls a program.
                        return null;
                    }

                    EndToken();
                    if (commands[^1].Count == 0)
                    {
                        return null;
                    }

                    commands.Add([]);
                    break;
                default:
                    token.Append(c);
                    inToken = true;
                    break;
            }
        }

        if (quote != '\0')
        {
            return null;
        }

        EndToken();
        return commands[^1].Count == 0 ? null : commands;
    }

    private static bool IsReadOnlySimpleCommand(List<string> tokens)
    {
        string name = tokens[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? tokens[0][..^4] : tokens[0];
        List<string> arguments = tokens[1..];
        if (arguments.Any(argument => UnsafeOptions.Any(option =>
                argument.Equals(option, StringComparison.OrdinalIgnoreCase) || argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        if (name.Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            // The subcommand must come first, which also rejects global options such as -c and -C.
            return arguments.Count > 0 && ReadOnlyGitCommands.Contains(arguments[0]);
        }

        return ReadOnlyCommands.Contains(name);
    }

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

        // A drive letter means Windows, where names don't distinguish case.
        StringComparison comparison = root.Count > 0 && root[0].EndsWith(':') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < root.Count; i++)
        {
            if (!string.Equals(root[i], target[i], comparison))
            {
                return false;
            }
        }

        return true;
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

    private static bool StaysInside(List<string> tokens, string workingDirectory)
    {
        // Only the Windows console tools take "/s" switches, which look like paths elsewhere.
        bool windowsDirectory = workingDirectory.Length >= 2 && workingDirectory[1] == ':';
        bool windows = windowsDirectory
            || tokens[0].ToLowerInvariant() is "findstr" or "findstr.exe" or "dir" or "tree" or "where" or "where.exe" or "sort" or "sort.exe" or "type";

        foreach (string token in tokens.Skip(1))
        {
            // Home and environment references resolve to places that the text doesn't show.
            if (token.StartsWith('~') || VariableReference().IsMatch(token) || (windowsDirectory && EnvironmentReference().IsMatch(token)))
            {
                return false;
            }

            // Options can carry a path as "--name=path" or "-Name:path", and PowerShell takes lists as "a,b".
            int separator = token.StartsWith('-') ? token.IndexOfAny(['=', ':']) : -1;
            foreach (string value in (separator >= 0 ? token[(separator + 1)..] : token).Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (LooksLikeOutsideCandidate(value, windows) && !IsInside(value, workingDirectory))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool LooksLikeOutsideCandidate(string value, bool windows)
    {
        string text = value.Replace('\\', '/');
        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            return true;
        }

        if (text.StartsWith('/'))
        {
            // On Windows, "/s" and "/c:text" are switches of dir and findstr.
            bool isSwitch = windows && !text.StartsWith("//", StringComparison.Ordinal)
                && text.Length >= 2 && (char.IsAsciiLetter(text[1]) || text[1] == '?')
                && text.IndexOf('/', 1) < 0
                && (text.Length <= 3 || text.IndexOf(':') is > 0 and <= 3);
            return !isSwitch;
        }

        return text == ".." || text.StartsWith("../", StringComparison.Ordinal) || text.Contains("/../", StringComparison.Ordinal) || text.EndsWith("/..", StringComparison.Ordinal);
    }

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
            "You can read files in the working directory and fetch web pages, and you can run read-only shell commands to explore: list directories, " +
            "print and search files (for example ls, dir, cat, type, grep, findstr, find, Get-ChildItem, Get-Content, Select-String), " +
            "and git status, diff, log, show, ls-files, and blame. Every other command is denied, and so are redirections, " +
            "script blocks, command substitutions, and any path outside the working directory. Use relative paths. If the task " +
            "calls for a change, another command, or a file outside the working directory, describe exactly what you would " +
            "change, run, or read instead of doing it. " + SingleTurn,
        PermissionLevel.AcceptEdits =>
            "Permission level for this task: accept-edits. You can create, edit, and delete files in the working directory. " +
            "You can run read-only shell commands to explore: list directories, print and search files, and git status, diff, " +
            "log, show, ls-files, and blame. Every other command is denied, and so are redirections, script blocks, " +
            "command substitutions, and any path outside the working directory. Use relative paths. If the task calls for " +
            "another command or for a file outside the working directory, say what the user should run or provide. " + SingleTurn,
        _ => SingleTurn,
    };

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
