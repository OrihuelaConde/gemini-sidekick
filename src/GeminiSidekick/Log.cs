namespace GeminiSidekick;

/// <summary>Writes diagnostic lines to standard error and, optionally, to a log file.</summary>
/// <remarks>
/// Standard output is reserved for the MCP transport, so nothing in the process writes diagnostics there.
/// </remarks>
public static class Log
{
    private static readonly Lock Gate = new();
    private static StreamWriter? _file;
    private static int _level = 1;

    /// <summary>Configures the verbosity and the optional log file.</summary>
    /// <param name="level">The verbosity: <c>warn</c>, <c>info</c>, <c>debug</c>, or <c>trace</c>.</param>
    /// <param name="filePath">The path of the file that receives a copy of every line, or <see langword="null"/> to disable it.</param>
    public static void Configure(string? level, string? filePath)
    {
        _level = level?.Trim().ToLowerInvariant() switch
        {
            "warn" or "warning" or "error" => 0,
            "debug" => 2,
            "trace" => 3,
            _ => 1,
        };

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _file = new StreamWriter(new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Warn($"Could not open the log file '{filePath}': {ex.Message}");
        }
    }

    public static void Warn(string message) => Write(0, "WARN", message);

    public static void Info(string message) => Write(1, "INFO", message);

    public static void Debug(string message) => Write(2, "DEBUG", message);

    public static void Trace(string message) => Write(3, "TRACE", message);

    private static void Write(int level, string label, string message)
    {
        if (level > _level)
        {
            return;
        }

        string line = $"[gemini-sidekick {DateTime.Now:HH:mm:ss.fff} {label}] {Secrets.Redact(message)}";
        lock (Gate)
        {
            try
            {
                Console.Error.WriteLine(line);
                _file?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }
}
