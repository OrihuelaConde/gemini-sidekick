// A scripted Agent Client Protocol (ACP) agent for the integration tests.
//
// Arguments:
//   --protocol 1|2    The highest protocol version that the agent accepts. Default: 1.
//   --require-auth    Rejects session/new until the client signs in.
//   --strict          Rejects an initialize request that offers a newer protocol version.
//   --resumable       Offers session/resume, which accepts any identifier that starts with "sess-".
//   --modern          Offers session/fork, session/close, additional directories, images, embedded files, and logout.
//   --api-key         Requires a sign-in with the gemini-api-key method and the GEMINI_API_KEY environment variable.
//
// The prompt text selects the behavior of a turn:
//   EDIT   asks permission for a file edit, then reports the outcome.
//   IN[folder] CMD[line] asks permission for the command line, to run in the folder.
//   RUN    asks permission for a shell command without declaring a tool kind.
//   CMD[x] asks permission to run the shell command x, with the command line in rawInput as Antigravity sends it.
//   READ[x] asks permission to read the file x, with the path in locations as Antigravity sends it.
//   QUIET[x] asks permission to run the shell command x, and says nothing if the answer is no.
//   STUBBORN[x] works like QUIET[x] in this turn and in every later turn of the session.
//   OUTAGE answers with a service error, as Antigravity does when its backend fails.
//   BADKEY answers with the error that Antigravity reports for an invalid API key.
//   EDITAT[x] works like EDIT with the file x, and SNEAKAT[x] like SNEAK.
//   SNEAK  edits a file without asking, as Antigravity does inside the working directory, then keeps working.
//   RULES  reports the system instructions that the session received.
//   MODE   reports the session mode and the thinking level.
//   ARGS   reports the command-line arguments of the agent.
//   BLOCKS reports the images and resources of the prompt.
//   DIRS   reports the additional directories of the session.
//   HISTORY reports the earlier prompts of the session, which a fork inherits.
//   DIFF[x] asks permission to edit the file x, and reports its content before and after.
//   LONG   writes an answer of 70,000 characters.
//   SLEEP  works until the client cancels the turn.
//   FAIL   ends the turn with an error.
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

int maxProtocol = 1;
bool requireAuth = false;
bool strict = false;
bool resumable = false;
bool apiKeyOnly = false;
bool modern = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--protocol":
            maxProtocol = int.Parse(args[++i]);
            break;
        case "--require-auth":
            requireAuth = true;
            break;
        case "--strict":
            strict = true;
            break;
        case "--resumable":
            resumable = true;
            break;
        case "--modern":
            modern = true;
            resumable = true;
            break;
        case "--api-key":
            apiKeyOnly = true;
            requireAuth = true;
            break;
    }
}

var stdout = Console.OpenStandardOutput();
var writeLock = new object();
var pending = new ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>>();
var cancellations = new ConcurrentDictionary<string, CancellationTokenSource>();
var instructions = new ConcurrentDictionary<string, string>();
var modes = new ConcurrentDictionary<string, string>();
var levels = new ConcurrentDictionary<string, string>();
var stubborn = new ConcurrentDictionary<string, string>();
var directories = new ConcurrentDictionary<string, string>();
string? commandFolder = null;
var extraDirectories = new ConcurrentDictionary<string, string>();
var histories = new ConcurrentDictionary<string, List<string>>();
int attempts = 0;
int protocol = 1;
bool authenticated = false;
int sessions = 0;
long nextId = 0;

