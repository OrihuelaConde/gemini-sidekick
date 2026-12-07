using System.Text.Json.Nodes;
using GeminiSidekick.JsonRpc;

namespace GeminiSidekick.Mcp;

/// <summary>Defines the MCP prompts: ready-made requests that the user picks from the client's menu.</summary>
/// <remarks>
/// Clients without skills, such as Claude Desktop, show them as templates. Each one tells Claude how to
/// brief Gemini for a common job, so that the user only fills in the subject.
/// </remarks>
public static class PromptCatalog
{
    private sealed record Prompt(string Name, string Title, string Description, string Argument, string ArgumentDescription, bool Required, string Template);

    private static readonly Prompt[] Prompts =
    [
        new("second-opinion", "Second opinion from Gemini", "Asks Gemini to challenge a plan or a design before you act on it, and to return only its objections.",
            "plan", "The plan, design, or decision to challenge. Leave it empty to use the plan of this conversation.", false,
            "Get a second opinion from Gemini with the gemini_delegate tool, on {0} Use permission \"read-only\" and set cwd to the project folder. " +
            "Gemini doesn't see this conversation, so write a task that contains the whole plan, the goal behind it, the constraints, and the paths of the files it touches. " +
            "Ask Gemini to act as a skeptical reviewer: to look for wrong assumptions, missed cases, risks, and simpler alternatives, to check its claims against the code, " +
            "and to report only objections, ordered by severity, each with its evidence and a suggested change. Ask it to say so plainly if it finds none. " +
            "Run it in the background if the client allows it. When the answer arrives, check each objection yourself, tell me which ones hold, and propose how the plan should change. Don't change any file."),
        new("review", "Code review by Gemini", "Asks Gemini for an independent, read-only review of code changes.",
            "target", "What to review: a branch, a commit range, or files. Leave it empty to review the uncommitted changes.", false,
            "Ask Gemini for an independent code review with the gemini_delegate tool, of {0} Use permission \"read-only\" and set cwd to the repository root. " +
            "In the task, give the exact git command that shows the changes, the list of changed files, and the intent of the change in a sentence or two. " +
            "Ask for correctness bugs, edge cases, security, concurrency, error handling, and missing tests, without style remarks, as findings ordered by severity, " +
            "each with file, line, a concrete failure scenario, and a suggested fix. Run it in the background if the client allows it. " +
            "When the review arrives, verify each finding against the code, drop the ones that don't hold, and present the confirmed ones. Don't apply fixes unless I ask."),
        new("delegate", "Delegate a task to Gemini", "Hands a self-contained task to Gemini and reports the result.",
            "task", "What Gemini should do.", true,
            "Delegate this task to Gemini with the gemini_delegate tool: {0}\n\n" +
            "Gemini doesn't see this conversation, so write a complete brief: the goal, the relevant paths, the constraints, and what to report back. " +
            "Start with permission \"read-only\", and ask me before you use accept-edits or full-access. Run it in the background if the client allows it. " +
            "When the result arrives, review it before you rely on it, and tell me what Gemini found or did."),
    ];

    /// <summary>Builds the <c>prompts</c> array for the <c>prompts/list</c> response.</summary>
    /// <returns>The prompt definitions.</returns>
    public static JsonArray List()
    {
        var list = new JsonArray();
        foreach (Prompt prompt in Prompts)
        {
            list.Add((JsonNode)new JsonObject
            {
                ["name"] = prompt.Name,
                ["title"] = prompt.Title,
                ["description"] = prompt.Description,
                ["arguments"] = new JsonArray(new JsonObject { ["name"] = prompt.Argument, ["description"] = prompt.ArgumentDescription, ["required"] = prompt.Required }),
            });
        }

        return list;
    }

    /// <summary>Builds the answer to <c>prompts/get</c>.</summary>
    /// <param name="parameters">The request parameters, with the name of the prompt and its arguments.</param>
    /// <returns>The messages of the prompt.</returns>
    /// <exception cref="JsonRpcException">No prompt has the name, or a required argument is missing.</exception>
    public static JsonObject Get(JsonNode? parameters)
    {
        string? name = parameters.Str("name");
        Prompt prompt = Prompts.FirstOrDefault(candidate => candidate.Name == name)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, $"Unknown prompt: {name}");
        string? value = parameters.Obj("arguments").Str(prompt.Argument)?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            if (prompt.Required)
            {
                throw new JsonRpcException(JsonRpcException.InvalidParams, $"The '{prompt.Argument}' argument is required.");
            }

            value = prompt.Name == "review" ? "the uncommitted changes of this repository." : "the plan that we have in this conversation.";
        }
        else if (prompt.Name == "second-opinion")
        {
            value = "this plan:\n\n" + value + "\n\n";
        }
        else if (prompt.Name == "review")
        {
            value = "this target: " + value + "\n\n";
        }

        return new JsonObject
        {
            ["description"] = prompt.Description,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, prompt.Template, value) },
            }),
        };
    }
}
