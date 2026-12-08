using System.Text;
using System.Text.Json.Nodes;

namespace GeminiSidekick.Tasks;

/// <summary>Turns the files that a caller attaches to a task into ACP content blocks.</summary>
/// <remarks>
/// The caller gives paths, and the server reads the files. That keeps their content out of the caller's
/// context. An attachment goes to the agent's provider like anything that the agent reads, so below
/// full-access it must be inside the directories that the task can read.
/// </remarks>
public static class Attachments
{
    public const int MaxImages = 5;
    public const int MaxFiles = 10;
    public const long MaxImageBytes = 4 * 1024 * 1024;
    public const long MaxFileBytes = 256 * 1024;

    /// <summary>Reads the attachments of a task.</summary>
    /// <param name="request">The task, with the paths of its images and files.</param>
    /// <param name="workingDirectory">The working directory of the session, which relative paths start from.</param>
    /// <param name="additionalDirectories">The other directories that the session can read.</param>
    /// <param name="permission">The permission level of the task.</param>
    /// <param name="images">Whether the agent takes images.</param>
    /// <param name="embedded">Whether the agent takes the content of files as resources.</param>
    /// <param name="descriptions">Receives one line per attachment, for the report of the task.</param>
    /// <returns>The content blocks to send after the text of the prompt.</returns>
    /// <exception cref="TaskRequestException">An attachment is missing, too large, of the wrong kind, or out of reach.</exception>
    public static List<JsonObject> Build(TaskRequest request, string workingDirectory, IReadOnlyList<string> additionalDirectories, PermissionLevel permission, bool images, bool embedded, List<string> descriptions)
    {
        List<JsonObject> blocks = [];
        if (request.Images.Count > MaxImages)
        {
            throw new TaskRequestException($"A task takes at most {MaxImages} images, and this one has {request.Images.Count}.");
        }

        if (request.Files.Count > MaxFiles)
        {
            throw new TaskRequestException($"A task takes at most {MaxFiles} files, and this one has {request.Files.Count}. Gemini can read more files itself: name them in the task.");
        }

        if (request.Images.Count > 0 && !images)
        {
            throw new TaskRequestException("The agent doesn't take images in a prompt. Describe the image in the task, or omit images.");
        }

        foreach (string given in request.Images)
        {
            string path = Resolve(given, "image", workingDirectory, additionalDirectories, permission);
            string? mimeType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                _ => null,
            };
            if (mimeType is null)
            {
                throw new TaskRequestException($"The image '{given}' isn't a PNG, JPEG, WebP, or GIF file.");
            }

            byte[] bytes = Read(path, given, MaxImageBytes, "image");
            blocks.Add(new JsonObject { ["type"] = "image", ["mimeType"] = mimeType, ["data"] = Convert.ToBase64String(bytes) });
            descriptions.Add($"{path} (image, {Size(bytes.Length)})");
        }

        foreach (string given in request.Files)
        {
            string path = Resolve(given, "file", workingDirectory, additionalDirectories, permission);
            byte[] bytes = Read(path, given, MaxFileBytes, "file");
            string text;
            try
            {
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new TaskRequestException($"The file '{given}' isn't UTF-8 text. Attach text files, and pass pictures in images.");
            }

            if (text.Contains('\0'))
            {
                throw new TaskRequestException($"The file '{given}' isn't a text file.");
            }

            if (embedded)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "resource",
                    ["resource"] = new JsonObject { ["uri"] = new Uri(path).AbsoluteUri, ["mimeType"] = "text/plain", ["text"] = text },
                });
            }
            else
            {
                // An agent without resources gets the file as text, between markers that say where it ends.
                blocks.Add(new JsonObject { ["type"] = "text", ["text"] = $"\n\n--- Attached file: {path} ---\n{text}\n--- End of {Path.GetFileName(path)} ---" });
            }

            descriptions.Add($"{path} (file, {Size(bytes.Length)})");
        }

        return blocks;
    }

    private static string Size(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";

    private static byte[] Read(string path, string given, long limit, string kind)
    {
        try
        {
            // A pipe or a device has no length, and reading one could wait forever.
            long length = new FileInfo(path).Length;
            if (length == 0)
            {
                throw new TaskRequestException($"The {kind} '{given}' is empty, or isn't a regular file.");
            }

            // Read one byte beyond the limit at most, in case the file grows after the check.
            byte[] buffer = new byte[(int)Math.Min(length, limit) + 1];
            int read;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }

            if (length > limit || read > limit)
            {
                throw new TaskRequestException($"The {kind} '{given}' has {Size(Math.Max(length, read))}, and the limit is {Size(limit)}."
                    + (kind == "file" ? " Name the path in the task instead, so that Gemini reads the parts it needs." : ""));
            }

            return buffer[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TaskRequestException($"Could not read the {kind} '{given}': {ex.Message}");
        }
    }

    private static TaskRequestException Outside(string kind, string path) => new(
        $"The {kind} '{path}' is outside the working directory, and what the task attaches goes to Google like what Gemini reads. "
        + "Set cwd to its folder, add the folder to additionalDirectories, or use full-access if the user agrees.");

    private static string Resolve(string given, string kind, string workingDirectory, IReadOnlyList<string> additionalDirectories, PermissionLevel permission)
    {
        string path;
        try
        {
            path = Path.GetFullPath(given.Trim(), workingDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TaskRequestException($"The {kind} path '{given}' isn't valid.");
        }

        if (!File.Exists(path))
        {
            throw new TaskRequestException($"The {kind} '{path}' doesn't exist.");
        }

        if (permission != PermissionLevel.FullAccess)
        {
            // A link in any part of the path can point anywhere, so the place that the path leads to counts
            // too. A link that can't be read counts as outside.
            string target;
            string[] roots;
            try
            {
                target = PermissionPolicy.RealPath(path);
                roots = [.. additionalDirectories.Prepend(workingDirectory).Select(PermissionPolicy.RealPath)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TaskRequestException($"Could not check where the {kind} '{given}' is: {ex.Message}");
            }

            if (!PermissionPolicy.IsInside(path, workingDirectory) && !additionalDirectories.Any(directory => PermissionPolicy.IsInside(path, directory)))
            {
                throw Outside(kind, path);
            }

            if (!roots.Any(root => PermissionPolicy.IsInside(target, root)))
            {
                throw Outside(kind, target);
            }
        }

        return path;
    }
}