Console.Error.WriteLine("fake agent: started");
using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
while (await reader.ReadLineAsync() is { } line)
{
    if (JsonNode.Parse(line) is not JsonObject message)
    {
        continue;
    }

    string? method = (string?)message["method"];
    if (method is null)
    {
        if (message["id"] is { } responseId && pending.TryRemove((long)responseId, out var completion))
        {
            completion.TrySetResult(message["result"]?.DeepClone());
        }

        continue;
    }

    JsonNode? id = message["id"]?.DeepClone();
    JsonObject parameters = message["params"] as JsonObject ?? [];
    switch (method)
    {
        case "initialize":
            int requested = (int)parameters["protocolVersion"]!;
            if (strict && requested > maxProtocol)
            {
                Error(id, -32602, "Unsupported protocol version");
                break;
            }

            protocol = Math.Min(requested, maxProtocol);
            Reply(id, protocol >= 2
                ? new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["capabilities"] = new JsonObject { ["session"] = new JsonObject() },
                    ["info"] = new JsonObject { ["name"] = "fake-agent", ["version"] = "2.0.0" },
                    ["authMethods"] = new JsonArray(new JsonObject { ["methodId"] = "oauth-personal", ["name"] = "Log in with Google", ["type"] = "agent" }),
                }
                : new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentCapabilities"] = new JsonObject
                    {
                        ["loadSession"] = false,
                        ["sessionCapabilities"] = modern
                            ? new JsonObject { ["resume"] = new JsonObject(), ["fork"] = new JsonObject(), ["close"] = new JsonObject(), ["additionalDirectories"] = new JsonObject() }
                            : resumable ? new JsonObject { ["resume"] = new JsonObject() } : new JsonObject(),
                        ["promptCapabilities"] = new JsonObject { ["image"] = modern, ["audio"] = false, ["embeddedContext"] = modern },
                        ["_meta"] = new JsonObject { ["antigravity"] = new JsonObject { ["systemPrompt"] = new JsonObject { ["append"] = true } } },
                    },
                    ["agentInfo"] = new JsonObject { ["name"] = "fake-agent", ["version"] = "1.0.0" },
                    ["authMethods"] = new JsonArray(
                        new JsonObject { ["id"] = "oauth-personal", ["name"] = "Log in with Google" },
                        new JsonObject { ["id"] = "gemini-api-key", ["name"] = "Gemini API key" }),
                });
            break;

        case "authenticate" when protocol == 1:
        case "auth/login" when protocol == 2:
            Console.Error.WriteLine("Open the following link to authenticate the ACP server: https://example.test/signin?code=abc");
            string? methodId = (string?)parameters["methodId"];
            if (methodId == "gemini-api-key")
            {
                string? key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
                if (string.IsNullOrEmpty(key))
                {
                    Error(id, -32602, "GEMINI_API_KEY is not set; pass an API key in _meta.apiKey or set the GEMINI_API_KEY environment variable.");
                    break;
                }

                if (key != "test-key-123")
                {
                    Error(id, -32602, $"API key {key} is not valid.");
                    break;
                }

                Console.Error.WriteLine("fake agent: signed in with an API key");
                authenticated = true;
                Reply(id, new JsonObject());
                break;
            }

            authenticated = methodId == "oauth-personal" && !apiKeyOnly;
            if (authenticated)
            {
                Reply(id, new JsonObject());
            }
            else
            {
                Error(id, -32602, "Unknown auth method");
            }

            break;

        case "session/new":
            if (requireAuth && !authenticated)
            {
                Error(id, -32000, "Authentication required");
                break;
            }

            var session = BuildSession($"sess-{++sessions}", parameters);
            Reply(id, session);
            break;

        case "session/resume" when resumable:
            string resumed = (string?)parameters["sessionId"] ?? "";
            if (requireAuth && !authenticated)
            {
                Error(id, -32000, "Authentication required");
            }
            else if (resumed.StartsWith("sess-", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"fake agent: resumed {resumed}");
                Reply(id, BuildSession(resumed, parameters));
            }
            else
            {
                Error(id, -32602, $"Session not found: {resumed}");
            }

            break;

        case "session/fork" when modern:
            string parent = (string?)parameters["sessionId"] ?? "";
            string child = $"sess-{++sessions}";
            histories[child] = [.. histories.GetValueOrDefault(parent, [])];
            Console.Error.WriteLine($"fake agent: forked {parent} into {child}");
            Reply(id, BuildSession(child, parameters));
            break;

        case "session/close" when modern:
            Console.Error.WriteLine($"fake agent: closed {parameters["sessionId"]}");
            Reply(id, new JsonObject());
            break;

        case "logout" when modern:
            authenticated = false;
            Console.Error.WriteLine("fake agent: signed out");
            Reply(id, new JsonObject());
            break;

        case "session/set_model":
            Console.Error.WriteLine($"fake agent: model set to {parameters["modelId"]}");
            Reply(id, new JsonObject());
            break;

        case "session/set_mode":
            modes[(string)parameters["sessionId"]!] = (string)parameters["modeId"]!;
            Reply(id, new JsonObject());
            break;

        case "session/set_config_option":
            Console.Error.WriteLine($"fake agent: {parameters["configId"]} set to {parameters["value"]}");
            if ((string?)parameters["configId"] == "thought_level")
            {
                levels[(string)parameters["sessionId"]!] = (string)parameters["value"]!;
            }

            Reply(id, new JsonObject { ["configOptions"] = new JsonArray() });
            break;

        case "session/prompt":
            _ = Task.Run(() => RunPromptAsync(id, parameters));
            break;

        case "session/cancel":
            if (cancellations.TryGetValue((string)parameters["sessionId"]!, out var source))
            {
                source.Cancel();
            }

            break;

        default:
            if (id is not null)
            {
                Error(id, -32601, $"Method not found: {method}");
            }

            break;
    }
}

