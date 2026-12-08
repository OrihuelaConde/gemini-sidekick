using System.Text;

namespace GeminiSidekick.Tasks;

/// <summary>Writes the difference between two texts in the unified format.</summary>
public static class TextDiff
{
    private const int Context = 3;

    // Beyond this many cells, the comparison table would take too much memory, and the diff lists both texts.
    private const long MaxCells = 4_000_000;

    /// <summary>Writes a unified diff of a file.</summary>
    /// <param name="path">The path of the file, for the header.</param>
    /// <param name="oldText">The text before the change, or <see langword="null"/> for a new file.</param>
    /// <param name="newText">The text after the change.</param>
    /// <returns>The diff, which is empty if the texts are equal.</returns>
    public static string Unified(string path, string? oldText, string newText)
    {
        string[] before = oldText is null ? [] : Lines(oldText);
        string[] after = Lines(newText);
        var text = new StringBuilder();
        text.Append("--- ").AppendLine(oldText is null ? "/dev/null" : path).Append("+++ ").AppendLine(path);

        List<(char Mark, string Line)> script = Compare(before, after);
        if (script.All(entry => entry.Mark == ' '))
        {
            return "";
        }

        int index = 0, oldLine = 1, newLine = 1;
        while (index < script.Count)
        {
            // Skip to the next change, and start the hunk a few lines before it.
            int change = script.FindIndex(index, entry => entry.Mark != ' ');
            if (change < 0)
            {
                break;
            }

            int start = Math.Max(index, change - Context);
            for (int i = index; i < start; i++)
            {
                oldLine++;
                newLine++;
            }

            // The hunk ends where more than twice the context separates two changes.
            int end = change, last = change;
            while (end < script.Count)
            {
                if (script[end].Mark != ' ')
                {
                    last = end;
                }
                else if (end - last > Context * 2)
                {
                    break;
                }

                end++;
            }

            end = Math.Min(script.Count, last + Context + 1);
            int oldCount = 0, newCount = 0;
            for (int i = start; i < end; i++)
            {
                oldCount += script[i].Mark != '+' ? 1 : 0;
                newCount += script[i].Mark != '-' ? 1 : 0;
            }

            text.AppendLine($"@@ -{(oldCount == 0 ? oldLine - 1 : oldLine)},{oldCount} +{(newCount == 0 ? newLine - 1 : newLine)},{newCount} @@");
            for (int i = start; i < end; i++)
            {
                text.Append(script[i].Mark).AppendLine(script[i].Line);
            }

            oldLine += oldCount;
            newLine += newCount;
            index = end;
        }

        return text.ToString();
    }

    private static string[] Lines(string text)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    private static List<(char Mark, string Line)> Compare(string[] before, string[] after)
    {
        // The lines that both texts start and end with need no comparison.
        int prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < before.Length - prefix && suffix < after.Length - prefix && before[^(suffix + 1)] == after[^(suffix + 1)])
        {
            suffix++;
        }

        List<(char, string)> script = [.. before.Take(prefix).Select(line => (' ', line))];
        int n = before.Length - prefix - suffix, m = after.Length - prefix - suffix;
        if ((long)(n + 1) * (m + 1) > MaxCells)
        {
            script.AddRange(before.Skip(prefix).Take(n).Select(line => ('-', line)));
            script.AddRange(after.Skip(prefix).Take(m).Select(line => ('+', line)));
        }
        else
        {
            // The length of the longest common subsequence of each pair of suffixes.
            int[,] table = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    table[i, j] = before[prefix + i] == after[prefix + j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
                }
            }

            int a = 0, b = 0;
            while (a < n || b < m)
            {
                if (a < n && b < m && before[prefix + a] == after[prefix + b])
                {
                    script.Add((' ', before[prefix + a]));
                    a++;
                    b++;
                }
                else if (a < n && (b == m || table[a + 1, b] >= table[a, b + 1]))
                {
                    script.Add(('-', before[prefix + a++]));
                }
                else
                {
                    script.Add(('+', after[prefix + b++]));
                }
            }
        }

        script.AddRange(before.Skip(before.Length - suffix).Select(line => (' ', line)));
        return script;
    }
}
