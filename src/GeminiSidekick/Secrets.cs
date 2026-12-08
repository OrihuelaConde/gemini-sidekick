namespace GeminiSidekick;

/// <summary>Removes secrets, such as an API key, from any text that leaves the server.</summary>
/// <remarks>
/// The agent can repeat a key in an error, in its output, or on standard error. The server therefore
/// redacts every text that it logs or returns, not only the messages that it writes itself.
/// </remarks>
public static class Secrets
{
    private const string Mask = "[API key]";
    private static readonly Lock Gate = new();
    private static string[] _values = [];

    /// <summary>Registers a secret. Values shorter than 8 characters are ignored, because they would mask ordinary text.</summary>
    /// <param name="value">The secret, or <see langword="null"/>.</param>
    public static void Register(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length < 8)
        {
            return;
        }

        lock (Gate)
        {
            if (!_values.Contains(value.Trim()))
            {
                _values = [.. _values, value.Trim()];
            }
        }
    }

    /// <summary>Replaces every registered secret in a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text without secrets.</returns>
    public static string Redact(string text)
    {
        foreach (string value in _values)
        {
            text = text.Replace(value, Mask, StringComparison.Ordinal);
        }

        return text;
    }
}