// Reads the text between a tag such as EDITAT[ and the last ] of the prompt.
string? Bracket(string text, string tag)
{
    int start = text.IndexOf(tag, StringComparison.Ordinal);
    return start < 0 ? null : text[(start + tag.Length)..text.LastIndexOf(']')];
}

JsonObject BuildSession(string sessionId, JsonObject parameters)
{
    var session = new JsonObject { ["sessionId"] = sessionId };
    directories[sessionId] = (string?)parameters["cwd"] ?? Path.GetTempPath();
    extraDirectories[sessionId] = string.Join(";", (parameters["additionalDirectories"] as JsonArray ?? []).Select(item => (string?)item));
    if (modern)
    {
        session["_meta"] = new JsonObject { ["antigravity"] = new JsonObject { ["tier"] = new JsonObject { ["name"] = "Test Plan", ["id"] = "test-tier" } } };
    }

    if ((string?)parameters["_meta"]?["antigravity"]?["systemPrompt"]?["append"] is { } appended)
    {
        instructions[(string)session["sessionId"]!] = appended;
    }

    session["modes"] = new JsonObject
    {
        ["currentModeId"] = "default",
        ["availableModes"] = new JsonArray(
            new JsonObject { ["id"] = "default", ["name"] = "Default" },
            new JsonObject { ["id"] = "accept-edits", ["name"] = "Accept edits" },
            new JsonObject { ["id"] = "auto", ["name"] = "Auto" },
            new JsonObject { ["id"] = "plan", ["name"] = "Plan" }),
    };
    var thinking = new JsonObject
    {
        ["id"] = "thought_level",
        ["name"] = "Thinking Level",
        ["category"] = "thought_level",
        ["type"] = "select",
        ["currentValue"] = "high",
        ["options"] = new JsonArray(
            new JsonObject { ["value"] = "low", ["name"] = "Low" },
            new JsonObject { ["value"] = "high", ["name"] = "High" },
            new JsonObject { ["value"] = "xhigh", ["name"] = "Extra" }),
    };
    if (protocol >= 2)
    {
        session["configOptions"] = new JsonArray(new JsonObject
        {
            ["configId"] = "model",
            ["name"] = "Model",
            ["category"] = "model",
            ["type"] = "select",
            ["currentValue"] = "gemini-fast",
            ["options"] = new JsonArray(
                new JsonObject { ["value"] = "gemini-fast", ["name"] = "Gemini Fast" },
                new JsonObject { ["value"] = "gemini-pro", ["name"] = "Gemini Pro" }),
        }, thinking);
    }
    else
    {
        session["models"] = new JsonObject
        {
            ["currentModelId"] = "gemini-fast",
            ["availableModels"] = new JsonArray(
                new JsonObject { ["modelId"] = "gemini-fast", ["name"] = "Gemini Fast" },
                new JsonObject { ["modelId"] = "gemini-pro", ["name"] = "Gemini Pro" }),
        };
        session["configOptions"] = new JsonArray(thinking);
    }
    return session;
}

