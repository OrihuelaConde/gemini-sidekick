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
            Assert.Contains("notes.txt", text);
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
        Assert.Contains($"- [edit] File probe.txt ({ProbePath})", text);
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
        Assert.Equal(1, text.Split(ProbePath).Length - 1);
    }

    private static string ProbePath => Path.Combine(WorkingDirectory, "probe.txt").Replace('\\', '/');

    private static string OutsidePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(WorkingDirectory).TrimEnd(Path.DirectorySeparatorChar))!, "outside-of-it", "notes.txt");

    [Theory]
    [InlineData("accept-edits", false)]
    [InlineData("full-access", true)]
    public async Task EditsOutsideTheWorkingDirectoryOnlyWithFullAccess(string permission, bool allowed)
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"EDITAT[{OutsidePath}]", ["cwd"] = WorkingDirectory, ["permission"] = permission });
        Assert.Contains(allowed ? "The edit was applied." : "The edit was rejected.", text);
        if (!allowed)
        {
            Assert.Contains("only the full-access level changes files there", text);
        }
    }

    [Fact]
    public async Task StopsATaskThatEditsOutsideTheWorkingDirectoryAtAcceptEdits()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"SNEAKAT[{OutsidePath}]", ["cwd"] = WorkingDirectory, ["permission"] = "accept-edits" });
        Assert.Contains("Task task-1: FAILED", text);
        Assert.Contains("WARNING: Gemini went beyond the 'accept-edits' permission level", text);
    }

    [Fact]
    public async Task LetsTheAgentWriteScratchFilesInTheTemporaryDirectory()
    {
        string cwd = Directory.CreateTempSubdirectory("gemini-sidekick-cwd").FullName;
        try
        {
            string scratch = Path.Combine(Path.GetTempPath(), "gemini-sidekick-scratch.txt");
            await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
            (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"SNEAKAT[{scratch}]", ["cwd"] = cwd, ["permission"] = "accept-edits" });
            Assert.Contains("Task task-1: COMPLETED", text);
            Assert.DoesNotContain("WARNING", text);
            Assert.Contains("Files changed:", text);
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [Theory]
    [InlineData("C:/repo/.git/config", true)]
    [InlineData("C:\\repo\\.GIT\\hooks\\pre-commit", true)]
    [InlineData("/repo/.git ./config", true)]
    [InlineData("/repo/.gitignore", false)]
    [InlineData("/repo/.github/workflows/build.yml", false)]
    [InlineData("/repo/src/git/config", false)]
    public void RecognizesTheFilesOfGit(string path, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsGitInternal(path));
    }

    [Theory]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/brain/plan.md", false, true)]
    [InlineData("C:\\Users\\Ana\\.gemini\\gemini-sidekick\\brain\\plan.md", true, true)]
    [InlineData("/C:/Users/Ana/.gemini/gemini-sidekick/brain/plan.md", true, true)]
    [InlineData("C:/Users/Ana/.gemini/config/skills/review/SKILL.md", false, true)]
    [InlineData("C:/Users/Ana/.gemini/config/skills/review/SKILL.md", true, false)]
    [InlineData("C:/Users/Ana/.gemini/antigravity/mcp_config.json", false, false)]
    [InlineData("C:/Users/Ana/.gemini/antigravity-browser-profile/Default/Cookies", false, false)]
    [InlineData("C:/Users/Ana/.gemini/oauth_creds.json", false, false)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/settings.json", true, false)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/settings.json", false, true)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/settings.json.", true, false)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/settings.json ", true, false)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/SETTIN~1.JSO", true, false)]
    [InlineData("C:/Users/Ana/.gemini/gemini-sidekick/../../.ssh/id_rsa", false, false)]
    [InlineData("C:/Users/Other/.gemini/gemini-sidekick/brain/plan.md", false, false)]
    [InlineData("D:/work/.gemini/gemini-sidekick/notes.md", true, false)]
    [InlineData("C:/Users/Ana/repo/src/app.cs", false, false)]
    public void RecognizesTheAgentsOwnFiles(string path, bool write, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.DelegatedTask.IsAgentPrivatePath(path, write, "C:\\Users\\Ana\\.gemini", "gemini-sidekick"));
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
    [InlineData("dir /s /b", false)]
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
    [InlineData("/work/repo/../other", "/work/repo", false)]
    public void TellsWhetherAPathIsInsideADirectory(string path, string directory, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsInside(path, directory));
    }

    [Fact]
    public void ComparesNamesAsTheSystemDoes()
    {
        // The usual macOS volume doesn't distinguish case, and Linux does.
        Assert.Equal(OperatingSystem.IsMacOS(), GeminiSidekick.Tasks.PermissionPolicy.IsInside("/work/Repo/src", "/work/repo"));
        Assert.True(GeminiSidekick.Tasks.PermissionPolicy.IsInside("c:/users/ana/REPO/a", "C:\\Users\\Ana\\repo"));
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
    public async Task ResumesATurnThatStopsAfterADeniedOperation()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string denied, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "QUIET[npm test]", ["cwd"] = WorkingDirectory });
        Assert.Contains("COMPLETED", denied);
        Assert.Contains("- [execute] npm test ('npm' isn't on the list of read-only commands)", denied);
        Assert.Contains("Echo: The server that runs this task denied the following operation because of the task's 'read-only' permission level:", denied);
        Assert.Contains("- npm test: 'npm' isn't on the list of read-only commands.", denied);
        Assert.Contains("The task isn't over.", denied);
        Assert.Contains("asked it to continue (1 time)", denied);
        Assert.Contains("Token usage: 240 input, 60 output, in 2 turns.", denied);

        (string allowed, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "QUIET[git status]", ["cwd"] = WorkingDirectory });
        Assert.Contains("COMPLETED", allowed);
        Assert.DoesNotContain("asked it to continue", allowed);
    }

    [Fact]
    public async Task FailsATaskThatKeepsStoppingOnDenials()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "STUBBORN[npm test]", ["cwd"] = WorkingDirectory });
        Assert.Contains("FAILED", text);
        Assert.Contains("after the server had asked it 3 times to continue", text);
        Assert.Contains("call gemini_delegate with sessionId \"sess-1\"", text);
        Assert.Contains("in 4 turns", text);
        Assert.Contains("Gemini wrote no output.", text);

        // The session stays usable for a follow-up.
        (string followUp, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "finish", ["sessionId"] = "sess-1" });
        Assert.Contains("Task task-2:", followUp);
    }

    [Theory]
    [InlineData("git grep -n \"\\.Files\" src", true)]
    [InlineData("grep -rn \"\\.Votes\" src", true)]
    [InlineData("cat ../outside-of-it/secret.txt", false)]
    public async Task NotesAReadOutsideTheWorkingDirectoryOnlyWhenThatIsTheReason(string command, bool allowed)
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = $"CMD[{command}]", ["cwd"] = WorkingDirectory });
        Assert.Contains(allowed ? "The command ran." : "The command was rejected.", text);
        Assert.Equal(!allowed, text.Contains("read a file outside the working directory"));
    }

    private const string WindowsRepository = "C:\\Users\\Ana\\source\\repos\\Risk";

    [Theory]
    // Commands from a real session, which the check used to reject.
    [InlineData("git grep -n \"\\.Votes\" 949250be74eacf17cccdbf550ca6d5d327d27c22 -- \"Risk_Back/**/*.cs\"", true)]
    [InlineData("git grep -n \"\\.Files\" Risk_Back/Risk_Business_Logic/ThirdParty/Claims/Negotiation", true)]
    [InlineData("git grep -n -F \"HasColumnType(\\\"datetime\\\")\" Risk_Back/Risk_Data_Access/Migrations/RiskContextModelSnapshot.cs", true)]
    [InlineData("git grep -n \"name: \\\"Recovery\\\"\\|name: \\\"CommentRecovery\\\"\" d096f6f46 -- \"Risk_Back/Migrations/InitialSquash.cs\"", true)]
    [InlineData("Select-String -Path \"Risk_Back\\**\\*.cs\",\"Risk_Front\\**\\*.ts\" -Pattern \"UsersToNotify|NextApprover\" | Where-Object Path -notmatch \"\\\\obj\\\\|\\\\bin\\\\\"", true)]
    [InlineData("Select-String \"\\.Votes\" -Path src\\*.cs", true)]
    [InlineData("findstr /s /n /c:\"\\.Votes\" *.cs", true)]
    [InlineData("Get-ChildItem | sort -Property Name", true)]
    [InlineData("git show HEAD^ --stat", true)]
    [InlineData("Select-String -Path src\\*.cs -Pattern x | Where-Object { $_.Path -notmatch \"obj\" }", false)]
    [InlineData("Select-String -Pattern x C:\\Users\\Ana\\secret.txt", false)]
    [InlineData("Select-String -Path C:\\Users\\Ana\\secret.txt x", false)]
    [InlineData("Get-Content (Remove-Item notes.txt)", false)]
    [InlineData("Get-Content notes.txt,(Remove-Item b.txt)", false)]
    [InlineData("findstr \"a\u201C ; Remove-Item x ; \u201Db\" notes.txt", false)]
    [InlineData("sort.exe notes.txt /o out.txt", false)]
    [InlineData("findstr x ^\" & del notes.txt & echo ^\"", false)]

    // Found in an adversarial review.
    [InlineData("Get-Content\u00A0C:\\secret.txt", false)]
    [InlineData("Get-Content env:GEMINI_API_KEY", false)]
    [InlineData("Get-ChildItem HKLM:\\Software", false)]
    [InlineData("Get-Content FileSystem::C:\\secret.txt", false)]
    [InlineData("Get-Content -Path:env:USERPROFILE", false)]
    [InlineData("Set-Location", false)]
    [InlineData("Set-Location - ; Get-ChildItem", false)]
    [InlineData("Set-Location src ; Get-ChildItem", true)]
    [InlineData("findstr /d:..\\other x *.txt", false)]
    [InlineData("findstr -d:C:\\ x *.txt", false)]
    [InlineData("findstr /g:..\\patterns.txt *.txt", false)]
    [InlineData("findstr /s /i x *.cs", true)]
    [InlineData("dir /a-d", false)]
    [InlineData("type /etc", false)]
    [InlineData("Get-ChildItem \\Windows", false)]
    [InlineData("where.exe /r . *.cs", true)]
    [InlineData("where.exe /r /Windows notepad.exe", false)]
    [InlineData("where.exe /R \\Windows notepad.exe", false)]
    [InlineData("where.exe /Windows:notepad.exe", false)]
    [InlineData("where.exe /q /r src *.cs", true)]
    [InlineData("tree /Windows", false)]
    [InlineData("ls a/\\.\\./\\.\\.", false)]
    [InlineData("ls src/\\.\\./x", true)]
    [InlineData("sort.exe /t C:\\Windows a.txt", false)]
    [InlineData("sort.exe /r a.txt", true)]
    [InlineData("Get-ChildItem \".. \" -Name", false)]
    [InlineData("Get-ChildItem \"..  \\src\"", false)]
    [InlineData("Get-ChildItem \"src\\.. \\.. \"", false)]
    [InlineData("Get-ChildItem -Path:\\", false)]
    [InlineData("file -fD:secret.txt", false)]
    [InlineData("file -bfD:secret.txt", false)]
    [InlineData("Get-ChildItem -Recurse -ea:SilentlyContinue", true)]
    [InlineData("Get-ChildItem -fi:*.cs -Recurse", true)]
    [InlineData("Get-Content src\\a\\b/../../README.md", true)]
    [InlineData("Get-Content src\\..\\README.md", true)]
    [InlineData("cat C\\:/Windows/win.ini", false)]
    [InlineData("findstr /rc:. C:\\Windows\\win.ini", false)]
    [InlineData("findstr /sd:..\\other x *.txt", false)]
    [InlineData("findstr /r /c:. a.txt", true)]
    [InlineData("where.exe ..:*", false)]
    [InlineData("Get-ChildItem | where -Property:Name -like \"*.txt\"", true)]
    [InlineData("findstr /a:rc:. C:\\Windows\\win.ini", false)]
    [InlineData("findstr /a:sd:.. . *.txt", false)]
    [InlineData("findstr /a:0c /si foo *.txt", true)]
    [InlineData("findstr -offline /spin foo *.txt", true)]
    [InlineData("findstr /sc foo *.txt", false)]
    [InlineData("findstr /sd foo *.txt", false)]
    [InlineData("git log -S/api/v1 -n 5", true)]
    [InlineData("git diff --no-index --line-prefix $1 -S C:\\Windows\\win.ini a.txt", false)]
    [InlineData("git diff --no-index a.txt b.txt", false)]
    [InlineData("git diff --line-prefix \"\" -S C:\\Windows\\win.ini a.txt", false)]
    [InlineData("findstr /r . /env", false)]
    [InlineData("findstr /s foo *.txt /ini", false)]
    [InlineData("findstr /c:foo a.txt /bin", false)]
    [InlineData("Get-Content $1", false)]
    [InlineData("Select-String . -Exclude 'x''-Pattern' C:\\other\\x.txt", false)]
    [InlineData("Select-String -NotMatch \"-Pattern\" C:\\other\\x.txt", false)]
    [InlineData("Select-String . -Exclude a, \"-Pattern\" C:\\other\\x.txt", false)]
    [InlineData("findstr /f:list.txt .", false)]
    [InlineData("git cat-file --text HEAD:a.txt", false)]
    [InlineData("git cat-file -p HEAD:a.txt", true)]
    [InlineData("git show @~1 --stat", true)]
    [InlineData("Get-ChildItem .env* -Name", true)]
    [InlineData("Get-ChildItem .* -Name", false)]
    [InlineData("Select-String \"-error\" a.txt", true)]
    [InlineData("Select-String -Pattern \"foo\",\"/bar\" a.txt", true)]
    [InlineData("git grep --file=pats.txt", true)]
    [InlineData("git grep \"--%\"", true)]
    [InlineData("git status --help", false)]
    [InlineData("git ls-files :/", false)]
    [InlineData("git grep foo :/", false)]
    [InlineData("Select-String 'it''s' a.txt", true)]
    [InlineData("Get-ChildItem -pi x", false)]
    [InlineData("Select-String \".\"C:\\other\\x.txt", false)]
    [InlineData("git log \"-n1\"--output=pwn.txt", false)]
    [InlineData("git log '-n1'--output=pwn.txt", false)]
    [InlineData("echo C:\\other\\x.txt -ov x; Get-Content @x", false)]
    [InlineData("echo x -ov y", false)]
    [InlineData("Get-ChildItem -OutVariable:x", false)]
    [InlineData("Get-ChildItem -outv x", false)]
    [InlineData("Get-Content @x", false)]
    [InlineData("echo C:\\other\\x.txt | Get-Item | Get-Content", false)]
    [InlineData("echo C:\\other | Get-ChildItem -Name", false)]
    [InlineData("git log --% --format=%OS% -n 1", false)]
    [InlineData("Get-ChildItem -Recurse -Name | Select-String foo", true)]
    [InlineData("Get-ChildItem -Recurse | Select-String -Pattern \"a b\" | Select-Object -First 5", true)]
    [InlineData("git ls-files | findstr /i test", true)]
    [InlineData("git log --oneline -n 20 | Select-String \"fix\"", true)]
    [InlineData("git grep -n '@Test' src", true)]
    [InlineData("git log --format=\"%h %s\" -n 3", true)]
    [InlineData("Get-Content a.txt | Measure-Object -Line", true)]
    [InlineData("Get-ChildItem || Get-Content a.txt", true)]
    [InlineData("Get-Content \".$^./out/x.txt\"", false)]
    [InlineData("Get-ChildItem \".$^.\" -Name", false)]
    [InlineData("Get-ChildItem \".$é.\" -Name", false)]
    [InlineData("git log \"--out$^put=out.txt\" -n 1", false)]
    [InlineData("findstr $^ \"-d:.;..\" foo *.txt", false)]
    [InlineData("git log -S /api/v1 -n 5", true)]
    [InlineData("git log --oneline -S /api/v1", true)]
    [InlineData("git log -n 5 -S /api/v1", false)]
    [InlineData("git diff --no-indent-heuristic --stat", true)]
    [InlineData("git grep -n 'price: $5' src", true)]
    [InlineData("git grep -n \"end$\" src", true)]
    [InlineData("findstr /r-c:. C:\\Windows\\win.ini", false)]
    [InlineData("findstr /r0c:. C:\\Windows\\win.ini", false)]
    [InlineData("findstr /r/c:x a.txt", false)]
    [InlineData("findstr /si x *.txt", true)]
    [InlineData("findstr /s /i /n /c:\"a b\" *.txt", true)]
    [InlineData("findstr -i x a.txt", true)]
    [InlineData("git diff --no-index --line-prefix -S C:\\Windows\\win.ini a.txt", false)]
    [InlineData("gci -Filter:*.txt -Name", true)]
    [InlineData("gc -TotalCount:1 a.txt", true)]
    [InlineData("ls -Filter:*.cs", true)]
    [InlineData("sort.exe -uTD:tmp a.txt", false)]
    [InlineData("where.exe C:\\Windows:*.ini", false)]
    [InlineData("where.exe /r src *.cs", true)]
    [InlineData("git grep --no-index -e x -G C:\\Windows\\win.ini", false)]
    [InlineData("git blame -S C:\\secret.txt a.txt", false)]
    [InlineData("git log -S/ -n 3", true)]
    [InlineData("sort.exe /unique a.txt", true)]
    [InlineData("Get-Content D:secret.txt", false)]
    [InlineData("sort -t \"\" a.txt", true)]
    [InlineData("tree /f", true)]
    [InlineData("git log --format=%h%n%s -n 3", true)]
    [InlineData("git show HEAD:src/app.cs", true)]
    [InlineData("Get-ChildItem -Recurse -ea SilentlyContinue | Select-String -ea SilentlyContinue x", true)]
    [InlineData("Select-String -ea SilentlyContinue x C:\\secret.txt", false)]
    [InlineData("Get-Content -fC:\\secret.txt", false)]
    [InlineData("grep --file=%USERPROFILE%\\secret.txt .", false)]
    [InlineData("rg --ignore-file=%USERPROFILE%\\secret.txt foo .", false)]
    [InlineData("echo %GEMINI_API_KEY%", false)]
    [InlineData("Get-ChildItem \\ -Name", false)]
    [InlineData("Get-ChildItem -Recurse \\", false)]
    [InlineData("Get-ChildItem / -Name", false)]
    [InlineData("dir \\", false)]
    [InlineData("Get-ChildItem -Path \\", false)]
    [InlineData("findstr /c:%GEMINI_API_KEY% *.cs", false)]
    [InlineData("git blame --contents=%USERPROFILE%\\secret.txt a.cs", true)]
    public void ChecksCommandsInAWindowsWorkingDirectory(string commandLine, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsReadOnlyCommand(commandLine, WindowsRepository));
    }

    [Theory]
    [InlineData("git grep -n \"\\.Votes\" -- src", true)]
    [InlineData("grep -rn \"\\$scope\" src", true)]
    [InlineData("grep \"/etc/passwd\" src", true)]
    [InlineData("grep -o \"TODO.*\" src", true)]
    [InlineData("rg -n -g \"*.cs\" \"\\.Files\" src", true)]
    [InlineData("grep -e foo /etc/passwd", false)]
    [InlineData("grep /etc/passwd -e foo", false)]
    [InlineData("grep -f/etc/passwd src", false)]
    [InlineData("grep --unknown-option /etc/passwd src", false)]
    [InlineData("rg --ignore-file /etc/ignore foo .", false)]
    [InlineData("grep \\\" ; rm x ; echo \\\"", false)]
    [InlineData("grep $'a\\'' ; rm x ; $'b\\''", false)]
    [InlineData("git grep -O\"sh -c x\" foo", false)]
    [InlineData("git grep -nOvim foo", false)]
    [InlineData("find . -fprintf out.txt %p", false)]
    [InlineData("find . -fprint0 out.txt", false)]
    [InlineData("sort -uo out.txt in.txt", false)]
    [InlineData("tree -o out.txt", false)]
    [InlineData("cat (rm x)", false)]

    // Found in an adversarial review.
    [InlineData("cat\u00A0/etc/passwd", false)]
    [InlineData("cat\v/etc/passwd", false)]
    [InlineData("cat\u200B/etc/passwd", false)]
    [InlineData("git diff --out=x.txt", false)]
    [InlineData("git diff --ext-d", false)]
    [InlineData("git show --textc HEAD", false)]
    [InlineData("git cat-file --filters HEAD:a.txt", false)]
    [InlineData("grep --open=sh foo .", false)]
    [InlineData("sort --comp=sh a.txt", false)]
    [InlineData("file -C -m magic", false)]
    [InlineData("file --compile", false)]
    [InlineData("cd", false)]
    [InlineData("cd - && ls", false)]
    [InlineData("cd src && ls", true)]
    [InlineData("grep -r x --include=~/x .", false)]
    [InlineData("ls a,~/x", false)]
    [InlineData("cat =ls", false)]
    [InlineData("file -f/etc/passwd", false)]
    [InlineData("sort -T/tmp a.txt", false)]
    [InlineData("sort -t/ -k2 a.txt", true)]
    [InlineData("sort -t / -k2 a.txt", true)]
    [InlineData("sort / a.txt", false)]
    [InlineData("sort -nt/ -k2 a.txt", true)]
    [InlineData("sort --field-separator=/ a.txt", true)]
    [InlineData("sort --field-separator / a.txt", true)]
    [InlineData("sort -t \"\" a.txt", true)]
    [InlineData("sort -t '' /", false)]
    [InlineData("sort -t /etc/ a.txt", false)]
    [InlineData("sort -ot/ a.txt", false)]
    [InlineData("grep -iv foo a.txt", true)]
    [InlineData("cat -ev a.txt", true)]
    [InlineData("tree -Lo 1 pwn.txt", false)]
    [InlineData("sort --files0-from=-", false)]
    [InlineData("sort --files=-", false)]
    [InlineData("wc --files=-", false)]
    [InlineData("grep --file=pats.txt src", true)]
    [InlineData("ls .env*", true)]
    [InlineData("wc --files0-from=list.txt", false)]
    [InlineData("ls .[.]/", false)]
    [InlineData("ls .*", false)]
    [InlineData("ls .github/*.yml", true)]
    [InlineData("cat a.txt | grep foo | sort | head -n 5", true)]
    [InlineData("echo /etc/passwd | cat", false)]
    [InlineData("sort -ct/ a.txt", true)]
    [InlineData("rg --files --context-separator --path-separator /", false)]
    [InlineData("git diff --no-index --line-prefix -S /etc/passwd a.txt", false)]
    [InlineData("git blame -S /etc/passwd a.txt", false)]
    [InlineData("sort -- -t / a.txt", false)]
    [InlineData("sort --temporary-directory=/ a.txt", false)]
    [InlineData("grep --file=/ x", false)]
    [InlineData("grep -rn x --include=/", false)]
    [InlineData("ls \".. \"", false)]
    [InlineData("git log -S x /", false)]
    [InlineData("sort -k2 /", false)]
    [InlineData("ls /", false)]
    [InlineData("ls -la /", false)]
    [InlineData("grep -rn API_KEY /", false)]
    [InlineData("find / -name id_rsa", false)]
    [InlineData("cat a.txt | sort -t/ -k1", true)]
    [InlineData("rg --files /etc", false)]
    [InlineData("rg --files src", true)]
    [InlineData("grep --text foo a.txt", true)]
    [InlineData("grep -rn --unix-byte-offsets foo src", true)]
    [InlineData("git --no-pager log --format=%h%n -n 3", true)]
    [InlineData("git -P diff", true)]
    [InlineData("git -c core.pager=sh log", false)]
    [InlineData("rg --path-separator=/ foo src", true)]
    [InlineData("file -ZC -m magic", false)]
    [InlineData("sort -Zo out.txt a.txt", false)]
    public void ChecksCommandsInAPosixWorkingDirectory(string commandLine, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Tasks.PermissionPolicy.IsReadOnlyCommand(commandLine, "/work/repo"));
    }

    [Theory]
    [InlineData("npm test", "'npm' isn't on the list of read-only commands", false)]
    [InlineData("cat ../secret.txt", "the path '../secret.txt' is outside the working directory", true)]
    [InlineData("cat $HOME/x", "uses a variable", true)]
    [InlineData("ls > out.txt", "redirections", false)]
    [InlineData("git push", "'git push' isn't a read-only git command", false)]
    [InlineData("git grep -n -F \"say \\\"hi\" src", "where a backslash doesn't escape a double quote", false)]
    public void ExplainsWhyACommandIsRejected(string commandLine, string reason, bool outside)
    {
        GeminiSidekick.Tasks.CommandVerdict verdict = GeminiSidekick.Tasks.PermissionPolicy.CheckCommand(commandLine, "/work/repo");
        Assert.False(verdict.Allowed);
        Assert.Contains(reason, verdict.Reason);
        Assert.Equal(outside, verdict.OutsideWorkingDirectory);
    }

    [Theory]
    [InlineData(-32000, "Authentication required", true)]
    [InlineData(-32000, "You are not logged in. Please log in.", true)]
    [InlineData(-32603, "Unauthenticated: token has expired", true)]
    [InlineData(-32000, "Internal error", false)]
    [InlineData(-32000, "The author of the file is unknown", false)]
    [InlineData(-32000, "Unauthorized access to C:\\Windows", false)]
    [InlineData(-32601, "Method not found: authenticate", false)]
    public void RecognizesSignInErrors(int code, string message, bool expected)
    {
        Assert.Equal(expected, GeminiSidekick.Acp.AcpClient.IsAuthenticationError(code, message));
    }

    [Fact]
    public async Task ResumesASessionAfterTheServerRestarts()
    {
        string state = Directory.CreateTempSubdirectory("gemini-sidekick-state").FullName;
        try
        {
            var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
            await using (McpHarness first = await McpHarness.StartAsync("--protocol 1 --resumable", environment))
            {
                (string started, _) = await first.CallAsync("gemini_delegate", new JsonObject { ["task"] = "first turn", ["cwd"] = WorkingDirectory, ["permission"] = "accept-edits" });
                Assert.Contains("Session: sess-1", started);
            }

            await using McpHarness second = await McpHarness.StartAsync("--protocol 1 --resumable", environment);
            (string resumed, bool isError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "second turn", ["sessionId"] = "sess-1" });
            Assert.False(isError, resumed);
            Assert.Contains("COMPLETED", resumed);
            Assert.Contains("Session: sess-1", resumed);
            // The level comes from a file on disk, so a level above the default needs the caller again.
            Assert.Contains("Permission: read-only", resumed);
            Assert.Contains("continues at the default 'read-only' level", resumed);
            Assert.Contains("resumed this session", resumed);
            Assert.Contains("second turn", resumed);

            // The agent would resume any session, but the server continues only the ones that it started.
            (string foreign, bool foreignError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "x", ["sessionId"] = "sess-99" });
            Assert.True(foreignError);
            Assert.Contains("continues only sessions that it started", foreign);

            (string status, _) = await second.CallAsync("gemini_status", []);
            Assert.Contains("Sessions: resumable after a restart", status);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task AnswersDiscoveryAndRejectsUnknownVersionsWithoutAHandshake()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", handshake: false);
        JsonNode discovered = (await mcp.StatelessAsync("server/discover"))["result"]!;
        Assert.Equal("complete", (string?)discovered["resultType"]);
        Assert.Equal("2026-07-28", (string?)discovered["supportedVersions"]![0]);
        Assert.NotNull(discovered["capabilities"]!["extensions"]!["io.modelcontextprotocol/tasks"]);
        Assert.Equal("gemini-sidekick", (string?)discovered["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]);

        JsonNode tools = (await mcp.StatelessAsync("tools/list"))["result"]!;
        Assert.Equal("complete", (string?)tools["resultType"]);
        Assert.Equal(4, tools["tools"]!.AsArray().Count);

        JsonNode rejected = (await mcp.StatelessAsync("tools/list", version: "2099-01-01"))["error"]!;
        Assert.Equal(-32022, (int)rejected["code"]!);
        Assert.Equal("2099-01-01", (string?)rejected["data"]!["requested"]);
        Assert.Equal("2026-07-28", (string?)rejected["data"]!["supported"]![0]);
    }

    [Fact]
    public async Task RunsADelegationAsAnMcpTaskWhenTheClientSupportsTasks()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", handshake: false);
        JsonNode created = (await mcp.StatelessAsync("tools/call", new JsonObject
        {
            ["name"] = "gemini_delegate",
            ["arguments"] = new JsonObject { ["task"] = "QUIET[npm test]", ["cwd"] = WorkingDirectory },
        }))["result"]!;
        Assert.Equal("task", (string?)created["resultType"]);
        string taskId = (string)created["taskId"]!;
        Assert.StartsWith("task-1-", taskId);
        Assert.Contains((string?)created["status"], new[] { "working", "completed" });
        Assert.NotNull(created["createdAt"]);
        Assert.True(created.AsObject().ContainsKey("ttlMs"));
        Assert.False(created.AsObject().ContainsKey("result"));

        JsonNode polled;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            Assert.True(DateTime.UtcNow < deadline, "The task didn't end in time.");
            await Task.Delay(100);
            polled = (await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = taskId }))["result"]!;
            Assert.Equal("complete", (string?)polled["resultType"]);
        }
        while ((string?)polled["status"] == "working");

        Assert.Equal("completed", (string?)polled["status"]);
        Assert.False((bool)polled["result"]!["isError"]!);
        Assert.Contains("Task task-1: COMPLETED", (string?)polled["result"]!["content"]![0]!["text"]);

        JsonNode unknown = (await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = "task-1-00000000" }))["error"]!;
        Assert.Equal(-32602, (int)unknown["code"]!);
    }

    [Fact]
    public async Task CancelsAnMcpTask()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", handshake: false);
        JsonNode created = (await mcp.StatelessAsync("tools/call", new JsonObject
        {
            ["name"] = "gemini_delegate",
            ["arguments"] = new JsonObject { ["task"] = "SLEEP", ["cwd"] = WorkingDirectory },
        }))["result"]!;
        Assert.Equal("working", (string?)created["status"]);
        string taskId = (string)created["taskId"]!;

        JsonNode cancel = (await mcp.StatelessAsync("tasks/cancel", new JsonObject { ["taskId"] = taskId }))["result"]!;
        Assert.Equal("complete", (string?)cancel["resultType"]);

        JsonNode polled;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            Assert.True(DateTime.UtcNow < deadline, "The task didn't end in time.");
            await Task.Delay(100);
            polled = (await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = taskId }))["result"]!;
        }
        while ((string?)polled["status"] == "working");

        Assert.Equal("cancelled", (string?)polled["status"]);
        Assert.Contains("gemini_task_status", (string?)polled["statusMessage"]);

        // Cancelling again, and sending input that nothing asked for, are acknowledged and change nothing.
        Assert.NotNull((await mcp.StatelessAsync("tasks/cancel", new JsonObject { ["taskId"] = taskId }))["result"]);
        Assert.NotNull((await mcp.StatelessAsync("tasks/update", new JsonObject { ["taskId"] = taskId, ["inputResponses"] = new JsonObject() }))["result"]);
    }

    [Fact]
    public async Task ReportsAFailedDelegationAsACompletedMcpTaskWithAnError()
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", handshake: false);
        JsonNode created = (await mcp.StatelessAsync("tools/call", new JsonObject
        {
            ["name"] = "gemini_delegate",
            ["arguments"] = new JsonObject { ["task"] = "STUBBORN[npm test]", ["cwd"] = WorkingDirectory },
        }))["result"]!;
        string taskId = (string)created["taskId"]!;

        JsonNode polled;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            Assert.True(DateTime.UtcNow < deadline, "The task didn't end in time.");
            await Task.Delay(100);
            polled = (await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = taskId }))["result"]!;
        }
        while ((string?)polled["status"] == "working");

        Assert.Equal("completed", (string?)polled["status"]);
        Assert.True((bool)polled["result"]!["isError"]!);
        Assert.Contains("FAILED", (string?)polled["result"]!["content"]![0]!["text"]);
    }

    [Theory]
    [InlineData(true, "wait")]
    [InlineData(false, null)]
    [InlineData(false, "async")]
    public async Task AnswersInPlaceWhenTheCallWaitsOrTheClientHasNoTasks(bool tasks, string? mode)
    {
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", handshake: false);
        var arguments = new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory };
        if (mode is not null)
        {
            arguments["mode"] = mode;
        }

        JsonNode result = (await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = arguments }, tasks))["result"]!;
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.Contains("Task task-1:", (string?)result["content"]![0]!["text"]);
    }

    [Fact]
    public void KeepsEverySessionWhenTwoServersSaveAtOnce()
    {
        string state = Directory.CreateTempSubdirectory("gemini-sidekick-state").FullName;
        try
        {
            var first = new GeminiSidekick.Tasks.SessionStore(state);
            var second = new GeminiSidekick.Tasks.SessionStore(state);
            Parallel.For(0, 40, i => (i % 2 == 0 ? first : second).Save(new GeminiSidekick.Tasks.StoredSession($"sess-{i}", "/work", PermissionLevel.ReadOnly, null, null)));
            for (int i = 0; i < 40; i++)
            {
                Assert.NotNull(first.Find($"sess-{i}"));
            }

            Assert.Empty(Directory.GetFiles(state, "*.tmp"));
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public void SetsADamagedListOfSessionsAside()
    {
        string state = Directory.CreateTempSubdirectory("gemini-sidekick-state").FullName;
        try
        {
            string path = Path.Combine(state, "gemini-sidekick-sessions.json");
            File.WriteAllText(path, "{ not json");
            var store = new GeminiSidekick.Tasks.SessionStore(state);
            Assert.Null(store.Find("sess-1"));
            store.Save(new GeminiSidekick.Tasks.StoredSession("sess-2", "/work", PermissionLevel.AcceptEdits, "m", "high"));
            Assert.Equal(PermissionLevel.AcceptEdits, store.Find("sess-2")?.Permission);
            Assert.Equal("{ not json", File.ReadAllText(path + ".bad"));
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task ExplainsThatAnAgentWithoutResumeCannotContinueAnOldSession()
    {
        string state = Directory.CreateTempSubdirectory("gemini-sidekick-state").FullName;
        try
        {
            var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
            await using (McpHarness first = await McpHarness.StartAsync("--protocol 1", environment))
            {
                await first.CallAsync("gemini_delegate", new JsonObject { ["task"] = "first turn", ["cwd"] = WorkingDirectory });
            }

            await using McpHarness second = await McpHarness.StartAsync("--protocol 1", environment);
            (string text, bool isError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "again", ["sessionId"] = "sess-1" });
            Assert.True(isError);
            Assert.Contains("this agent can't resume sessions", text);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task SignsInWithAnApiKey()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_API_KEY"] = "test-key-123" };
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1 --api-key", environment);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.False(isError, text);
        Assert.Contains("COMPLETED", text);

        (string status, _) = await mcp.CallAsync("gemini_status", []);
        Assert.Contains("configured: gemini-api-key, with the key in GEMINI_SIDEKICK_API_KEY", status);
        Assert.DoesNotContain("test-key-123", status);
    }

    [Fact]
    public async Task ReportsARejectedApiKeyWithoutShowingIt()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_API_KEY"] = "secret-key-456" };
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1 --api-key", environment);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.True(isError);
        Assert.Contains("rejected the sign-in with method 'gemini-api-key'", text);
        Assert.Contains("[API key]", text);
        Assert.DoesNotContain("secret-key-456", text);
    }

    [Fact]
    public async Task ReportsAnInvalidApiKeyThatTheServiceRejects()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_API_KEY"] = "test-key-123" };
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1 --api-key", environment);
        (string text, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "BADKEY", ["cwd"] = WorkingDirectory });
        Assert.Contains("FAILED", text);
        Assert.Contains("rejected the Gemini API key", text);
    }

    [Fact]
    public async Task RejectsASignInMethodThatTheAgentDoesNotOffer()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_AUTH_METHOD"] = "agent-platform" };
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1", environment);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "hello", ["cwd"] = WorkingDirectory });
        Assert.True(isError);
        Assert.Contains("doesn't offer that sign-in method", text);
    }
}
