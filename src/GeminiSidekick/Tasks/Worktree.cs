using System.Diagnostics;

namespace GeminiSidekick.Tasks;

/// <summary>Describes the git worktree that a session works in.</summary>
/// <param name="Path">The root of the worktree.</param>
/// <param name="Branch">The branch that the worktree created.</param>
/// <param name="Repository">The root of the repository that the worktree belongs to.</param>
/// <param name="WorkingDirectory">The folder inside the worktree that matches the folder that the caller named.</param>
/// <param name="Dirty">Whether the repository had uncommitted changes, which the worktree doesn't hold.</param>
public sealed record WorktreeInfo(string Path, string Branch, string Repository, string WorkingDirectory, bool Dirty);

/// <summary>Creates git worktrees, so that a task can change files without touching the user's checkout.</summary>
public static class Worktree
{
    /// <summary>Creates a worktree and a branch at the current commit of a repository.</summary>
    /// <param name="directory">A directory inside the repository.</param>
    /// <param name="stateDirectory">The server's state directory, which holds the worktrees, or <see langword="null"/> to use the temporary directory.</param>
    /// <param name="cancellationToken">A token that abandons the work.</param>
    /// <returns>The worktree.</returns>
    /// <exception cref="TaskRequestException">The directory isn't in a git repository, or git fails.</exception>
    public static async Task<WorktreeInfo> CreateAsync(string directory, string? stateDirectory, CancellationToken cancellationToken)
    {
        (int code, string output, string error) = await GitAsync(directory, ["rev-parse", "--show-toplevel"], cancellationToken).ConfigureAwait(false);
        if (code != 0 || output.Trim().Length == 0)
        {
            throw new TaskRequestException($"worktree needs a git repository, and '{directory}' isn't in one ({Brief(error)}). Omit worktree, or set cwd to a folder of the repository.");
        }

        string repository = System.IO.Path.GetFullPath(output.Trim());
        (_, string status, _) = await GitAsync(repository, ["status", "--porcelain"], cancellationToken).ConfigureAwait(false);

        string suffix = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        string branch = $"gemini-sidekick/{suffix}";
        string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(stateDirectory ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gemini-sidekick"), "worktrees", $"{System.IO.Path.GetFileName(repository)}-{suffix}"));
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TaskRequestException($"Could not create the folder for the worktree '{path}': {ex.Message}");
        }

        (code, _, error) = await GitAsync(repository, ["worktree", "add", "-b", branch, "--", path, "HEAD"], cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new TaskRequestException($"git couldn't create the worktree ({Brief(error)}). A repository without commits has nothing to branch from.");
        }

        // Git knows where the folder is in the repository, also when the caller reached it through a link.
        (code, string prefix, _) = await GitAsync(directory, ["rev-parse", "--show-prefix"], cancellationToken).ConfigureAwait(false);
        string relative = code == 0 ? prefix.Trim().TrimEnd('/') : "";
        string workingDirectory = relative.Length == 0 ? path : System.IO.Path.GetFullPath(System.IO.Path.Combine(path, relative));
        if (!PermissionPolicy.IsInside(workingDirectory, path) || !Directory.Exists(workingDirectory))
        {
            // The folder holds only files that git doesn't track, so the worktree doesn't have it.
            workingDirectory = path;
        }

        return new WorktreeInfo(path, branch, repository, workingDirectory, status.Trim().Length > 0);
    }

    /// <summary>Lists the changes in a worktree, as <c>git status --short</c> prints them.</summary>
    /// <param name="worktree">The worktree.</param>
    /// <returns>The lines of the status, or <see langword="null"/> if git fails.</returns>
    public static async Task<List<string>?> ChangesAsync(WorktreeInfo worktree)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            (int code, string output, _) = await GitAsync(worktree.Path, ["status", "--short"], timeout.Token).ConfigureAwait(false);
            return code == 0 ? [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd())] : null;
        }
        catch (Exception ex) when (ex is TaskRequestException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Removes a worktree and its branch, when nothing came to use them.</summary>
    /// <param name="worktree">The worktree.</param>
    /// <returns>A task that completes when git has answered. A failure only leaves the worktree behind.</returns>
    public static async Task RemoveAsync(WorktreeInfo worktree)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await GitAsync(worktree.Repository, ["worktree", "remove", "--force", "--", worktree.Path], timeout.Token).ConfigureAwait(false);
            await GitAsync(worktree.Repository, ["branch", "-D", "--", worktree.Branch], timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TaskRequestException or OperationCanceledException)
        {
        }
    }

    private static string Brief(string text)
    {
        string line = text.Trim().Split('\n')[0].Trim();
        return line.Length == 0 ? "git gave no message" : line.Length <= 200 ? line : line[..197] + "...";
    }

    private static async Task<(int Code, string Output, string Error)> GitAsync(string directory, string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,

            // Git writes paths in UTF-8, also on Windows, where the default would be the console's code page.
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Without this setting, git writes a name with an accent as a quoted string of escapes.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Git must never stop to ask for something.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new IOException("The process didn't start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            throw new TaskRequestException($"worktree needs git, and it couldn't be started: {ex.Message}");
        }

        using (process)
        {
            process.StandardInput.Close();
            // The reads end when the process does, or when it is killed below, so they take no token of their own.
            Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                cancellationToken.ThrowIfCancellationRequested();
                throw new TaskRequestException("git didn't answer within 60 seconds.");
            }
        }
    }
}