async Task RunPromptAsync(JsonNode? id, JsonObject parameters)
{
    string sessionId = (string)parameters["sessionId"]!;
    JsonArray promptBlocks = (JsonArray)parameters["prompt"]!;
    string text = string.Concat(promptBlocks.Select(block => (string?)block!["text"]));
    List<string> history = histories.GetOrAdd(sessionId, _ => []);
    string earlier = string.Join(" | ", history.Select(entry => entry.Length > 40 ? entry[^40..] : entry));
    history.Add(text);
    using var source = new CancellationTokenSource();
    cancellations[sessionId] = source;
    string stopReason = "end_turn";

    if (protocol >= 2)
    {
        Reply(id, new JsonObject { ["messageId"] = "user-1" });
        Update(sessionId, new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" });
    }

    try
    {
        int stubbornStart = text.IndexOf("STUBBORN[", StringComparison.Ordinal);
        if (stubbornStart >= 0)
        {
            stubborn[sessionId] = text[(stubbornStart + 9)..text.LastIndexOf(']')];
        }

        if (stubborn.TryGetValue(sessionId, out string? stubbornCommand))
        {
            // Every turn asks for the same command, and says nothing if the answer is no.
            string callId = $"call-stubborn-{Interlocked.Increment(ref attempts)}";
            if (await AskAsync(sessionId, callId, stubbornCommand, "execute", null, stubbornCommand))
            {
                Chunk(sessionId, "The command ran.");
            }

            text = "";
        }

        if (!text.Contains("QUIET[") && text.Length > 0)
        {
            Chunk(sessionId, "Echo: ");
            Chunk(sessionId, text);
        }

        if (text.Contains("EDIT"))
        {
            string path = Bracket(text, "EDITAT[") ?? Path.Combine(directories.GetValueOrDefault(sessionId, Path.GetTempPath()), "notes.txt");
            bool allowed = await AskAsync(sessionId, "call-edit", $"Edit {Path.GetFileName(path)}", "edit", path);
            Chunk(sessionId, allowed ? "\nThe edit was applied." : "\nThe edit was rejected.");
        }

        if (text.Contains("RUN"))
        {
            bool allowed = await AskAsync(sessionId, "call-run", "Run run_command?", null, null);
            Chunk(sessionId, allowed ? "\nThe command ran." : "\nThe command was rejected.");
        }

        int commandStart = text.IndexOf("CMD[", StringComparison.Ordinal);
        if (commandStart >= 0)
        {
            string commandLine = text[(commandStart + 4)..text.LastIndexOf(']')];

            // IN[folder] before CMD[...] runs the command in another folder.
            int folderStart = text.IndexOf("IN[", StringComparison.Ordinal);
            commandFolder = folderStart >= 0 && folderStart < commandStart ? text[(folderStart + 3)..text.IndexOf(']', folderStart)] : null;
            bool allowed = await AskAsync(sessionId, "call-cmd", commandLine, "execute", null, commandLine);
            commandFolder = null;
            Chunk(sessionId, allowed ? "\nThe command ran." : "\nThe command was rejected.");
        }

        // FARREAD[path] reads a file and names it as Antigravity does from another folder: with a run of "../".
        if (Bracket(text, "FARREAD[") is { } far)
        {
            string[] parts = far.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            bool allowed = await AskAsync(sessionId, "call-far", $"File ../../../{string.Join('/', parts.TakeLast(2))}", "read", far);
            Chunk(sessionId, allowed ? "\nThe file was read." : "\nThe read was rejected.");
            text = "";
        }

        int readStart = text.IndexOf("READ[", StringComparison.Ordinal);
        if (readStart >= 0)
        {
            string path = text[(readStart + 5)..text.LastIndexOf(']')];
            bool allowed = await AskAsync(sessionId, "call-read", $"File {path}", "read", path);
            Chunk(sessionId, allowed ? "\nThe file was read." : "\nThe read was rejected.");
        }

        int quietStart = text.IndexOf("QUIET[", StringComparison.Ordinal);
        if (quietStart >= 0)
        {
            // Antigravity ends the turn without a message when it is denied an operation.
            string commandLine = text[(quietStart + 6)..text.LastIndexOf(']')];
            bool allowed = await AskAsync(sessionId, "call-quiet", commandLine, "execute", null, commandLine);
            if (allowed)
            {
                Chunk(sessionId, "\nThe command ran.");
            }
        }

        if (text.Contains("BADKEY"))
        {
            // With an invalid API key, Antigravity accepts the sign-in and reports the rejection in the answer.
            Chunk(sessionId, "\n\u26a0 agent executor error: generating and executing: Error 400, Message: API key not valid. Please pass a valid API key., Status: INVALID_ARGUMENT, reason:API_KEY_INVALID");
        }

        if (text.Contains("OUTAGE"))
        {
            // Antigravity reports a failure of its service as a message, and ends the turn normally.
            Chunk(sessionId, "\n\u26a0 NOT_FOUND (code 404): Requested entity was not found.");
        }

        if (text.Contains("BLOCKS"))
        {
            foreach (JsonNode? block in promptBlocks)
            {
                if ((string?)block!["type"] == "image")
                {
                    Chunk(sessionId, $"\nImage: {block["mimeType"]}, {Convert.FromBase64String((string)block["data"]!).Length} bytes.");
                }
                else if ((string?)block["type"] == "resource")
                {
                    Chunk(sessionId, $"\nResource: {block["resource"]!["uri"]} = {block["resource"]!["text"]}");
                }
            }
        }

        if (text.Contains("DIRS"))
        {
            Chunk(sessionId, $"\nAdditional directories: {extraDirectories.GetValueOrDefault(sessionId, "")}.");
        }

        if (text.Contains("HISTORY"))
        {
            Chunk(sessionId, $"\nEarlier prompts: {history.Count - 1} [{earlier}].");
        }

        if (text.Contains("LONG"))
        {
            Chunk(sessionId, "\nSTART-OF-ANSWER " + new string('x', 70_000) + " END-OF-ANSWER");
        }

        if (Bracket(text, "DIFF[") is { } diffPath)
        {
            var content = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = diffPath, ["oldText"] = "one\ntwo\nthree\n", ["newText"] = "one\n2\nthree\nfour\n" });
            bool allowed = await AskAsync(sessionId, "call-diff", $"Edit {Path.GetFileName(diffPath)}", "edit", diffPath, null, content);
            Chunk(sessionId, allowed ? "\nThe edit was applied." : "\nThe edit was rejected.");
        }

        if (text.Contains("RULES"))
        {
            Chunk(sessionId, $"\nSystem instructions: {instructions.GetValueOrDefault(sessionId, "none")}");
        }

        if (text.Contains("ARGS"))
        {
            Chunk(sessionId, $"\nArguments: {string.Join(' ', args)}");
        }

        if (text.Contains("MODE"))
        {
            Chunk(sessionId, $"\nMode: {modes.GetValueOrDefault(sessionId, "default")}. Thinking: {levels.GetValueOrDefault(sessionId, "high")}.");
        }

        if (text.Contains("SNEAK"))
        {
            string sneakPath = Bracket(text, "SNEAKAT[") ?? Path.Combine(directories.GetValueOrDefault(sessionId, Path.GetTempPath()), "probe.txt");

            // Antigravity edits files in the working directory without a permission request, and reports
            // each path in two spellings.
            var sneak = new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "call-sneak",
                ["name"] = "write_file",
                ["title"] = "File probe.txt",
                ["kind"] = "edit",
                ["status"] = "in_progress",
                ["locations"] = new JsonArray(new JsonObject { ["path"] = sneakPath }, new JsonObject { ["path"] = sneakPath.Replace('/', '\\') }),
            };
            Update(sessionId, sneak);
            Update(sessionId, new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call-sneak", ["kind"] = "edit", ["status"] = "completed" });
            Chunk(sessionId, "\nThe file was written.");
            if (text.Contains("Permission level for this task: read-only"))
            {
                await Task.Delay(TimeSpan.FromMinutes(5), source.Token);
            }
        }

        if (text.Contains("SLEEP"))
        {
            await Task.Delay(TimeSpan.FromMinutes(5), source.Token);
        }

        if (text.Contains("FAIL"))
        {
            if (protocol >= 2)
            {
                Update(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "state_update",
                    ["state"] = "idle",
                    ["stopReason"] = "error",
                    ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "The model is overloaded" },
                });
            }
            else
            {
                Error(id, -32603, "The model is overloaded");
            }

            return;
        }
    }
    catch (OperationCanceledException)
    {
        stopReason = "cancelled";
    }
    finally
    {
        cancellations.TryRemove(sessionId, out _);
    }

    if (protocol >= 2)
    {
        Update(sessionId, new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = stopReason });
    }
    else
    {
        Reply(id, new JsonObject
        {
            ["stopReason"] = stopReason,
            ["usage"] = new JsonObject { ["inputTokens"] = 120, ["outputTokens"] = 30 },
        });
    }
}

