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

    [Theory]
    [InlineData("cat README.md", true)]
    [InlineData("ls -la src && cat ./src/app.cs", true)]
    [InlineData("cat /work/repo/src/app.cs", true)]
    [InlineData("git log --format=%H -n 5 HEAD~3..HEAD", true)]
    [InlineData("git diff origin/main...HEAD -- src", true)]
    [InlineData("cat /etc/passwd", false)]
    [InlineData("cat ../other/secret.txt", false)]
    [InlineData("cat src/../../other/secret.txt", false)]
    [InlineData("cd .. && ls", false)]
    [InlineData("cat ~/.ssh/id_rsa", false)]
    [InlineData("cat $HOME/.ssh/id_rsa", false)]
    [InlineData("grep -r key --include=/etc/x .", false)]
    [InlineData("cat \"/work/repository/file\"", false)]
    public void KeepsReadOnlyCommandsInsideAPosixWorkingDirectory(string commandLine, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsReadOnlyCommand(commandLine, "/work/repo"));
    }

    [Theory]
    [InlineData("Get-ChildItem -Recurse | Select-String second", true)]
    [InlineData("Get-Content C:/Users/Ana/repo/README.md", true)]
    [InlineData("Get-Content c:\\users\\ana\\REPO\\src\\app.cs", true)]
    [InlineData("findstr /s /i /c:\"word\" *.cs", true)]
    [InlineData("dir /s /b", true)]
    [InlineData("Get-Content C:/Users/Ana/sidekick-outside-test/secret2.txt", false)]
    [InlineData("Get-Content -Path:C:\\Users\\Ana\\secret.txt", false)]
    [InlineData("Get-Content ..\\secret.txt", false)]
    [InlineData("type %USERPROFILE%\\secret.txt", false)]
    [InlineData("Get-Content $env:USERPROFILE\\secret.txt", false)]
    [InlineData("type \\\\server\\share\\file.txt", false)]
    [InlineData("Get-Content D:/data.txt", false)]
    [InlineData("Get-Content /Users/Ana/secret.txt", false)]
    public void KeepsReadOnlyCommandsInsideAWindowsWorkingDirectory(string commandLine, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsReadOnlyCommand(commandLine, "C:\\Users\\Ana\\repo"));
    }

    [Theory]
    [InlineData("C:/Users/Ana/repo/src/app.cs", "C:\\Users\\Ana\\repo", true)]
    [InlineData("/C:/Users/Ana/repo", "C:\\Users\\Ana\\repo", true)]
    [InlineData("C:/Users/Ana/repo-other/file", "C:\\Users\\Ana\\repo", false)]
    [InlineData("C:/Users/Ana/sidekick-outside-test/secret.txt", "C:\\Users\\Ana\\repo", false)]
    [InlineData("src/app.cs", "/work/repo", true)]
    [InlineData("/work/Repo/src", "/work/repo", false)]
    [InlineData("/work/repo/../other", "/work/repo", false)]
    public void TellsWhetherAPathIsInsideADirectory(string path, string directory, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsInside(path, directory));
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
    [InlineData("Select-String -Path src/*.cs -Pattern \"IsInside|PermissionPolicy\"", true)]
    [InlineData("Select-String -Path src/*.cs -Pattern \"^using\\s.*;$\"", true)]
    [InlineData("grep -rn 'a && b > c' src", true)]
    [InlineData("grep -rn \"x\" src; rm x", false)]
    [InlineData("echo \\\" ; rm x ; echo \\\"", false)]
    [InlineData("grep \"unclosed src", false)]
    [InlineData("grep \"a\" | \"rm\" x", false)]
    [InlineData("ls |", false)]
    public async Task AllowsOnlyReadOnlyCommandsBelowFullAccess(string command, bool allowed)
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"CMD[{command}]", ["cwd"] = WorkingDirectory });
        Assert.Contains(allowed ? "The command ran." : "The command was rejected.", text);
    }

    [Theory]
    [InlineData("read-only", true, true)]
    [InlineData("read-only", false, false)]
    [InlineData("accept-edits", false, false)]
    [InlineData("full-access", false, true)]
    public async Task ReadsOutsideTheWorkingDirectoryOnlyWithFullAccess(string permission, bool inside, bool allowed)
    {
        string path = inside
            ? Path.Combine(WorkingDirectory, "notes.txt")
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(WorkingDirectory).TrimEnd(Path.DirectorySeparatorChar))!, "outside-of-it", "secret.txt");
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"READ[{path}]", ["cwd"] = WorkingDirectory, ["permission"] = permission });
        Assert.Contains(allowed ? "The file was read." : "The read was rejected.", text);
        if (!allowed)
        {
            Assert.Contains("read a file outside the working directory", text);
        }
    }

    [Fact]
    public async Task FailsATaskWhoseAnswerIsAServiceError()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "OUTAGE", ["cwd"] = WorkingDirectory });
        Assert.Contains("FAILED", text);
        Assert.Contains("Antigravity's service returned an error instead of an answer: NOT_FOUND (code 404)", text);
    }

    [Fact]
    public async Task ExplainsACommandDeniedForAPathOutsideTheWorkingDirectory()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "CMD[cat ../outside-of-it/secret.txt]", ["cwd"] = WorkingDirectory });
        Assert.Contains("The command was rejected.", text);
        Assert.Contains("read a file outside the working directory", text);
    }

    [Fact]
    public async Task FailsATaskThatStopsAfterADeniedOperationWithoutAnAnswer()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string denied, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "QUIET[npm test]", ["cwd"] = WorkingDirectory });
        Assert.Contains("FAILED", denied);
        Assert.Contains("Gemini stopped after the denied operation and wrote no answer", denied);

        (string allowed, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "QUIET[git status]", ["cwd"] = WorkingDirectory });
        Assert.Contains("COMPLETED", allowed);
    }
}
