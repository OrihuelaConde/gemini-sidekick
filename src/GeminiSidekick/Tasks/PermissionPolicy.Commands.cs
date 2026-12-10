using System.Globalization;
using System.Text;

namespace GeminiSidekick.Tasks;

/// <summary>Holds the outcome of checking a shell command line against the read-only rules.</summary>
/// <param name="Allowed"><see langword="true"/> if the line only reads, and only inside the working directory.</param>
/// <param name="Reason">Why the line was rejected, written for the agent, or <see langword="null"/> if it was accepted.</param>
/// <param name="OutsideWorkingDirectory">
/// <see langword="true"/> if the line was rejected only because an argument can point outside the working directory.
/// </param>
public readonly record struct CommandVerdict(bool Allowed, string? Reason, bool OutsideWorkingDirectory)
{
    /// <summary>Gets the verdict for an accepted line.</summary>
    public static CommandVerdict Accepted => new(true, null, false);

    /// <summary>Creates the verdict for a rejected line.</summary>
    /// <param name="reason">Why the line was rejected.</param>
    /// <param name="outside">Whether the reason is a path outside the working directory.</param>
    /// <returns>The verdict.</returns>
    public static CommandVerdict Rejected(string reason, bool outside = false) => new(false, reason, outside);
}

public static partial class PermissionPolicy
{
    [System.Text.RegularExpressions.GeneratedRegex("%[A-Za-z_][A-Za-z0-9_()]*%")]
    private static partial System.Text.RegularExpressions.Regex EnvironmentReference();

    // A PowerShell provider path, such as env:NAME, HKLM:\Software, or FileSystem::C:\. A drive letter has one letter.
    [System.Text.RegularExpressions.GeneratedRegex("::|^[A-Za-z][A-Za-z0-9_]+:")]
    private static partial System.Text.RegularExpressions.Regex ProviderPath();

