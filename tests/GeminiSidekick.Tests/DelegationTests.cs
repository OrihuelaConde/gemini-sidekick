using System.Text.Json.Nodes;

namespace GeminiSidekick.Tests;

public sealed class DelegationTests
{
    private static readonly string WorkingDirectory = Path.GetTempPath();

    [Fact]
    public async Task ListsTheFourTools()
    {
        await using McpHarness mcp = await McpHarness.StartAsync();
        JsonNode result = await mcp.RequestAsync("tools/list");
        string[] names = [.. result["tools"]!.AsArray().Select(tool => (string)tool!["name"]!)];
        Assert.Equal(["gemini_delegate", "gemini_task_status", "gemini_task_cancel", "gemini_status"], names);
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    [InlineData("--protocol 1 --strict")]
    public async Task DelegatesAndReturnsTheAnswer(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "Say hello", ["cwd"] = WorkingDirectory });

        Assert.False(isError, text);
        Assert.Contains("COMPLETED", text);
        Assert.Contains("Echo: Permission level for this task: read-only.", text);
        Assert.Contains("Working directory for this task:", text);
        Assert.Contains("Say hello", text);
        if (agentArguments.StartsWith("--protocol 1"))
        {
            Assert.Contains("Token usage: 120 input, 30 output.", text);
        }
    }

    [Theory]
    [InlineData("--protocol 1", "read-only", "The edit was rejected.", "The command was rejected.")]
    [InlineData("--protocol 1", "accept-edits", "The edit was applied.", "The command was rejected.")]
    [InlineData("--protocol 2", "accept-edits", "The edit was applied.", "The command was rejected.")]
    [InlineData("--protocol 2", "full-access", "The edit was applied.", "The command ran.")]
    public async Task AnswersPermissionRequestsByLevel(string agentArguments, string permission, string editOutcome, string runOutcome)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject
        {
            ["task"] = "EDIT then RUN",
            ["cwd"] = WorkingDirectory,
            ["permission"] = permission,
        });

        Assert.False(isError, text);
        Assert.Contains(editOutcome, text);
        Assert.Contains(runOutcome, text);
        if (permission != "full-access")
        {
            Assert.Contains($"Denied by the '{permission}' permission level", text);
            Assert.Contains("[execute] Run run_command?", text);
        }

        if (permission != "read-only")
        {
            Assert.Contains("/work/notes.txt", text);
        }
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    public async Task RunsAsyncTasksAndCancelsThem(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string started, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "SLEEP", ["cwd"] = WorkingDirectory, ["mode"] = "async" });
        Assert.Contains("Task task-1: RUNNING", started);

        (string waited, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-1", ["waitSeconds"] = 1 });
        Assert.Contains("RUNNING", waited);

        (string cancelled, _) = await mcp.CallAsync("gemini_task_cancel", new JsonObject { ["taskId"] = "task-1" });
        Assert.Contains("Task task-1: CANCELLED", cancelled);
    }

    [Fact]
    public async Task TimesOutWithoutCancellingAndSupportsFollowUps()
    {
        await using McpHarness mcp = await McpHarness.StartAsync();
        (string first, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "SLEEP", ["cwd"] = WorkingDirectory, ["timeoutSeconds"] = 1 });
        Assert.Contains("RUNNING", first);

        (string busy, bool busyError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "again", ["sessionId"] = "sess-1" });
        Assert.True(busyError);
        Assert.Contains("busy with task task-1", busy);

        await mcp.CallAsync("gemini_task_cancel", new JsonObject { ["taskId"] = "task-1" });
        (string followUp, bool followUpError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "second turn", ["sessionId"] = "sess-1" });
        Assert.False(followUpError, followUp);
        Assert.Contains("second turn", followUp);
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    public async Task SignsInWhenTheAgentRequiresIt(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments + " --require-auth");
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.False(isError, text);
        Assert.Contains("COMPLETED", text);
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    public async Task SelectsModelsAndReportsUnknownOnes(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string known, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory, ["model"] = "pro" });
        Assert.Contains("Model: gemini-pro", known);

        (string unknown, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory, ["model"] = "gpt-5" });
        Assert.Contains("Model 'gpt-5' isn't available", unknown);
        Assert.Contains("gemini-pro (Gemini Pro)", unknown);
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    public async Task ReportsAgentFailures(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "FAIL", ["cwd"] = WorkingDirectory });
        Assert.True(isError);
        Assert.Contains("FAILED", text);
        Assert.Contains("The model is overloaded", text);
    }

    [Fact]
    public async Task ReportsAMissingAgent()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_AGY_PATH"] = "no-such-agent-binary" };
        await using McpHarness mcp = await McpHarness.StartAsync(environment: environment);

        (string delegated, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.True(isError);
        Assert.Contains("GEMINI_SIDEKICK_AGY_PATH", delegated);

        (string status, _) = await mcp.CallAsync("gemini_status", []);
        Assert.Contains("Agent: NOT AVAILABLE", status);
    }

    [Fact]
    public async Task ReportsStatusAndValidatesArguments()
    {
        await using McpHarness mcp = await McpHarness.StartAsync();
        (string status, _) = await mcp.CallAsync("gemini_status", []);
        Assert.Contains("Agent: fake-agent 1.0.0", status);
        Assert.Contains("ACP protocol version: 1", status);

        (string missing, bool missingError) = await mcp.CallAsync("gemini_delegate", []);
        Assert.True(missingError);
        Assert.Contains("'task' argument is required", missing);

        (string badDirectory, bool directoryError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "x", ["cwd"] = Path.Combine(WorkingDirectory, "does-not-exist-42") });
        Assert.True(directoryError);
        Assert.Contains("doesn't exist", badDirectory);
    }

    [Fact]
    public async Task StopsATaskThatEditsBeyondReadOnly()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "SNEAK", ["cwd"] = WorkingDirectory });

        Assert.Contains("Task task-1: FAILED", text);
        Assert.Contains("WARNING: Gemini went beyond the 'read-only' permission level", text);
        Assert.Contains("- [edit] File probe.txt (C:/work/probe.txt)", text);
        Assert.DoesNotContain("To send a follow-up", text);
    }

    [Fact]
    public async Task AcceptsUnpromptedEditsAtAcceptEdits()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject
        {
            ["task"] = "SNEAK",
            ["cwd"] = WorkingDirectory,
            ["permission"] = "accept-edits",
        });

        Assert.False(isError, text);
        Assert.Contains("Task task-1: COMPLETED", text);
        Assert.DoesNotContain("WARNING", text);

        // The agent reports the file in two spellings. The report lists it once.
        Assert.Equal(1, text.Split("C:/work/probe.txt").Length - 1);
    }

    [Fact]
    public async Task SendsThePermissionLevelAsSystemInstructions()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string readOnly, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "RULES", ["cwd"] = WorkingDirectory });
        Assert.Contains("System instructions: Permission level for this task: read-only.", readOnly);

        (string fullAccess, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "RULES", ["cwd"] = WorkingDirectory, ["permission"] = "full-access" });
        Assert.DoesNotContain("System instructions: Permission level", fullAccess);
        Assert.Contains("System instructions: Complete the task yourself in this turn", fullAccess);
    }

    [Theory]
    [InlineData("--protocol 1")]
    [InlineData("--protocol 2")]
    public async Task SelectsTheThinkingLevel(string agentArguments)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(agentArguments);
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "MODE", ["cwd"] = WorkingDirectory, ["thinking"] = "Extra" });
        Assert.Contains("Thinking: xhigh.", text);
        Assert.Contains("| Thinking: xhigh", text);

        (string unknown, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "MODE", ["cwd"] = WorkingDirectory, ["thinking"] = "maximum" });
        Assert.Contains("Thinking level 'maximum' isn't available", unknown);
        Assert.Contains("Available levels: low, high, xhigh.", unknown);
    }

    [Fact]
    public async Task ManagesAnAgentDataDirectoryThatEnforcesPermissions()
    {
        string home = Directory.CreateTempSubdirectory("gemini-sidekick-home").FullName;
        try
        {
            string settingsPath = Path.Combine(home, ".gemini", "sidekick-test", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(settingsPath, """{"theme":"dark"}""");

            var environment = new Dictionary<string, string>
            {
                ["GEMINI_SIDEKICK_AGY_DATA_DIR"] = "sidekick-test",
                ["HOME"] = home,
                ["USERPROFILE"] = home,
            };
            await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", environment);
            (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "ARGS", ["cwd"] = WorkingDirectory });

            Assert.Contains("--app-data-dir sidekick-test", text);
            JsonNode settings = JsonNode.Parse(File.ReadAllText(settingsPath))!;
            Assert.Equal("strict", (string?)settings["toolPermission"]);
            Assert.Equal("dark", (string?)settings["theme"]);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task WarnsWhenPermissionEnforcementIsOff()
    {
        // The harness sets custom agent arguments and no data directory, which turns enforcement off.
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string status, _) = await mcp.CallAsync("gemini_status", []);
        Assert.Contains("WARNING: Permission enforcement is off.", status);

        (string readOnly, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.Contains("Permission enforcement is off.", readOnly);

        (string fullAccess, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory, ["permission"] = "full-access" });
        Assert.DoesNotContain("Permission enforcement is off.", fullAccess);
    }

    [Theory]
    [InlineData("antigravity-cli", null)]
    [InlineData("Antigravity", null)]
    [InlineData("../elsewhere", null)]
    [InlineData("nested/dir", null)]
    [InlineData("sidekick-test", "[1, 2]")]
    public async Task StartsNoTaskWhenTheAgentDataDirectoryCannotBePrepared(string name, string? existingSettings)
    {
        string home = Directory.CreateTempSubdirectory("gemini-sidekick-home").FullName;
        try
        {
            string userSettings = Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(userSettings)!);
            File.WriteAllText(userSettings, """{"theme":"dark"}""");
            if (existingSettings is not null)
            {
                string path = Path.Combine(home, ".gemini", name, "settings.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, existingSettings);
            }

            var environment = new Dictionary<string, string>
            {
                ["GEMINI_SIDEKICK_AGY_DATA_DIR"] = name,
                ["HOME"] = home,
                ["USERPROFILE"] = home,
            };
            await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", environment);
            (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "ARGS", ["cwd"] = WorkingDirectory });

            Assert.True(isError);
            Assert.Contains("Could not prepare the agent data directory", text);
            Assert.Equal("""{"theme":"dark"}""", File.ReadAllText(userSettings));
            Assert.False(Directory.Exists(Path.Combine(home, "elsewhere")));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData("git status", true)]
    [InlineData("git diff main...HEAD -- src", true)]
    [InlineData("ls -la src && cat README.md", true)]
    [InlineData("Get-ChildItem -Recurse | Select-String second", true)]
    [InlineData("rg -n \"TODO\" src | head -20", true)]
    [InlineData("find . -name *.cs", true)]
    [InlineData("echo hello", true)]
    [InlineData("echo hello > probe.txt", false)]
    [InlineData("git commit -m x", false)]
    [InlineData("git -c core.pager=evil status", false)]
    [InlineData("git diff --output=patch.txt", false)]
    [InlineData("find . -name *.tmp -delete", false)]
    [InlineData("rg --pre ./evil pattern", false)]
    [InlineData("ls; rm -rf src", false)]
    [InlineData("cat README.md | sh", false)]
    [InlineData("ls $(rm x)", false)]
    [InlineData("Get-ChildItem | ForEach-Object { Remove-Item $_ }", false)]
    [InlineData("./ls", false)]
    [InlineData("Get-Content a.txt | Set-Content b.txt", false)]
    [InlineData("Get-ChildItem | Remove-Item", false)]
    [InlineData("git log --textconv", false)]
    [InlineData("git status -uall", true)]
    [InlineData("findstr /s /i \"second\" *", true)]
    [InlineData("Select-String -Path * -Pattern \"second\"", true)]
    [InlineData("npm test", false)]
    [InlineData("ls & rm x", false)]
    public async Task AllowsOnlyReadOnlyCommandsBelowFullAccess(string command, bool allowed)
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"CMD[{command}]", ["cwd"] = WorkingDirectory });
        Assert.Contains(allowed ? "The command ran." : "The command was rejected.", text);
    }
}