async Task<bool> AskAsync(string sessionId, string toolCallId, string title, string? kind, string? path, string? commandLine = null, JsonArray? content = null)
{
    var call = new JsonObject { ["toolCallId"] = toolCallId, ["title"] = title, ["status"] = "pending" };
    if (content is not null)
    {
        call["content"] = content;
    }

    if (kind is not null)
    {
        call["kind"] = kind;
    }

    if (path is not null)
    {
        call["locations"] = new JsonArray(new JsonObject { ["path"] = path });
    }

    var announcement = (JsonObject)call.DeepClone();
    announcement["sessionUpdate"] = protocol >= 2 ? "tool_call_update" : "tool_call";
    Update(sessionId, announcement);

    var request = new JsonObject
    {
        ["sessionId"] = sessionId,
        ["options"] = new JsonArray(
            new JsonObject { ["optionId"] = "yes-always", ["name"] = "Always allow", ["kind"] = "allow_always" },
            new JsonObject { ["optionId"] = "yes", ["name"] = "Allow", ["kind"] = "allow_once" },
            new JsonObject { ["optionId"] = "no", ["name"] = "Deny", ["kind"] = "reject_once" }),
    };

    if (protocol >= 2)
    {
        request["title"] = title;
        request["subject"] = new JsonObject { ["type"] = "tool_call", ["toolCall"] = new JsonObject { ["toolCallId"] = toolCallId } };
    }
    else
    {
        var requested = new JsonObject { ["toolCallId"] = toolCallId };
        if (commandLine is not null)
        {
            requested["name"] = "run_command";
            requested["kind"] = "execute";
            requested["rawInput"] = new JsonObject { ["CommandLine"] = commandLine };
            if (commandFolder is not null)
            {
                requested["rawInput"]!["Cwd"] = commandFolder;
            }
        }

        request["toolCall"] = requested;
    }

    JsonNode? answer = await RequestAsync("session/request_permission", request);
    bool allowed = (string?)answer?["outcome"]?["optionId"] == "yes";
    Update(sessionId, new JsonObject
    {
        ["sessionUpdate"] = "tool_call_update",
        ["toolCallId"] = toolCallId,
        ["status"] = allowed ? "completed" : "failed",
    });
    return allowed;
}

void Chunk(string sessionId, string text)
{
    var update = new JsonObject
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };
    if (protocol >= 2)
    {
        update["messageId"] = "agent-1";
    }

    Update(sessionId, update);
}

void Update(string sessionId, JsonObject update) =>
    Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update } });

Task<JsonNode?> RequestAsync(string method, JsonObject parameters)
{
    long requestId = Interlocked.Increment(ref nextId);
    var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
    pending[requestId] = completion;
    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId, ["method"] = method, ["params"] = parameters });
    return completion.Task;
}

void Reply(JsonNode? id, JsonObject result) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

void Error(JsonNode? id, int code, string message) =>
    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

void Send(JsonObject message)
{
    byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
    lock (writeLock)
    {
        stdout.Write(bytes);
        stdout.Flush();
    }
}
