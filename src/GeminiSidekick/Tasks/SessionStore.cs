using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Describes a session that the server started, as the server keeps it across restarts.</summary>
/// <param name="Id">The session identifier that the agent assigned.</param>
/// <param name="WorkingDirectory">The working directory of the session.</param>
/// <param name="Permission">The permission level of the last task in the session.</param>
/// <param name="Model">The model selected for the session, if the server selected one.</param>
/// <param name="Thinking">The thinking level selected for the session, if the server selected one.</param>
public sealed record StoredSession(string Id, string WorkingDirectory, PermissionLevel Permission, string? Model, string? Thinking)
{
    /// <summary>Gets the title of the first task of the session, which tells the sessions apart in a list.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the time of the last task of the session, in UTC.</summary>
    public DateTime? LastUsed { get; init; }

    /// <summary>Gets the number of tasks that ran in the session.</summary>
    public int Tasks { get; init; }

    /// <summary>Gets the directories that the session can read besides its working directory.</summary>
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];

    /// <summary>Gets the session that this one was forked from, if any.</summary>
    public string? ForkedFrom { get; init; }

    /// <summary>Gets the git worktree that the session works in, if it has one.</summary>
    public WorktreeInfo? Worktree { get; init; }
}

/// <summary>Keeps the list of the sessions that the server started, so that a follow-up can resume one after a restart.</summary>
/// <remarks>
/// <para>
/// The list holds only sessions that this server created. The agent can list every conversation of the user,
/// including ones from other tools, and a follow-up must never reach those.
/// </para>
/// <para>
/// All members are safe to call from multiple threads, and from several servers at once: a change holds a
/// lock file while it reads and writes the list. A damaged file is set aside and reads as an empty list. A
/// file that can't be read stops the change, so that it isn't overwritten.
/// </para>
/// </remarks>
public sealed class SessionStore
{
    private const int Limit = 200;
    private readonly Lock _gate = new();
    private readonly string? _path;

    /// <summary>Initializes a new instance of the <see cref="SessionStore"/> class.</summary>
    /// <param name="directory">The directory of the file, or <see langword="null"/> to keep the list in memory only.</param>
    public SessionStore(string? directory) => _path = directory is null ? null : Path.Combine(directory, "gemini-sidekick-sessions.json");

    private readonly List<StoredSession> _memory = [];

    /// <summary>Finds a session that the server started.</summary>
    /// <param name="id">The session identifier.</param>
    /// <returns>The session, or <see langword="null"/> if the server didn't start it.</returns>
    public StoredSession? Find(string id)
    {
        lock (_gate)
        {
            return Read(repair: false)?.FirstOrDefault(session => session.Id == id);
        }
    }

    /// <summary>Lists the most recent sessions.</summary>
    /// <param name="count">The most sessions to return.</param>
    /// <returns>The sessions, most recent first.</returns>
    public IReadOnlyList<StoredSession> Recent(int count)
    {
        lock (_gate)
        {
            return [.. (Read(repair: false) ?? []).Take(count)];
        }
    }

    /// <summary>Lists the most recent sessions, with the ones of a directory first.</summary>
    /// <param name="count">The most sessions to return.</param>
    /// <param name="directory">The directory whose sessions go first.</param>
    /// <returns>The sessions of the directory, most recent first, and then the others.</returns>
    public IReadOnlyList<StoredSession> Recent(int count, string directory)
    {
        lock (_gate)
        {
            List<StoredSession> sessions = Read(repair: false) ?? [];
            return [.. sessions.Where(session => SameDirectory(session.WorkingDirectory, directory)).Concat(sessions.Where(session => !SameDirectory(session.WorkingDirectory, directory))).Take(count)];
        }
    }

    private static bool SameDirectory(string a, string b) =>
        PermissionPolicy.IsInside(a, b) && PermissionPolicy.IsInside(b, a);

    /// <summary>Records a session, or updates it, as the most recent one.</summary>
    /// <param name="session">The session.</param>
    public void Save(StoredSession session)
    {
        lock (_gate)
        {
            using FileStream? fileLock = AcquireFileLock();
            if (_path is not null && fileLock is null)
            {
                Log.Warn($"Could not save session {session.Id}: another Gemini Sidekick server is holding the list of sessions in {_path}.");
                return;
            }

            if (Read(repair: true) is not { } sessions)
            {
                return;
            }

            sessions.RemoveAll(existing => existing.Id == session.Id);
            sessions.Insert(0, session);
            if (sessions.Count > Limit)
            {
                sessions.RemoveRange(Limit, sessions.Count - Limit);
            }

            Write(sessions);
        }
    }

