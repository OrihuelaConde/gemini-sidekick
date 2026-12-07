using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GeminiSidekick.Acp;

/// <summary>Owns the child process that runs the ACP agent and its lifetime.</summary>
/// <remarks>
/// On Windows the process joins a job object that terminates the whole tree when this process exits,
/// so a crash of the server never leaves an agent running in the background.
/// </remarks>
public sealed class AgentProcess : IDisposable
{
    private readonly Process _process;
    private readonly bool _viaShell;
    private nint _job;

    private AgentProcess(Process process, bool viaShell, string resolvedPath)
    {
        _process = process;
        _viaShell = viaShell;
        ResolvedPath = resolvedPath;
    }

    /// <summary>Gets the full path of the executable that was started.</summary>
    public string ResolvedPath { get; }

    /// <summary>Gets the stream that carries data to the agent's standard input.</summary>
    public Stream Input => _process.StandardInput.BaseStream;

    /// <summary>Gets the stream that carries data from the agent's standard output.</summary>
    public Stream Output => _process.StandardOutput.BaseStream;

    /// <summary>Gets a value indicating whether the process has exited.</summary>
    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>Gets the most recent lines that the agent wrote to standard error.</summary>
    public StderrBuffer Stderr { get; } = new();

    /// <summary>Finds the full path of a command, the way the operating system shell does.</summary>
    /// <param name="command">A command name or a path.</param>
    /// <returns>The full path, or <see langword="null"/> if the command isn't found.</returns>
    public static string? Resolve(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim().Trim('"'));
        string[] extensions = OperatingSystem.IsWindows()
            ? ["", .. (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [""];

        bool hasDirectory = command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar);
        IEnumerable<string> directories = hasDirectory
            ? [""]
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string directory in directories)
        {
            foreach (string extension in extensions)
            {
                // On Windows a file without an extension is never executable, so skip the bare name
                // unless the caller already wrote the extension.
                if (OperatingSystem.IsWindows() && extension.Length == 0 && !Path.HasExtension(command))
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.GetFullPath(Path.Combine(directory.Trim('"'), command + extension));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (File.Exists(candidate) && IsExecutable(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    // A shell skips a file on PATH that it can't execute, so do the same.
    private static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Finds the agent executable on <c>PATH</c> and, failing that, in the private copy that T3 Code keeps.</summary>
    /// <param name="command">A command name or a path.</param>
    /// <returns>The full path, or <see langword="null"/> if no copy is found.</returns>
    /// <remarks>
    /// The Antigravity CLI on <c>PATH</c> is the supported setup. Claude Desktop and Claude Code don't always
    /// inherit the terminal's <c>PATH</c>, so the search continues in the directory where the official
    /// installer puts the CLI. The last resort is a convenience for computers where T3 Code installed the
    /// official binary from the ACP Registry. The fallbacks apply only to the bare <c>agy</c> command.
    /// </remarks>
    public static string? Locate(string command)
    {
        if (Resolve(command) is { } path)
        {
            return path;
        }

        string name = command.Trim().Trim('"');
        if (!name.Equals("agy", StringComparison.OrdinalIgnoreCase) && !name.Equals("agy.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string fileName = OperatingSystem.IsWindows() ? "agy.exe" : "agy";

        // The official installer's default location: %LOCALAPPDATA%\agy\bin on Windows, ~/.local/bin elsewhere.
        string installed = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", fileName)
            : Path.Combine(home, ".local", "bin", fileName);
        if (File.Exists(installed))
        {
            return installed;
        }

        string registryTools = Path.Combine(home, ".t3", "tools", "antigravity-acp");
        try
        {
            if (!Directory.Exists(registryTools))
            {
                return null;
            }

            // Each installed version has its own directory. Take the most recent one.
            return Directory.EnumerateFiles(registryTools, fileName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly HashSet<string> ReservedDataDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity", "antigravity-cli", "antigravity-browser-profile", "config", "tmp",
    };

    /// <summary>
    /// Creates the agent data directory that the server manages, with a settings file that makes
    /// Antigravity ask for permission before every edit and command.
    /// </summary>
    /// <param name="name">The name of the directory under <c>~/.gemini</c>.</param>
    /// <returns>The path of the settings file, or <see langword="null"/> if the name isn't allowed or the file can't be written.</returns>
    /// <remarks>
    /// Antigravity reads <c>toolPermission</c> only from the settings file of its data directory. A
    /// directory of the server's own keeps the setting away from the user's interactive sessions, while
    /// the sign-in and the user's skills and rules, which live elsewhere, stay shared. The method keeps
    /// the other keys of an existing file.
    /// </remarks>
    public static string? PrepareDataDirectory(string name)
    {
        // The directory must be the server's own: never one that Antigravity uses for the user, nor a path
        // that leaves ~/.gemini.
        if (!IsOwnDataDirectoryName(name))
        {
            return null;
        }

        if (DataDirectoryPath(name) is not { } directory)
        {
            return null;
        }

        string path = Path.Combine(directory, "settings.json");
        try
        {
            JsonObject settings = [];
            if (File.Exists(path))
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject existing)
                {
                    return null;
                }

                settings = existing;
                if (settings.Str("toolPermission") == "strict")
                {
                    return path;
                }
            }

            settings["toolPermission"] = "strict";
            Directory.CreateDirectory(directory);

            // Write a whole new file and swap it in, so that another server that starts now never reads half a file.
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, settings.ToJsonString() + Environment.NewLine);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Gets the full path of <c>~/.gemini</c>, where the agent keeps its data.</summary>
    /// <returns>The path, or <see langword="null"/> if the home directory is unknown.</returns>
    public static string? GeminiHome()
    {
        // The agent finds its home directory through the environment, so do the same.
        string? home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".gemini");
    }

    /// <summary>Gets the full path of an agent data directory under <c>~/.gemini</c>.</summary>
    /// <param name="name">The name of the directory.</param>
    /// <returns>The path, or <see langword="null"/> if the name isn't one that the server can manage.</returns>
    public static string? DataDirectoryPath(string name)
    {
        if (!IsOwnDataDirectoryName(name))
        {
            return null;
        }

        return GeminiHome() is { } home ? Path.Combine(home, name) : null;
    }

    /// <summary>Tells whether a name is a plain folder name that Antigravity doesn't use for its own data.</summary>
    /// <param name="name">The directory name to check.</param>
    /// <returns><see langword="true"/> if the server can manage a directory with that name.</returns>
    public static bool IsOwnDataDirectoryName(string name)
    {
        if (name.Length is 0 or > 64 || name[0] == '.' || name[^1] is '.' or ' ')
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                return false;
            }
        }

        return !ReservedDataDirectoryNames.Contains(name);
    }

    /// <summary>Starts the agent process with redirected standard streams.</summary>
    /// <param name="command">The command name or path of the agent executable.</param>
    /// <param name="arguments">The arguments to pass to the executable.</param>
    /// <param name="environment">Environment variables to set for the agent only, in addition to the server's own.</param>
    /// <returns>The running process.</returns>
    /// <exception cref="FileNotFoundException">The command isn't found.</exception>
    public static AgentProcess Start(string command, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null)
    {
        string path = Locate(command)
            ?? throw new FileNotFoundException($"Could not find '{command}' on PATH. Install the Antigravity CLI (https://antigravity.google/docs/getting-started?tab=cli), or set GEMINI_SIDEKICK_AGY_PATH to the full path of its executable.");

        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
            StandardErrorEncoding = new System.Text.UTF8Encoding(false),
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
        };

        // The agent and every command that it runs inherit this environment, so the server's own key stays out of it.
        info.Environment.Remove("GEMINI_SIDEKICK_API_KEY");
        foreach ((string name, string value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[name] = value;
        }

        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool viaShell = OperatingSystem.IsWindows() && extension is ".cmd" or ".bat";
        if (viaShell)
        {
            // CreateProcess can't run batch shims directly with predictable quoting, so go through cmd.exe.
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            info.Arguments = $"/d /s /c \"\"{path}\" {string.Join(' ', arguments.Select(QuoteForCmd))}\"";
        }
        else
        {
            info.FileName = path;
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException($"Could not start '{path}'.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not start '{path}': {ex.Message} Check that the file is the Antigravity CLI and that you can run it, or set GEMINI_SIDEKICK_AGY_PATH to the full path of its executable.");
        }

        var agent = new AgentProcess(process, viaShell, path);
        if (OperatingSystem.IsWindows())
        {
            agent.AttachToJob();
        }

        _ = Task.Run(agent.PumpStderrAsync);
        Log.Info($"Started the agent: {path} {string.Join(' ', arguments)} (pid {process.Id}).");
        return agent;
    }

    /// <summary>Waits for the process to exit.</summary>
    /// <param name="cancellationToken">A token that abandons the wait.</param>
    /// <returns>A task that completes when the process exits.</returns>
    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _process.WaitForExitAsync(cancellationToken);

    /// <summary>Stops the agent, giving it the chance to clean up its temporary files.</summary>
    /// <returns>A task that completes when the process tree is gone.</returns>
    public async Task StopAsync()
    {
        if (HasExited)
        {
            return;
        }

        try
        {
            _process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }

        if (await WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // The agent can be a self-extracting launcher that deletes its extraction directory only if it
            // outlives its worker. Terminate the workers first and let the launcher exit on its own.
            foreach (int child in GetWorkerProcessIds())
            {
                KillTree(child);
            }

            if (await WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                return;
            }
        }

        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Log.Debug($"Could not kill the agent process: {ex.Message}");
        }

        await WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _process.Dispose();
        if (OperatingSystem.IsWindows() && _job != 0)
        {
            NativeMethods.CloseHandle(_job);
            _job = 0;
        }
    }

    private static string QuoteForCmd(string argument) =>
        argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^')
            ? argument
            : "\"" + argument.Replace("\"", "\\\"") + "\"";

    private static void KillTree(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private async Task<bool> WaitAsync(TimeSpan timeout)
    {
        using var source = new CancellationTokenSource(timeout);
        try
        {
            await _process.WaitForExitAsync(source.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return HasExited;
        }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } raw)
            {
                // The agent can print the API key, for example in a request URL.
                string line = Secrets.Redact(raw);
                Stderr.Add(line);
                Log.Debug($"agent stderr: {line}");
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private unsafe void AttachToJob()
    {
        nint job = NativeMethods.CreateJobObject(0, 0);
        if (job == 0)
        {
            Log.Debug($"CreateJobObject failed with error {Marshal.GetLastPInvokeError()}.");
            return;
        }

        var info = default(NativeMethods.JobObjectExtendedLimitInfo);
        info.BasicLimitInformation.LimitFlags = NativeMethods.JobObjectLimitKillOnJobClose;
        bool configured = NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, &info, (uint)sizeof(NativeMethods.JobObjectExtendedLimitInfo));
        if (!configured || !NativeMethods.AssignProcessToJobObject(job, _process.Handle))
        {
            Log.Debug($"Could not place the agent in a job object (error {Marshal.GetLastPInvokeError()}).");
            NativeMethods.CloseHandle(job);
            return;
        }

        _job = job;
    }

    [SupportedOSPlatform("windows")]
    private List<int> GetWorkerProcessIds()
    {
        Dictionary<int, List<int>> childrenByParent = SnapshotChildren();
        int root = _process.Id;

        // When a batch shim started the agent, the real agent is the shell's child.
        if (_viaShell && childrenByParent.TryGetValue(root, out List<int>? shellChildren) && shellChildren.Count > 0)
        {
            root = shellChildren[0];
        }

        return childrenByParent.TryGetValue(root, out List<int>? workers) ? workers : [];
    }

    [SupportedOSPlatform("windows")]
    private static unsafe Dictionary<int, List<int>> SnapshotChildren()
    {
        var result = new Dictionary<int, List<int>>();
        nint snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.Th32csSnapProcess, 0);
        if (snapshot == NativeMethods.InvalidHandle)
        {
            return result;
        }

        try
        {
            var entry = default(NativeMethods.ProcessEntry32);
            entry.Size = (uint)sizeof(NativeMethods.ProcessEntry32);
            if (!NativeMethods.Process32First(snapshot, &entry))
            {
                return result;
            }

            do
            {
                int parent = (int)entry.ParentProcessId;
                if (!result.TryGetValue(parent, out List<int>? list))
                {
                    result[parent] = list = [];
                }

                list.Add((int)entry.ProcessId);
            }
            while (NativeMethods.Process32Next(snapshot, &entry));
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }

        return result;
    }
}

/// <summary>Keeps the last lines of the agent's standard error for diagnostics.</summary>
public sealed class StderrBuffer
{
    private const int Capacity = 40;
    private readonly Queue<string> _lines = new();
    private readonly Lock _gate = new();

    /// <summary>Occurs when the agent writes a line to standard error.</summary>
    public event Action<string>? LineReceived;

    /// <summary>Appends a line and discards the oldest one when the buffer is full.</summary>
    /// <param name="line">The line to append.</param>
    public void Add(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > Capacity)
            {
                _lines.Dequeue();
            }
        }

        LineReceived?.Invoke(line);
    }

    /// <summary>Returns the buffered lines, oldest first.</summary>
    /// <returns>A snapshot of the buffer.</returns>
    public string[] Snapshot()
    {
        lock (_gate)
        {
            return [.. _lines];
        }
    }
}
