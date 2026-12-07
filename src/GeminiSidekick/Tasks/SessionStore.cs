using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Describes a session that the server started, as the server keeps it across restarts.</summary>
/// <param name="Id">The session identifier that the agent assigned.</param>
/// <param name="WorkingDirectory">The working directory of the session.</param>
/// <param name="Permission">The permission level of the last task in the session.</param>
/// <param name="Model">The model selected for the session, if the server selected one.</param>
/// <param name="Thinking">The thinking level selected for the session, if the server selected one.</param>
public sealed record StoredSession(string Id, string WorkingDirectory, PermissionLevel Permission, string? Model, string? Thinking);

/// <summary>Keeps the list of the sessions that the server started, so that a follow-up can resume one after a restart.</summary>
/// <remarks>
/// <para>
/// The list holds only sessions that this server created. The agent can list every conversation of the user,
/// including ones from other tools, and a follow-up must never reach those.
/// </para>
/// <para>All members are safe to call from multiple threads, and a damaged file reads as an empty list.</para>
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
            return Read().FirstOrDefault(session => session.Id == id);
        }
    }

    /// <summary>Records a session, or updates it, as the most recent one.</summary>
    /// <param name="session">The session.</param>
    public void Save(StoredSession session)
    {
        lock (_gate)
        {
            List<StoredSession> sessions = Read();
            sessions.RemoveAll(existing => existing.Id == session.Id);
            sessions.Insert(0, session);
            if (sessions.Count > Limit)
            {
                sessions.RemoveRange(Limit, sessions.Count - Limit);
            }

            Write(sessions);
        }
    }

    private List<StoredSession> Read()
    {
        if (_path is null)
        {
            return [.. _memory];
        }

        try
        {
            if (!File.Exists(_path) || JsonNode.Parse(File.ReadAllText(_path)) is not JsonObject root)
            {
                return [];
            }

            List<StoredSession> sessions = [];
            foreach (JsonNode? node in root.Arr("sessions") ?? [])
            {
                if (node.Str("id") is { Length: > 0 } id && node.Str("cwd") is { Length: > 0 } cwd)
                {
                    Settings.TryParsePermission(node.Str("permission"), out PermissionLevel permission);
                    sessions.Add(new StoredSession(id, cwd, permission, node.Str("model"), node.Str("thinking")));
                }
            }

            return sessions;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Warn($"Could not read the list of sessions in {_path}: {ex.Message}");
            return [];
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

            list.Add((JsonNode)node);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            // Write a whole new file and swap it in, so that a crash never leaves half a list.
            string temporary = _path + ".tmp";
            File.WriteAllText(temporary, new JsonObject { ["sessions"] = list }.ToJsonString() + Environment.NewLine);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not save the list of sessions in {_path}: {ex.Message}");
        }
    }
}