    /// <summary>Takes the lock file that keeps other servers from changing the list at the same time.</summary>
    /// <returns>The open lock file, or <see langword="null"/> if the list is in memory or the lock stays taken for 5 seconds.</returns>
    private FileStream? AcquireFileLock()
    {
        if (_path is null)
        {
            return null;
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>Reads the list.</summary>
    /// <returns>The sessions, most recent first, or <see langword="null"/> if the file exists and can't be read.</returns>
    /// <param name="repair">Whether to set a damaged file aside. Only a caller that holds the lock file does.</param>
    private List<StoredSession>? Read(bool repair)
    {
        if (_path is null)
        {
            return [.. _memory];
        }

        string content;
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            content = ReadWithRetry(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not read the list of sessions in {_path}: {ex.Message}");
            return null;
        }

        try
        {
            if (JsonNode.Parse(content) is not JsonObject root)
            {
                throw new System.Text.Json.JsonException("The file doesn't hold a JSON object.");
            }

            List<StoredSession> sessions = [];
            foreach (JsonNode? node in root.Arr("sessions") ?? [])
            {
                if (node.Str("id") is { Length: > 0 } id && node.Str("cwd") is { Length: > 0 } cwd)
                {
                    Settings.TryParsePermission(node.Str("permission"), out PermissionLevel permission);
                    sessions.Add(new StoredSession(id, cwd, permission, node.Str("model"), node.Str("thinking"))
                    {
                        Title = node.Str("title"),
                        LastUsed = DateTime.TryParse(node.Str("lastUsed"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime used) ? used : null,
                        Tasks = (int)(node.Num("tasks") ?? 0),
                        AdditionalDirectories = [.. (node.Arr("directories") ?? []).Select(item => item is JsonValue value && value.TryGetValue(out string? text) ? text : null).OfType<string>()],
                        ForkedFrom = node.Str("forkedFrom"),
                        Worktree = node.Obj("worktree") is { } worktree && worktree.Str("path") is { Length: > 0 } path && worktree.Str("branch") is { Length: > 0 } branch
                            ? new WorktreeInfo(path, branch, worktree.Str("repository") ?? "", cwd, false)
                            : null,
                    });
                }
            }

            return sessions;
        }
        catch (System.Text.Json.JsonException ex)
        {
            if (!repair)
            {
                return [];
            }

            // Keep the damaged file for a look, and start a new list.
            Log.Warn($"The list of sessions in {_path} is damaged, so it was renamed to {Path.GetFileName(_path)}.bad: {ex.Message}");
            try
            {
                File.Move(_path, _path + ".bad", overwrite: true);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            return [];
        }
    }

    // On Windows, another server that swaps the file in at this moment makes the read fail for an instant.
    private static string ReadWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(20);
            }
        }
    }

    private void Write(List<StoredSession> sessions)
    {
        if (_path is null)
        {
            _memory.Clear();
            _memory.AddRange(sessions);
            return;
        }

        var list = new JsonArray();
        foreach (StoredSession session in sessions)
        {
            var node = new JsonObject
            {
                ["id"] = session.Id,
                ["cwd"] = session.WorkingDirectory,
                ["permission"] = Settings.PermissionName(session.Permission),
            };
            if (session.Model is not null)
            {
                node["model"] = session.Model;
            }

            if (session.Thinking is not null)
            {
                node["thinking"] = session.Thinking;
            }

            if (session.Title is not null)
            {
                node["title"] = session.Title;
            }

            if (session.LastUsed is { } used)
            {
                node["lastUsed"] = used.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            }

            if (session.Tasks > 0)
            {
                node["tasks"] = session.Tasks;
            }

            if (session.AdditionalDirectories.Count > 0)
            {
                var directories = new JsonArray();
                foreach (string directory in session.AdditionalDirectories)
                {
                    directories.Add((JsonNode)directory);
                }

                node["directories"] = directories;
            }

            if (session.ForkedFrom is not null)
            {
                node["forkedFrom"] = session.ForkedFrom;
            }

            if (session.Worktree is { } worktree)
            {
                node["worktree"] = new JsonObject { ["path"] = worktree.Path, ["branch"] = worktree.Branch, ["repository"] = worktree.Repository };
            }

            list.Add((JsonNode)node);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            // Write a whole new file and swap it in, so that a crash never leaves half a list.
            string temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, new JsonObject { ["sessions"] = list }.ToJsonString() + Environment.NewLine);
                if (!OperatingSystem.IsWindows())
                {
                    // The list names the user's project folders, so keep it to the user.
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not save the list of sessions in {_path}: {ex.Message}");
        }
    }
}