    // A switch of a Windows console tool, such as /s, /c:text, or /+3.
    [System.Text.RegularExpressions.GeneratedRegex(@"^/[A-Za-z?+][A-Za-z0-9\-]*(?::[^/\\]*)?$")]
    private static partial System.Text.RegularExpressions.Regex ConsoleSwitch();

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "tree", "pwd", "cd", "cat", "type", "head", "tail", "wc", "stat", "file", "which", "where", "echo",
        "grep", "findstr", "rg", "find", "sort",
        "get-childitem", "gci", "get-content", "gc", "select-string", "sls", "get-item", "test-path", "resolve-path",
        "get-location", "set-location", "measure-object", "select-object", "sort-object", "where-object", "format-table", "format-list", "out-string",
    };

    private static readonly HashSet<string> ReadOnlyGitCommands = new(StringComparer.Ordinal)
    {
        "status", "diff", "log", "show", "ls-files", "ls-tree", "blame", "rev-parse", "describe", "shortlog", "grep", "cat-file",
    };

    // Commands whose arguments name properties or text, never files.
    private static readonly HashSet<string> NoPathCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "pwd", "get-location", "measure-object", "select-object", "sort-object", "where-object", "format-table", "format-list", "out-string",
    };

    // Options that make an otherwise read-only command write a file or start another program.
    private static readonly string[] UnsafeOptions =
        ["--output", "--pre", "--ext-diff", "--textconv", "--filters", "--open-files-in-pager", "--compress-program", "--hostname-bin", "--compile", "-outfile", "-out", "--files0-from", "-files0-from"];

    // GNU tools and git accept any unambiguous prefix of a long option, such as --out for --output. These
    // options are real options of their own, and only look like prefixes of an unsafe one.
    private static bool IsSafeLongOption(string name, string option) => option.ToLowerInvariant() switch
    {
        // git cat-file has no --text, and takes it for --textconv, which runs a program.
        "--text" => name != "git cat-file",
        "--files" => name == "rg",
        "--file" => name is "grep" or "rg" or "git grep",
        _ => false,
    };

    // Global git options that change nothing but the output.
    private static readonly HashSet<string> SafeGitOptions = new(StringComparer.Ordinal) { "--no-pager", "-P", "--no-optional-locks" };

    private static readonly HashSet<string> SortObjectParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "-Property", "-Descending", "-Unique", "-CaseSensitive", "-Culture", "-Stable",
    };

    private static readonly string[] UnsafeFindPrefixes = ["-exec", "-ok", "-delete", "-fprint", "-fls"];

    private enum Dialect
    {
        Posix,
        PowerShell,
    }

    private readonly record struct Token(string Text, bool Expands, bool Piped = false, bool Quoted = false);

    /// <summary>Determines whether a shell command line only reads, so that it is safe at every permission level.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <returns><see langword="true"/> if every command in the line is on the read-only list.</returns>
    public static bool IsReadOnlyCommand(string? commandLine) => CheckCommand(commandLine, null).Allowed;

    /// <summary>Determines whether a shell command line only reads, and only inside a directory.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <param name="workingDirectory">
    /// The directory that the paths in the command line must stay in, or <see langword="null"/> to accept any path.
    /// </param>
    /// <returns><see langword="true"/> if <see cref="CheckCommand"/> accepts the line.</returns>
    public static bool IsReadOnlyCommand(string? commandLine, string? workingDirectory) => CheckCommand(commandLine, workingDirectory).Allowed;

    /// <summary>Checks whether a shell command line only reads, and only inside a directory.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <param name="workingDirectory">
    /// The directory that the paths in the command line must stay in, or <see langword="null"/> to accept any path.
    /// </param>
    /// <returns>The verdict, with the reason for a rejection.</returns>
    /// <remarks>
    /// <para>
    /// Antigravity has no tool to list or search files, and uses the shell for both. Without this check, a
    /// read-only task could only read files whose paths it already knows. The check is deliberately
    /// narrow: it rejects redirections, substitutions, script blocks, and any command or option that it
    /// doesn't know.
    /// </para>
    /// <para>
    /// The line is read twice, once as a POSIX shell reads it and once as PowerShell does, and both readings
    /// must pass. A backslash escapes a quote in the first and not in the second, so a quote that only one of
    /// them sees as text can't hide a separator from the check. Paths are checked in the reading of the shell
    /// that runs on the system of the working directory.
    /// </para>
    /// <para>
    /// The search pattern of grep, rg, git grep, findstr, and Select-String isn't a path, so a pattern such as
    /// <c>\.Files</c> isn't mistaken for a folder at the root of the drive.
    /// </para>
    /// </remarks>
    public static CommandVerdict CheckCommand(string? commandLine, string? workingDirectory)
    {
        try
        {
            return CheckCommandLine(commandLine, workingDirectory);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A line that the check can't read is a line that it can't call safe.
            return CommandVerdict.Rejected("the server couldn't read the command line. Write it in a plainer form");
        }
    }

    private static CommandVerdict CheckCommandLine(string? commandLine, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return CommandVerdict.Rejected("the command line is empty");
        }

        if (commandLine.IndexOfAny(['\n', '\r']) >= 0)
        {
            return CommandVerdict.Rejected("line breaks aren't accepted. Join commands with && or ; instead");
        }

        foreach (char c in commandLine)
        {
            if (c is not (' ' or '\t') && (char.IsControl(c) || char.IsWhiteSpace(c)
                || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                return CommandVerdict.Rejected($"the character U+{(int)c:X4} isn't accepted, because shells don't agree on whether it separates arguments. Use plain spaces");
            }
        }

        if (commandLine.Contains('`'))
        {
            return CommandVerdict.Rejected("backticks aren't accepted, because one shell runs what they enclose and another reads them as escapes");
        }

        if (commandLine.Contains("$(", StringComparison.Ordinal))
        {
            return CommandVerdict.Rejected("command substitutions ($( )) aren't accepted");
        }

        if (commandLine.IndexOfAny(['–', '—', '―', '‘', '’', '‚', '‛', '“', '”', '„']) >= 0)
        {
            return CommandVerdict.Rejected("typographic quotes and dashes aren't accepted, because PowerShell reads them as quotes and dashes. Use plain ASCII quotes and hyphens");
        }

        bool windows = workingDirectory is not null && IsWindowsPath(workingDirectory);
        foreach (Dialect dialect in (Dialect[])[Dialect.Posix, Dialect.PowerShell])
        {
            if (Parse(commandLine, dialect, out string? error) is not { } commands)
            {
                return CommandVerdict.Rejected(error!);
            }

            bool checkPaths = workingDirectory is not null && windows == (dialect == Dialect.PowerShell);
            foreach (List<Token> tokens in commands)
            {
                if (CheckSimpleCommand(tokens, checkPaths ? workingDirectory : null) is { } verdict)
                {
                    return verdict;
                }
            }
        }

        return CommandVerdict.Accepted;
    }

    private static bool IsWindowsPath(string path) =>
        (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') || path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>Splits a command line into its simple commands, and each command into its arguments without quotes.</summary>
    /// <returns>The commands, or <see langword="null"/> if the line holds something that the check doesn't accept.</returns>
    /// <remarks>
    /// Separators and redirections inside quotes are text, which matters for search patterns such as
    /// <c>"a|b"</c>. Anything that could make the shell read the line differently is rejected.
    /// </remarks>
    private static List<List<Token>>? Parse(string line, Dialect dialect, out string? error)
    {
        List<List<Token>> commands = [[]];
        var token = new StringBuilder();
        bool inToken = false;
        bool expands = false;
        bool piped = false;
        bool startedQuoted = false;
        char quote = '\0';
        error = null;

        // PowerShell ends an argument that starts with a quote where the quote closes, so "a"b is two
        // arguments. A POSIX shell reads one.
        // A comma goes on with the list, as in "a","b".
        bool EndsArgument(int index) => dialect == Dialect.PowerShell && startedQuoted && !(index + 1 < line.Length && line[index + 1] == ',');

        // In PowerShell, a doubled quote inside quotes of the same kind is one quote of text.
        bool DoubledQuote(int index) => dialect == Dialect.PowerShell && index + 1 < line.Length && line[index + 1] == line[index];

        void EndToken()
        {
            if (inToken)
            {
                commands[^1].Add(new Token(token.ToString(), expands, commands[^1].Count == 0 && piped, startedQuoted));
                token.Clear();
                inToken = false;
                expands = false;
            }

            startedQuoted = false;
        }

        // PowerShell takes any letter or digit in the name of a variable, and has $^, $$, and $?, which can be
        // empty. A POSIX shell has $@, $*, $#, $!, $-, and $[. A variable that the check doesn't see can hide
        // ".." or the name of an option, so both shells count in both readings.
        bool StartsVariable(int index) =>
            index + 1 < line.Length && (char.IsLetterOrDigit(line[index + 1]) || line[index + 1] is '_' or '{' or '(' or '[' or '@' or '*' or '?' or '#' or '!' or '$' or '^' or '-' or '=' or '~' or '+');

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote == '\'')
            {
                if (c == '\'' && DoubledQuote(i))
                {
                    token.Append(line[++i]);
                }
                else if (c == '\'')
                {
                    quote = '\0';
                    if (EndsArgument(i))
                    {
                        EndToken();
                    }
                }
                else
                {
                    token.Append(c);
                }

                continue;
            }

            if (quote == '"')
            {
                if (c == '"' && DoubledQuote(i))
                {
                    token.Append(line[++i]);
                }
                else if (c == '"')
                {
                    quote = '\0';
                    if (EndsArgument(i))
                    {
                        EndToken();
                    }
                }
                else if (dialect == Dialect.Posix && c == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\' or '$')
                {
                    token.Append(line[++i]);
                }
                else
                {
                    expands |= c == '$' && StartsVariable(i);
                    token.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    startedQuoted |= !inToken;
                    inToken = true;
                    break;
                case '@' when !inToken && i + 1 < line.Length && (char.IsLetter(line[i + 1]) || line[i + 1] is '_' or '{' or '(' or '?' or '$' or '^'):
                    error = "an argument that starts with @ outside quotes isn't accepted, because PowerShell passes the content of a variable there. Quote the text";
                    return null;
                case '\\' when dialect == Dialect.Posix:
                    // A backslash at the end of the line stays a backslash.
                    token.Append(i + 1 < line.Length ? line[++i] : c);
                    inToken = true;
                    break;
                case '$' when dialect == Dialect.Posix && i + 1 < line.Length && line[i + 1] is '\'' or '"':
                    error = "$'...' and $\"...\" quoting isn't accepted. Use plain quotes";
                    return null;
                case '^' when dialect == Dialect.PowerShell && i + 1 < line.Length && line[i + 1] == '"':
                    error = "^\" isn't accepted, because the Windows command prompt reads it as an escaped quote";
                    return null;
                case ' ' or '\t':
                    EndToken();
                    break;
                case '>' or '<':
                    error = "redirections (> or <) aren't accepted. Read the output instead of saving it";
                    return null;
                case '{' or '}':
                    error = "braces and script blocks ({ }) aren't accepted. In PowerShell, filter with Where-Object Path -notmatch 'text', or with Select-String -NotMatch, instead of a script block";
                    return null;
                case '(' or ')':
                    error = "parentheses outside quotes aren't accepted, because the shell runs what they contain. Quote the argument that holds them";
                    return null;
                case '&' or '|' or ';':
                    if (c != ';' && i + 1 < line.Length && line[i + 1] == c)
                    {
                        i++;
                    }
                    else if (c == '&')
                    {
                        error = "a single & isn't accepted, because it calls a program or starts a background job";
                        return null;
                    }

                    EndToken();
                    if (commands[^1].Count == 0)
                    {
                        error = "a separator (|, &&, ||, or ;) needs a command on each side";
                        return null;
                    }

                    piped = c == '|' && line[i - 1] != '|';
                    commands.Add([]);
                    break;
                default:
                    expands |= c == '$' && StartsVariable(i);
                    token.Append(c);
                    inToken = true;
                    break;
            }
        }

        if (quote != '\0')
        {
            error = dialect == Dialect.PowerShell && line.Contains("\\\"", StringComparison.Ordinal)
                ? "the quotes don't close in PowerShell, where a backslash doesn't escape a double quote. Put a pattern that contains double quotes in single quotes, or escape each of its double quotes in both shells, as in \"a\\\"b\\\"c\""
                : "a quote isn't closed";
            return null;
        }

        EndToken();
        if (commands[^1].Count == 0)
        {
            error = "a separator (|, &&, ||, or ;) needs a command on each side";
            return null;
        }

        return commands;
    }

    private static CommandVerdict? CheckSimpleCommand(List<Token> tokens, string? workingDirectory)
    {
        string written = tokens[0].Text;
        string name = (written.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? written[..^4] : written).ToLowerInvariant();
        List<Token> arguments = tokens[1..];

        bool exe = written.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (name == "git")
        {
            // The subcommand must come first, which also rejects global options such as -c and -C. Only
            // options that change nothing but the output can come before it.
            while (arguments.Count > 0 && SafeGitOptions.Contains(arguments[0].Text))
            {
                arguments = arguments[1..];
            }

            if (arguments.Count == 0 || !ReadOnlyGitCommands.Contains(arguments[0].Text))
            {
                return CommandVerdict.Rejected(arguments.Count > 0 && arguments[0].Text.StartsWith('-')
                    ? $"git options such as '{arguments[0].Text}' aren't accepted before the subcommand"
                    : $"'git {(arguments.Count > 0 ? arguments[0].Text : "")}' isn't a read-only git command");
            }

            name = "git " + arguments[0].Text;
            arguments = arguments[1..];
        }
        else if (!ReadOnlyCommands.Contains(name))
        {
            return CommandVerdict.Rejected($"'{written}' isn't on the list of read-only commands");
        }

        // In PowerShell, a cmdlet that takes paths also takes them from the pipe, where the check can't see
        // them, as in "echo C:\file | Get-Content". After a pipe, only commands that read the pipe as text pass.
        if (tokens[0].Piped && !PipeFilters.Contains(name))
        {
            return CommandVerdict.Rejected($"'{written}' isn't accepted after a pipe, because it can take the names of files from it. After a pipe, use a command that filters text, such as Select-String, grep, sort, or Select-Object", outside: true);
        }

        // After --%, PowerShell stops reading quotes and expands %NAME%.
        if (arguments.Any(argument => argument.Text == "--%" && !argument.Quoted))
        {
            return CommandVerdict.Rejected("--% isn't accepted, because PowerShell stops reading quotes after it");
        }

        // A cmdlet can save its output or its errors in a variable, which another command then reads.
        // grep -iv and cat -ev have the letters of the aliases -iv and -ev, so only cmdlets count.
        bool cmdlet = name.Contains('-') || (!exe && workingDirectory is not null && IsWindowsPath(workingDirectory) && CmdletAliases.Contains(name));
        if (cmdlet && !name.StartsWith("git ", StringComparison.Ordinal) && arguments.Where(argument => !argument.Quoted).Select(argument => argument.Text).FirstOrDefault(IsVariableParameter) is { } saved)
        {
            return CommandVerdict.Rejected($"the parameter '{saved}' saves a value in a variable, which the server can't follow");
        }

        // A variable can hold anything: a path, or part of the name of an option that writes a file.
        // The shell of the system of the working directory decides what is a variable.
        if (workingDirectory is not null && tokens.FirstOrDefault(token => token.Expands).Text is { } variable)
        {
            return CommandVerdict.Rejected($"the argument '{variable}' uses a variable, which can hold a path outside the working directory or an option. Write the text literally, and put a $ that is text in single quotes", outside: true);
        }

        if (UnsafeArgument(name, arguments) is { } option)
        {
            return CommandVerdict.Rejected($"the option '{option}' can write a file or start another program");
        }

        return workingDirectory is null ? null : OutsideArgument(name, exe, arguments, workingDirectory);
    }

    private static string? UnsafeArgument(string name, List<Token> arguments)
    {
        foreach (Token argument in arguments)
        {
            string text = argument.Text;
            if (UnsafeOptions.Any(option => text.Equals(option, StringComparison.OrdinalIgnoreCase) || text.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase)))
            {
                return text;
            }

            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                int equals = text.IndexOf('=');
                string option = equals < 0 ? text : text[..equals];
                if (option.Length >= 3 && !IsSafeLongOption(name, option)
                    && UnsafeOptions.Any(unsafeOption => unsafeOption.StartsWith("--", StringComparison.Ordinal) && unsafeOption.StartsWith(option, StringComparison.OrdinalIgnoreCase)))
                {
                    return text;
                }
            }

            bool unsafeOption = name switch
            {
                "find" => UnsafeFindPrefixes.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal)),

                // GNU sort -o and tree -o write the output to a file, also inside a group such as -uo.
                // Windows sort writes a file with /o and temporary files where /t says.
                // In PowerShell, sort is Sort-Object. GNU sort rejects these parameter names, so they are safe in both.
                "sort" => (!SortObjectParameters.Contains(text) && ShortGroupHas(text, 'o', values: "ktTS"))
                    || text.StartsWith("/o", StringComparison.OrdinalIgnoreCase) || text.StartsWith("/t", StringComparison.OrdinalIgnoreCase),
                "tree" => ShortGroupHas(text, 'o', values: ""),

                // file -C compiles a magic file and writes the result.
                "file" => ShortGroupHas(text, 'C', values: "efFmP"),

                // git grep -O opens the matching files with a program, and takes the program in the same argument.
                "git grep" => ShortGroupHas(text, 'O', values: "efABCm"),
                _ => false,
            };
            if (unsafeOption)
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>Determines whether a group of short options, such as <c>-uo</c>, holds an option.</summary>
    /// <remarks>The scan stops at an option that takes a value, because the rest of the group is that value.</remarks>
    private static bool ShortGroupHas(string text, char option, string values)
    {
        if (text.Length < 2 || text[0] != '-' || text[1] == '-')
        {
            return false;
        }

        foreach (char c in text.AsSpan(1))
        {
            if (c == option)
            {
                return true;
            }

            // The rest of the group is the value of this option. A flag that the list doesn't know doesn't end
            // the scan, so that it can't hide the option behind it.
            if (values.Contains(c))
            {
                return false;
            }
        }

        return false;
    }

    private static CommandVerdict? OutsideArgument(string name, bool exe, List<Token> arguments, string workingDirectory)
    {
        // Only the Windows console tools take "/s" switches. In PowerShell, dir, type, sort, and where are
        // aliases of cmdlets, which read "/s" as a folder at the root of the drive.
        bool windowsDirectory = IsWindowsPath(workingDirectory);
        // findstr exists only on Windows, so its switches are switches everywhere.
        bool switches = name == "findstr" || (windowsDirectory && (name == "tree" || (exe && name is "sort" or "where")));
        bool git = name.StartsWith("git ", StringComparison.Ordinal);
        HashSet<int> patterns = PatternArguments(name, arguments, out List<string> attachedFiles);
        bool noPaths = NoPathCommands.Contains(name);

        // Without a directory, cd goes to the home directory, and with - or + to a previous one.
        if (name is "cd" or "set-location"
            && (arguments.Count(argument => !argument.Text.StartsWith('-') || argument.Text == "-") != 1 || arguments.Any(argument => argument.Text is "-" or "+")))
        {
            return CommandVerdict.Rejected($"'{name}' needs exactly one folder inside the working directory. Without one, or with - or +, it goes to the home directory or to a previous folder", outside: true);
        }

        // Relative paths are checked against the working directory of the task, so a command must not move
        // to another directory that the task can read: from there, a relative path names something else.
        if (name is "cd" or "set-location" or "pushd" or "push-location" or "chdir" or "sl"
            && arguments.Select(argument => argument.Text).FirstOrDefault(folder => !folder.StartsWith('-') && !IsInside(folder, workingDirectory)) is { } away)
        {
            return CommandVerdict.Rejected($"'{name}' can only go to a folder inside the working directory, and '{away}' isn't one. Name the files there with absolute paths instead", outside: true);
        }

        bool operands = false;
        bool findstrOperands = false;
        for (int i = 0; i < arguments.Count; i++)
        {
            string token = arguments[i].Text;
            string previous = i > 0 ? arguments[i - 1].Text : "";
            bool onlyOperands = operands;
            operands |= token == "--";

            // findstr reads switches only before its first other argument. After it, "/env" is a file at the
            // root of the drive.
            bool findstrSwitch = name == "findstr" && !findstrOperands && token.Length >= 1 && token[0] is '/' or '-';
            findstrOperands |= name == "findstr" && !findstrSwitch;
            if (arguments[i].Expands)
            {
                return CommandVerdict.Rejected($"the argument '{token}' uses a variable, which can point outside the working directory. Write the path relative to the working directory instead", outside: true);
            }

            // The Windows command prompt expands %NAME% anywhere, also in text and in search patterns, and the
            // agent's environment can hold an API key. A git format, such as --format=%h%n, isn't a reference.
            if (windowsDirectory && !git && EnvironmentReference().IsMatch(token))
            {
                return CommandVerdict.Rejected($"the argument '{token}' holds an environment variable reference (%NAME%), which the Windows command prompt expands. Write the text or the path literally", outside: true);
            }

            if (noPaths || patterns.Contains(i))
            {
                continue;
            }

            // In zsh, =name expands to the path of a program.
            if (!windowsDirectory && token.StartsWith('='))
            {
                return CommandVerdict.Rejected($"the argument '{token}' starts with =, which zsh expands to the path of a program. Quote it, or write a path relative to the working directory", outside: true);
            }

            // findstr reads its switches in ways of its own: it takes a value after a group, as in /rc:text,
            // skips characters such as - and 0 inside one, and goes on reading switches after the color of
            // /a:. Only the plain forms pass.
            if (findstrSwitch && !IsPlainFindstrSwitch(token[1..]))
            {
                return CommandVerdict.Rejected($"the server doesn't accept the findstr switch '{token}'. Write a switch that takes a value apart, as in /si /c:text. For text that starts with / or -, use /c:text");
            }

            // where.exe takes "folder:pattern" and "$env:pattern", which name a folder that the path checks don't see.
            if (name == "where" && switches && token.IndexOf(':', token.Length >= 2 && char.IsAsciiLetter(token[0]) && token[1] == ':' ? 2 : 0) >= 0)
            {
                return CommandVerdict.Rejected($"the argument '{token}' uses the folder:pattern form of where.exe. Use /r with a folder inside the working directory instead", outside: true);
            }

            // findstr /d:, /g:, and /f: take a folder list or a file, in the same argument.
            if (findstrSwitch && token.Length >= 3 && char.ToLowerInvariant(token[1]) is 'd' or 'g' or 'f' && token[2] == ':')
            {
                foreach (string value in token[3..].Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (OutsidePath(value, switches: false, workingDirectory) is { } listed)
                    {
                        return listed;
                    }
                }

                continue;
            }

            // Options can carry a path as "--name=path", "-Name:path", or "-fpath", and PowerShell takes lists as "a,b".
            bool option = token.StartsWith('-');
            int separator = option ? token.IndexOfAny(['=', ':']) : -1;
            string main = separator >= 0 ? token[(separator + 1)..] : token;
            List<string> values = [.. main.Split(',', StringSplitOptions.RemoveEmptyEntries)];
            // The field separator of sort can be a slash, as in "sort -t/", "sort -nt/", "sort -t /", or
            // "sort --field-separator=/". Anywhere else, a lone slash is the root of the disk.
            bool sortSeparator = name == "sort" && !switches && !onlyOperands
                && (IsSortSeparatorGroup(token) || token is "--field-separator=/" or "--field-separator=\\"
                    || (token is "/" or "\\" && (previous == "--field-separator" || IsSortSeparatorGroup(previous + "/"))));
            if (sortSeparator || (name == "rg" && !onlyOperands && token is "--path-separator=/" or "--path-separator=\\"))
            {
                continue;
            }

            // The text that git log, diff, and show search for with -S and -G isn't a path. In other git
            // commands, these letters mean something else.
            // git --help opens a manual page in a pager or a browser. A pathspec that starts with a colon,
            // such as :/, starts from the root of the repository.
            if (git && !onlyOperands && token == "--help")
            {
                return CommandVerdict.Rejected("git --help isn't accepted, because it opens a pager or a browser");
            }

            if (git && token.StartsWith(':') && !patterns.Contains(i))
            {
                return CommandVerdict.Rejected($"the pathspec '{token}' starts from the root of the repository, which can be above the working directory. Write a path relative to the working directory", outside: true);
            }

            // git diff --no-index compares any two files, also outside a repository.
            if (name == "git diff" && (token == "--no-index" || token.StartsWith("--no-index=", StringComparison.Ordinal)))
            {
                return CommandVerdict.Rejected("git diff --no-index isn't accepted, because it reads files outside the repository. Read the two files instead", outside: true);
            }

            // After a lone -S, the text is exempt only when every argument before the -S is an option without
            // a value. Otherwise an option, such as --line-prefix, can take the -S as its own value, also
            // behind an empty argument that the shell drops, and then the text is a file.
            if (name is "git log" or "git diff" or "git show" && !onlyOperands
                && (token.StartsWith("-S", StringComparison.Ordinal) || token.StartsWith("-G", StringComparison.Ordinal)
                    || (previous is "-S" or "-G" && arguments.Take(i - 1).All(argument => GitSwitchesWithoutValue.Contains(argument.Text)))))
            {
                continue;
            }

            // where.exe /r and sort.exe /t take a folder in the next argument, which can start with a slash.
            bool folderOfSwitch = switches && ((name == "where" && previous.Equals("/r", StringComparison.OrdinalIgnoreCase))
                || (name == "sort" && previous.Equals("/t", StringComparison.OrdinalIgnoreCase)));

            if (option && !token.StartsWith("--", StringComparison.Ordinal) && AttachedValue(token, separator, cmdlet: !git && (name.Contains('-') || (windowsDirectory && !exe && CmdletAliases.Contains(name)))) is { } attached)
            {
                values.Add(attached);
            }

            foreach (string value in values)
            {
                // Home and environment references resolve to places that the text doesn't show. Git formats,
                // such as --format=%h%n, aren't environment references.
                if (value.StartsWith('~') || (windowsDirectory && !token.StartsWith("--", StringComparison.Ordinal) && EnvironmentReference().IsMatch(value)))
                {
                    return CommandVerdict.Rejected($"the argument '{token}' refers to the home directory or an environment variable, which can point outside the working directory. Write the path relative to the working directory instead", outside: true);
                }

                // PowerShell reads env:NAME, HKLM:\..., and FileSystem::... through its providers. Git reads HEAD:path as a revision.
                if (windowsDirectory && !git && ProviderPath().IsMatch(value))
                {
                    return CommandVerdict.Rejected($"the argument '{token}' is a PowerShell provider path, which reads outside the working directory. Write a path relative to the working directory instead", outside: true);
                }

                if (OutsidePath(value, switches && !option && !folderOfSwitch && (name != "findstr" || findstrSwitch) && IsKnownSwitch(name, value), workingDirectory) is { } verdict)
                {
                    return verdict;
                }
            }
        }

        foreach (string file in attachedFiles)
        {
            if (OutsidePath(file, switches: false, workingDirectory) is { } verdict)
            {
                return verdict;
            }
        }

        return null;
    }

    // Options of git log, diff, and show that take no value, so the argument after them is an option of its own.
    private static readonly HashSet<string> GitSwitchesWithoutValue = new(StringComparer.Ordinal)
    {
        "--oneline", "-p", "--patch", "--stat", "--all", "--name-only", "--name-status", "--pickaxe-regex", "--pickaxe-all", "-i", "--no-merges",
        "--reverse", "--follow", "--graph", "--decorate", "-w", "--no-color", "--cached", "--staged", "--shortstat", "--numstat", "--summary",
    };

    // One or more switches without a value, such as i or si, or one switch with its value.
    private static bool IsPlainFindstrSwitch(string text)
    {
        if (text.Length >= 2 && text[1] == ':')
        {
            return char.ToLowerInvariant(text[0]) switch
            {
                // /f: reads the names of the files to search from a file, where the check can't see them.
                'c' or 'd' or 'g' => true,
                'a' => text.Length is 3 or 4 && text.AsSpan(2).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0,
                _ => false,
            };
        }

        return text.Equals("offline", StringComparison.OrdinalIgnoreCase) || text.Equals("off", StringComparison.OrdinalIgnoreCase)
            || text.AsSpan().IndexOfAnyExcept("belrsvxinmopBELRSVXINMOP") < 0;
    }

    // Commands that read what a pipe gives them as text or as objects to filter, never as the names of files to open.
    private static readonly HashSet<string> PipeFilters = new(StringComparer.Ordinal)
    {
        "select-string", "sls", "findstr", "grep", "rg", "sort", "sort-object", "select-object", "select", "measure-object", "measure",
        "where-object", "where", "format-table", "ft", "format-list", "fl", "out-string", "head", "tail", "wc",
    };

    private static readonly string[] VariableParameters = ["outvariable", "errorvariable", "informationvariable", "warningvariable", "pipelinevariable"];

    // -OutVariable and its kind, also shortened, as in -OutV, or by their aliases -ov, -ev, -iv, -wv, and -pv.
    private static bool IsVariableParameter(string text)
    {
        if (text.Length < 3 || text[0] != '-' || text[1] == '-')
        {
            return false;
        }

        int colon = text.IndexOf(':');
        string parameter = (colon < 0 ? text[1..] : text[1..colon]).ToLowerInvariant();
        return parameter is "ov" or "ev" or "iv" or "wv" or "pv" or "pi"
            || (parameter.Length >= 3 && VariableParameters.Any(variable => variable.StartsWith(parameter, StringComparison.Ordinal)));
    }

    // In PowerShell, these names are aliases of cmdlets, unless the line names the program with .exe.
    private static readonly HashSet<string> CmdletAliases = new(StringComparer.Ordinal)
    {
        "gci", "gc", "gi", "sls", "dir", "ls", "cat", "type", "select", "sort", "where", "echo", "pwd", "measure", "group", "ft", "fl", "rvpa", "gm", "gp",
    };

    // A group of short options of sort that ends with -t and a slash as its value, such as -t/ or -nt/.
    private static bool IsSortSeparatorGroup(string token) =>
        token.Length >= 3 && token[0] == '-' && token[^2] == 't' && token[^1] is '/' or '\\'
        && token.AsSpan(1, token.Length - 3).IndexOfAnyExcept("bCcdfghiMmnRrsuVz") < 0;

    // tree, sort.exe, and where.exe have few switches, so anything else that starts with a slash is a path,
    // such as /Windows. findstr has many, and its patterns are found apart.
    private static bool IsKnownSwitch(string name, string value)
    {
        if (name == "findstr" || value.Length < 2)
        {
            return true;
        }

        string text = value[1..].ToLowerInvariant();
        return name switch
        {
            "where" => text is "r" or "q" or "f" or "t" or "?",
            "tree" => text is "f" or "a" or "?",
            "sort" => text is "r" or "l" or "m" or "rec" or "t" or "o" or "unique" or "?" || text.StartsWith('+'),
            _ => true,
        };
    }

    /// <summary>Finds a path attached to a short option, such as <c>/etc/passwd</c> in <c>-f/etc/passwd</c>.</summary>
    private static string? AttachedValue(string token, int separator, bool cmdlet)
    {
        int end = separator >= 0 ? separator : token.Length;
        for (int k = 2; k < end; k++)
        {
            if (token[k] is '/' or '\\' or '~' || (token[k] == '.' && k + 1 < token.Length && token[k + 1] == '.'))
            {
                return token[k..];
            }
        }

        // A drive letter right before the separator, as in -fC:\file.
        // After the options of a program, as in -fD:file or -bfD:file, the path can also be relative to the
        // folder of that drive. A cmdlet reads the same text as a parameter and its value, as in -ea:Stop.
        if (separator >= 3 && token[separator] == ':' && char.IsAsciiLetter(token[separator - 1])
            && (!cmdlet || separator + 1 == token.Length || token[separator + 1] is '/' or '\\'))
        {
            return token[(separator - 1)..];
        }

        return null;
    }

    private static CommandVerdict? OutsidePath(string value, bool switches, string workingDirectory)
    {
        // In some shells, a pattern such as .* or .[.] matches the folder above.
        if (value.Replace('\\', '/').Split('/').Any(part => part.Length >= 2 && part[0] == '.' && part[1] is '.' or '*' or '?' or '[' && part.IndexOfAny(['*', '?', '[']) >= 0))
        {
            return CommandVerdict.Rejected($"the pattern '{value}' can match '..', the folder above. Write a pattern that doesn't start with a dot", outside: true);
        }

        // Windows drops the spaces and the dots at the end of a name, so ".. " is the folder above.
        string path = string.Join('/', value.Replace('\\', '/').Split('/').Select(part =>
            part.Length > 2 && part.StartsWith("..", StringComparison.Ordinal) && part.AsSpan().IndexOfAnyExcept('.', ' ', '\t') < 0 ? ".." : part));
        bool changed = !string.Equals(path, value.Replace('\\', '/'), StringComparison.Ordinal);
        bool outside = LooksLikeOutsideCandidate(changed ? path : value, switches && !changed) && !IsInside(changed ? path : value, workingDirectory) && !IsInsideAdditional(changed ? path : value);

        // A POSIX shell on Windows, such as Git Bash, reads "\." as ".", so "a/\.\./\.\." climbs too.
        // It reads "C\:/x" as "C:/x" too. A backslash before another character is a Windows separator.
        if (!outside && (value.Contains("\\.", StringComparison.Ordinal) || value.Contains("\\:", StringComparison.Ordinal)))
        {
            string unescaped = value.Replace("\\", "");
            outside = (unescaped.Split('/').Contains("..") || LooksLikeOutsideCandidate(unescaped, switches: false)) && !IsInside(unescaped, workingDirectory);
        }

        // A path on a drive without a folder, such as D:file, starts from the current folder of that drive.
        outside |= value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':' && (value.Length == 2 || value[2] is not ('/' or '\\')) && IsWindowsPath(workingDirectory);

        return outside
            ? CommandVerdict.Rejected($"the path '{value}' is outside the working directory, and only the full-access level reads there", outside: true)
            : null;
    }

    // The directories that the task can read besides its working directory, for the check that runs on this thread.
    [ThreadStatic]
    private static IReadOnlyList<string>? t_additionalDirectories;

    // Only an absolute path can name a place in an additional directory: a relative one starts from the
    // working directory.
    private static bool IsInsideAdditional(string value)
    {
        string text = value.Trim().Replace('\\', '/');
        bool absolute = text.StartsWith('/') || (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':');
        return absolute && t_additionalDirectories is { } directories && directories.Any(directory => IsInside(value, directory));
    }

    /// <summary>Checks whether a shell command line only reads, and only inside the directories of a task.</summary>
    /// <param name="commandLine">The command line that the agent wants to run.</param>
    /// <param name="workingDirectory">The working directory of the task.</param>
    /// <param name="additionalDirectories">More directories that the task can read, which a command names with absolute paths.</param>
    /// <returns>The verdict, with the reason for a rejection.</returns>
    public static CommandVerdict CheckCommand(string? commandLine, string? workingDirectory, IReadOnlyList<string> additionalDirectories)
    {
        t_additionalDirectories = additionalDirectories.Count == 0 ? null : additionalDirectories;
        try
        {
            return CheckCommand(commandLine, workingDirectory);
        }
        finally
        {
            t_additionalDirectories = null;
        }
    }

    private static bool LooksLikeOutsideCandidate(string value, bool switches)
    {
        // On Windows, "/s" and "/c:text" are switches of findstr, tree, sort.exe, and where.exe.
        if (switches && ConsoleSwitch().IsMatch(value))
        {
            return false;
        }

        string text = value.Replace('\\', '/');
        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            return true;
        }

        if (text.StartsWith('/'))
        {
            return true;
        }

        return text == ".." || text.StartsWith("../", StringComparison.Ordinal) || text.Contains("/../", StringComparison.Ordinal) || text.EndsWith("/..", StringComparison.Ordinal);
    }

    /// <summary>Finds the arguments of a search command that hold its search pattern, which is text and not a path.</summary>
    /// <param name="name">The command, such as <c>grep</c> or <c>git grep</c>.</param>
    /// <param name="arguments">The arguments after the command.</param>
    /// <param name="attachedFiles">Receives the file names that options carry in the same argument, such as <c>-fpatterns.txt</c>.</param>
    /// <returns>
    /// The indexes of the pattern arguments. The set is empty when the command takes no pattern, or when an
    /// option that the method doesn't know leaves the position of the pattern in doubt.
    /// </returns>
    private static HashSet<int> PatternArguments(string name, List<Token> arguments, out List<string> attachedFiles)
    {
        attachedFiles = [];
        List<string> args = [.. arguments.Select(argument => argument.Text)];
        return name switch
        {
            "grep" => GrepPatterns(args, GrepSyntax, stopAtDashes: false, attachedFiles),
            "rg" => GrepPatterns(args, RipgrepSyntax, stopAtDashes: false, attachedFiles),
            "git grep" => GrepPatterns(args, GitGrepSyntax, stopAtDashes: true, attachedFiles),
            "findstr" => FindstrPatterns(args),
            // PowerShell never reads a quoted argument as the name of a parameter, and a comma goes on with a
            // list across a space. Then the positions of the pattern are in doubt, and every argument is checked.
            "select-string" or "sls" => arguments.Any(argument => (argument.Quoted && argument.Text.StartsWith('-')) || argument.Text.StartsWith(',') || argument.Text.EndsWith(','))
                ? []
                : SelectStringPatterns(args),
            _ => [],
        };
    }

    private sealed record OptionSyntax(string ShortFlags, string ShortValues, HashSet<string> LongFlags, HashSet<string> LongValues);

    private static readonly OptionSyntax GrepSyntax = new(
        "abcEFGhHiIlLnoPqrRsTuUvVwxyzZ0123456789",
        "efmABCdD",
        ["--extended-regexp", "--fixed-strings", "--basic-regexp", "--perl-regexp", "--ignore-case", "--no-ignore-case", "--word-regexp", "--line-regexp",
         "--null-data", "--no-messages", "--invert-match", "--byte-offset", "--line-number", "--no-line-number", "--line-buffered", "--with-filename", "--no-filename",
         "--only-matching", "--quiet", "--silent", "--binary", "--text", "--recursive", "--dereference-recursive", "--files-without-match",
         "--files-with-matches", "--count", "--initial-tab", "--null", "--color", "--colour", "--no-group-separator", "--unix-byte-offsets"],
        ["--regexp", "--file", "--max-count", "--after-context", "--before-context", "--context", "--directories", "--devices", "--include", "--exclude",
         "--exclude-from", "--exclude-dir", "--label", "--binary-files", "--group-separator"]);

    private static readonly OptionSyntax RipgrepSyntax = new(
        "abcFHhiIlLnNopqsSuUvVwxz0.",
        "eEfgjmMrtTABCd",
        ["--hidden", "--no-ignore", "--follow", "--smart-case", "--case-sensitive", "--ignore-case", "--fixed-strings", "--word-regexp", "--line-regexp",
         "--invert-match", "--count", "--count-matches", "--files", "--files-with-matches", "--files-without-match", "--json", "--vimgrep", "--line-number",
         "--no-line-number", "--column", "--no-column", "--heading", "--no-heading", "--with-filename", "--no-filename", "--only-matching", "--trim",
         "--stats", "--multiline", "--multiline-dotall", "--pcre2", "--null", "--null-data", "--text", "--binary", "--search-zip", "--no-messages",
         "--quiet", "--unrestricted", "--no-config", "--one-file-system", "--passthru", "--byte-offset", "--crlf", "--no-ignore-vcs", "--no-ignore-parent",
         "--no-ignore-dot", "--no-ignore-global", "--no-ignore-exclude", "--no-ignore-files", "--no-require-git", "--pretty", "--include-zero", "--sort-files",
         "--line-buffered", "--block-buffered", "--no-unicode", "--glob-case-insensitive", "--no-pcre2-unicode"],
        ["--regexp", "--file", "--glob", "--iglob", "--type", "--type-not", "--type-add", "--type-clear", "--max-count", "--after-context",
         "--before-context", "--context", "--max-columns", "--threads", "--encoding", "--replace", "--max-depth", "--ignore-file", "--max-filesize",
         "--path-separator", "--context-separator", "--field-match-separator", "--field-context-separator", "--colors", "--color", "--sort", "--sortr",
         "--pre-glob", "--engine", "--dfa-size-limit", "--regex-size-limit", "--hyperlink-format"]);

    private static readonly OptionSyntax GitGrepSyntax = new(
        "aiIwvhHlLzcnopqWFEGPr0123456789",
        "efABCm",
        ["--cached", "--untracked", "--no-index", "--exclude-standard", "--no-exclude-standard", "--recurse-submodules", "--text", "--ignore-case",
         "--word-regexp", "--invert-match", "--full-name", "--extended-regexp", "--basic-regexp", "--fixed-strings", "--perl-regexp", "--line-number",
         "--no-line-number", "--column", "--files-with-matches", "--name-only", "--files-without-match", "--null", "--only-matching", "--count",
         "--no-color", "--color", "--break", "--heading", "--show-function", "--function-context", "--and", "--or", "--not", "--all-match", "--quiet",
         "--no-textconv", "--recursive", "--no-recursive"],
        ["--regexp", "--file", "--max-depth", "--threads", "--max-count", "--context", "--after-context", "--before-context"]);

    private static HashSet<int> GrepPatterns(List<string> args, OptionSyntax syntax, bool stopAtDashes, List<string> attachedFiles)
    {
        HashSet<int> patterns = [];
        HashSet<int> values = [];
        bool explicitPattern = false;
        int end = args.Count;

        // First pass: the options, which can come after the pattern, and whether one of them gives the pattern.
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                end = i;
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                int equals = arg.IndexOf('=');
                string option = equals < 0 ? arg : arg[..equals];
                // rg --files lists the files that it would search, and takes no pattern.
                if (option is "--regexp" or "--file" || (option == "--files" && syntax == RipgrepSyntax))
                {
                    explicitPattern = true;
                }

                if (equals >= 0)
                {
                    if (option == "--regexp")
                    {
                        patterns.Add(i);
                    }

                    continue;
                }

                if (syntax.LongValues.Contains(option))
                {
                    if (option == "--regexp" && i + 1 < args.Count)
                    {
                        patterns.Add(i + 1);
                    }

                    values.Add(++i);
                }
                else if (!syntax.LongFlags.Contains(option))
                {
                    // An option that may take the next argument as its value: the pattern can't be located.
                    return [];
                }

                continue;
            }

            if (arg.Length < 2 || arg[0] != '-')
            {
                continue;
            }

            for (int j = 1; j < arg.Length; j++)
            {
                char c = arg[j];
                if (syntax.ShortValues.Contains(c))
                {
                    bool attached = j + 1 < arg.Length;
                    if (c is 'e' or 'f')
                    {
                        explicitPattern = true;
                    }

                    if (attached)
                    {
                        if (c == 'e')
                        {
                            patterns.Add(i);
                        }
                        else if (c == 'f')
                        {
                            attachedFiles.Add(arg[(j + 1)..]);
                        }
                    }
                    else
                    {
                        if (c == 'e' && i + 1 < args.Count)
                        {
                            patterns.Add(i + 1);
                        }

                        values.Add(++i);
                    }

                    break;
                }

                if (!syntax.ShortFlags.Contains(c))
                {
                    return [];
                }
            }
        }

        if (explicitPattern)
        {
            return patterns;
        }

        // Second pass: without -e or -f, the first argument that isn't an option or an option's value is the pattern.
        for (int i = 0; i < args.Count; i++)
        {
            if (i == end)
            {
                if (stopAtDashes)
                {
                    // git grep takes only paths after "--".
                    break;
                }

                if (i + 1 < args.Count)
                {
                    patterns.Add(i + 1);
                }

                break;
            }

            if (values.Contains(i) || (args[i].Length > 1 && args[i][0] == '-'))
            {
                continue;
            }

            patterns.Add(i);
            break;
        }

        return patterns;
    }

    private static HashSet<int> FindstrPatterns(List<string> args)
    {
        // findstr takes its switches in one argument each, such as /i or /c:text, also with - instead of /.
        // /c: gives the pattern, and /g: reads the patterns from a file. Otherwise the first other argument
        // holds the patterns.
        HashSet<int> patterns = [];
        bool explicitPattern = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg.Length >= 3 && arg[0] is '/' or '-' && arg[2] == ':' && char.ToLowerInvariant(arg[1]) is 'c' or 'g')
            {
                explicitPattern = true;
                if (char.ToLowerInvariant(arg[1]) == 'c')
                {
                    patterns.Add(i);
                }
            }
        }

        if (!explicitPattern)
        {
            int first = args.FindIndex(arg => !arg.StartsWith('/') && !arg.StartsWith('-'));
            if (first >= 0)
            {
                patterns.Add(first);
            }
        }

        return patterns;
    }

    private static readonly string[] SelectStringSwitches =
        ["simplematch", "casesensitive", "list", "notmatch", "allmatches", "quiet", "raw", "noemphasis", "verbose", "debug"];

    private static readonly string[] SelectStringParameters =
        ["path", "literalpath", "pattern", "include", "exclude", "encoding", "context", "culture", "inputobject",
         "erroraction", "warningaction", "informationaction", "progressaction", "errorvariable", "warningvariable",
         "informationvariable", "outvariable", "outbuffer", "pipelinevariable"];

    // The aliases of common parameters, which PowerShell matches exactly.
    private static readonly Dictionary<string, string> SelectStringAliases = new(StringComparer.Ordinal)
    {
        ["ea"] = "erroraction", ["wa"] = "warningaction", ["infa"] = "informationaction", ["ev"] = "errorvariable",
        ["wv"] = "warningvariable", ["iv"] = "informationvariable", ["ov"] = "outvariable", ["ob"] = "outbuffer",
        ["pv"] = "pipelinevariable", ["proga"] = "progressaction", ["lp"] = "literalpath", ["pspath"] = "literalpath",
    };

    private static HashSet<int> SelectStringPatterns(List<string> args)
    {
        // PowerShell accepts any unique prefix of a parameter name. Pattern is the first positional parameter.
        HashSet<int> patterns = [];
        HashSet<int> values = [];
        bool named = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg.Length < 2 || arg[0] != '-')
            {
                continue;
            }

            int colon = arg.IndexOf(':');
            string written = (colon < 0 ? arg[1..] : arg[1..colon]).ToLowerInvariant();
            string[] switches = [.. SelectStringSwitches.Where(s => s.StartsWith(written, StringComparison.Ordinal))];
            string[] parameters = [.. SelectStringParameters.Where(p => p.StartsWith(written, StringComparison.Ordinal))];
            string? exact = SelectStringAliases.GetValueOrDefault(written) ?? SelectStringSwitches.Concat(SelectStringParameters).FirstOrDefault(n => n == written);
            if (exact is null && switches.Length + parameters.Length != 1)
            {
                // An unknown or ambiguous parameter: the pattern can't be located.
                return [];
            }

            string parameter = exact ?? (switches.Length == 1 ? switches[0] : parameters[0]);
            if (SelectStringSwitches.Contains(parameter))
            {
                continue;
            }

            bool isPattern = parameter == "pattern";
            named |= isPattern;
            if (colon >= 0)
            {
                if (isPattern)
                {
                    patterns.Add(i);
                }
            }
            else if (i + 1 < args.Count)
            {
                if (isPattern)
                {
                    patterns.Add(i + 1);
                }

                values.Add(++i);
            }
        }

        if (!named)
        {
            for (int i = 0; i < args.Count; i++)
            {
                if (!values.Contains(i) && !(args[i].Length > 1 && args[i][0] == '-'))
                {
                    patterns.Add(i);
                    break;
                }
            }
        }

        return patterns;
    }
}
