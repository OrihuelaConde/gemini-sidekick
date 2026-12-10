using System.Diagnostics;
using System.Text.Json.Nodes;
using GeminiSidekick.Tasks;

namespace GeminiSidekick.Tests;

public sealed class FeatureTests
{
    private const string Modern = "--protocol 1 --modern";

    private static string NewFolder(string name) => Directory.CreateTempSubdirectory("gemini-sidekick-" + name).FullName;

    private static JsonObject Task(string task, string cwd, string permission = "read-only") =>
        new() { ["task"] = task, ["cwd"] = cwd, ["permission"] = permission };

    private static JsonArray List(params string[] items) => new([.. items.Select(item => (JsonNode)item)]);

    [Fact]
    public async Task ForksASessionAndLeavesTheOriginalAsItWas()
    {
        string cwd = NewFolder("fork");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        (string first, _) = await mcp.CallAsync("gemini_delegate", Task("remember ALPHA", cwd));
        Assert.Contains("Session: sess-1", first);

        JsonObject fork = Task("HISTORY", cwd);
        fork["sessionId"] = "sess-1";
        fork["fork"] = true;
        (string forked, bool isError) = await mcp.CallAsync("gemini_delegate", fork);
        Assert.False(isError, forked);
        Assert.Contains("Session: sess-2", forked);
        Assert.Contains("branches from session sess-1", forked);
        Assert.Contains("Earlier prompts: 1 [", forked);
        Assert.Contains("remember ALPHA", forked);

        JsonObject next = Task("HISTORY", cwd);
        next["sessionId"] = "sess-1";
        (string original, _) = await mcp.CallAsync("gemini_delegate", next);
        Assert.Contains("Session: sess-1", original);
        Assert.Contains("Earlier prompts: 1 [", original);
    }

    [Fact]
    public async Task RefusesAForkWhenTheAgentHasNone()
    {
        string cwd = NewFolder("nofork");
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        await mcp.CallAsync("gemini_delegate", Task("first", cwd));
        JsonObject fork = Task("second", cwd);
        fork["sessionId"] = "sess-1";
        fork["fork"] = true;
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", fork);
        Assert.True(isError);
        Assert.Contains("can't fork sessions", text);

        (string alone, bool aloneError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "x", ["fork"] = true });
        Assert.True(aloneError);
        Assert.Contains("fork needs the sessionId", alone);
    }

    [Fact]
    public async Task SendsImagesAndFilesWithTheTask()
    {
        string cwd = NewFolder("attach");
        File.WriteAllBytes(Path.Combine(cwd, "shot.png"), [137, 80, 78, 71, 1, 2, 3]);
        File.WriteAllText(Path.Combine(cwd, "note.txt"), "the secret word is PAPAYA");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        JsonObject arguments = Task("BLOCKS", cwd);
        arguments["images"] = List("shot.png");
        arguments["files"] = List(Path.Combine(cwd, "note.txt"));
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(isError, text);
        Assert.Contains("Image: image/png, 7 bytes.", text);
        Assert.Contains("note.txt = the secret word is PAPAYA", text);
        Assert.Contains("Attached: ", text);
        Assert.Contains("shot.png (image, 7 B)", text);
    }

    [Fact]
    public async Task InlinesFilesForAnAgentWithoutResourcesAndRefusesImagesThere()
    {
        string cwd = NewFolder("inline");
        File.WriteAllText(Path.Combine(cwd, "note.txt"), "PAPAYA");
        File.WriteAllBytes(Path.Combine(cwd, "shot.png"), [1, 2, 3]);
        await using McpHarness mcp = await McpHarness.StartAsync("--protocol 1");
        JsonObject arguments = Task("look", cwd);
        arguments["files"] = List("note.txt");
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(isError, text);
        Assert.Contains("--- Attached file:", text);
        Assert.Contains("PAPAYA", text);

        arguments = Task("look", cwd);
        arguments["images"] = List("shot.png");
        (string refused, bool refusedError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(refusedError);
        Assert.Contains("doesn't take images", refused);
    }

    [Fact]
    public async Task RefusesAttachmentsOutsideTheDirectoriesOfTheTask()
    {
        string cwd = NewFolder("in"), other = NewFolder("out");
        File.WriteAllText(Path.Combine(other, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(cwd, "page.bmp"), "x");
        File.WriteAllBytes(Path.Combine(cwd, "binary.txt"), [0xff, 0xfe, 0x00, 0x80]);
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        JsonObject arguments = Task("look", cwd);
        arguments["files"] = List(Path.Combine(other, "secret.txt"));
        (string outside, bool outsideError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(outsideError);
        Assert.Contains("outside the working directory", outside);

        arguments["additionalDirectories"] = List(other);
        (string allowed, bool allowedError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(allowedError, allowed);

        arguments = Task("look", cwd);
        arguments["images"] = List("page.bmp");
        Assert.Contains("isn't a PNG, JPEG, WebP, or GIF", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        arguments = Task("look", cwd);
        arguments["files"] = List("binary.txt");
        Assert.Contains("isn't UTF-8 text", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        arguments = Task("look", cwd);
        arguments["files"] = List("missing.txt");
        Assert.Contains("doesn't exist", (await mcp.CallAsync("gemini_delegate", arguments)).Text);
    }

    [Fact]
    public async Task RefusesAttachmentsThatALinkTakesOutside()
    {
        if (OperatingSystem.IsWindows())
        {
            // Creating a symbolic link on Windows needs a privilege that test runs don't have.
            return;
        }

        string cwd = NewFolder("link"), other = NewFolder("target");
        File.WriteAllText(Path.Combine(other, "secret.txt"), "secret");
        Directory.CreateSymbolicLink(Path.Combine(cwd, "docs"), other);
        File.CreateSymbolicLink(Path.Combine(cwd, "alias.txt"), Path.Combine(other, "secret.txt"));
        Directory.CreateDirectory(Path.Combine(cwd, "real"));
        File.WriteAllText(Path.Combine(cwd, "real", "ok.txt"), "fine");
        Directory.CreateSymbolicLink(Path.Combine(cwd, "inside"), Path.Combine(cwd, "real"));
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        foreach (string path in new[] { "docs/secret.txt", "alias.txt" })
        {
            JsonObject arguments = Task("look", cwd);
            arguments["files"] = List(path);
            (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
            Assert.True(isError, path);
            Assert.Contains("outside the working directory", text);
        }

        // A link that stays inside is fine.
        JsonObject inside = Task("BLOCKS", cwd);
        inside["files"] = List("inside/ok.txt");
        (string kept, bool keptError) = await mcp.CallAsync("gemini_delegate", inside);
        Assert.False(keptError, kept);

        // A link to a broad folder is as broad as the folder.
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && Directory.Exists(home))
        {
            Directory.CreateSymbolicLink(Path.Combine(other, "everything"), home);
            JsonObject arguments = Task("x", cwd);
            arguments["additionalDirectories"] = List(Path.Combine(other, "everything"));
            (string broad, bool broadError) = await mcp.CallAsync("gemini_delegate", arguments);
            Assert.True(broadError);
            Assert.Contains("too broad", broad);
        }
    }

    [Fact]
    public async Task RefusesEmptyAttachments()
    {
        string cwd = NewFolder("empty");
        File.WriteAllText(Path.Combine(cwd, "empty.txt"), "");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        JsonObject arguments = Task("look", cwd);
        arguments["files"] = List("empty.txt");
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(isError);
        Assert.Contains("is empty", text);
    }

    [Fact]
    public async Task RunsCommandsOnlyInTheWorkingDirectory()
    {
        string cwd = NewFolder("where"), extra = NewFolder("elsewhere");
        Directory.CreateDirectory(Path.Combine(cwd, "sub"));
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        // A read-only command can run in the working directory or below it, and nowhere else.
        JsonObject arguments = Task($"IN[{extra}] CMD[cat a.txt]", cwd);
        arguments["additionalDirectories"] = List(extra);
        (string away, _) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.Contains("The command was rejected.", away);
        Assert.Contains("outside the working directory", away);

        Assert.Contains("The command ran.", (await mcp.CallAsync("gemini_delegate", Task($"IN[{Path.Combine(cwd, "sub")}] CMD[cat a.txt]", cwd))).Text);
        Assert.Contains("The command ran.", (await mcp.CallAsync("gemini_delegate", Task($"IN[{cwd}] CMD[cat a.txt]", cwd))).Text);

        // An approved command runs only in the working directory itself.
        arguments = Task($"IN[{Path.Combine(cwd, "sub")}] CMD[dotnet test]", cwd, "accept-edits");
        arguments["allowCommands"] = List("dotnet test");
        Assert.Contains("The command was rejected.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        arguments = Task($"IN[{cwd}] CMD[dotnet test]", cwd, "accept-edits");
        arguments["allowCommands"] = List("dotnet test");
        Assert.Contains("The command ran.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        // From an additional directory, a relative path would name something else than what the check saw.
        Assert.False(PermissionPolicy.CheckCommand("cd /work/extra && cat ../repo2/secret.txt", "/work/repo", ["/work/extra"]).Allowed);
        Assert.False(PermissionPolicy.CheckCommand("cd /work/extra && git show HEAD:secret.txt", "/work/repo", ["/work/extra"]).Allowed);
        Assert.False(PermissionPolicy.CheckCommand(@"Set-Location C:\work\extra; Get-Content a.txt", @"C:\work\repo", [@"C:\work\extra"]).Allowed);
        Assert.True(PermissionPolicy.CheckCommand("cd src && cat a.txt", "/work/repo", ["/work/extra"]).Allowed);
    }

    [Fact]
    public async Task ARefusedFollowUpLeavesTheSessionAsItWas()
    {
        string cwd = NewFolder("refused");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        await mcp.CallAsync("gemini_delegate", Task("first", cwd));

        // The request raises the level and is then refused for its attachment.
        var bad = new JsonObject { ["task"] = "EDIT", ["sessionId"] = "sess-1", ["permission"] = "accept-edits", ["files"] = List("missing.txt") };
        (string refused, bool isError) = await mcp.CallAsync("gemini_delegate", bad);
        Assert.True(isError);
        Assert.Contains("doesn't exist", refused);

        (string after, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "EDIT", ["sessionId"] = "sess-1" });
        Assert.Contains("The edit was rejected.", after);

        // A refused fork creates no session.
        bad["fork"] = true;
        Assert.True((await mcp.CallAsync("gemini_delegate", bad)).IsError);
        (string next, _) = await mcp.CallAsync("gemini_delegate", Task("another", cwd));
        Assert.Contains("Session: sess-2", next);
    }

    [Theory]
    [InlineData("echo $(whoami)")]
    [InlineData("pwsh -c { rm x }")]
    [InlineData("dotnet\u00A0test")]
    [InlineData("dotnet test \u201Cx\u201D")]
    public async Task RefusesApprovedCommandsThatAreNotPlain(string command)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        JsonObject arguments = Task("x", NewFolder("plain"), "accept-edits");
        arguments["allowCommands"] = List(command);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(isError);
        Assert.Contains("one plain command line", text);
    }

    [Fact]
    public async Task ShowsThePathsOfToolCallsFromTheFolderOfTheTask()
    {
        string cwd = NewFolder("titles"), other = NewFolder("far");
        Directory.CreateDirectory(Path.Combine(cwd, "src"));
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        await mcp.CallAsync("gemini_delegate", Task($"FARREAD[{Path.Combine(cwd, "src", "a.txt")}]", cwd));
        (string inside, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-1", ["part"] = "tools" });
        Assert.Contains("File src/a.txt", inside);
        Assert.DoesNotContain("../", inside);

        // A file outside the working directory shows its whole path, in the reason for the denial too.
        (string outside, _) = await mcp.CallAsync("gemini_delegate", Task($"FARREAD[{Path.Combine(other, "b.txt")}]", cwd));
        Assert.Contains($"File {Path.Combine(other, "b.txt").Replace('\\', '/')}", outside);
        Assert.DoesNotContain("../", outside);

        Assert.Equal("Edit docs/x.md now", DelegatedTask.TidyTitle(@"Edit ..\..\repo\docs\x.md now", [@"C:\work\repo\docs\x.md"], @"C:\work\repo"));
        Assert.Equal("File ../unknown.txt", DelegatedTask.TidyTitle("File ../unknown.txt", ["/work/repo/a.txt"], "/work/repo"));
        Assert.Equal("git diff a..b", DelegatedTask.TidyTitle("git diff a..b", ["/work/repo/a.txt"], "/work/repo"));
        Assert.Equal("File sub/a b.txt", DelegatedTask.TidyTitle("File /work/repo/sub/a b.txt", ["/work/repo/sub/a b.txt"], "/work/repo"));
        Assert.Equal("File /work/other/a.txt", DelegatedTask.TidyTitle("File /work/other/a.txt", ["/work/other/a.txt"], "/work/repo"));
        Assert.Equal("Edit my docs/x y.md now", DelegatedTask.TidyTitle("Edit ../repo/my docs/x y.md now", ["/work/repo/my docs/x y.md"], "/work/repo"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("File sub/x.md (done)", DelegatedTask.TidyTitle("File /C:/work/repo/sub/x.md (done)", [@"C:\work\repo\sub\x.md"], @"C:\work\repo"));
        }
    }

    [Theory]
    [InlineData(null, "Edit Terminal.cs", "other")]
    [InlineData(null, "File src/shell/execute.ps1", "other")]
    [InlineData("view_file", "File ShellHelper.cs", "read")]
    [InlineData("write_file", "Write bash.md", "edit")]
    [InlineData(null, "Run run_command?", "execute")]
    [InlineData("run_command", "Terminal.cs", "execute")]
    [InlineData(null, "Run powershell.exe", "execute")]
    public void ClassifiesAToolCallByItsToolAndNotByAFileName(string? name, string title, string expected)
    {
        var toolCall = new JsonObject { ["title"] = title };
        if (name is not null)
        {
            toolCall["name"] = name;
        }

        Assert.Equal(expected, PermissionPolicy.Classify(toolCall, title));
    }

    [Fact]
    public void KeepsTheSpacesInsideQuotesOfACommand()
    {
        Assert.Equal("git commit -m \"a  b\"", PermissionPolicy.NormalizeCommand("  git   commit -m \"a  b\" "));
        Assert.NotEqual(PermissionPolicy.NormalizeCommand("echo \"a b\""), PermissionPolicy.NormalizeCommand("echo \"a  b\""));
    }

    [Fact]
    public async Task ReadsInAdditionalDirectoriesAndNowhereElse()
    {
        string cwd = NewFolder("main"), extra = NewFolder("extra"), other = NewFolder("other");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        JsonObject arguments = Task($"DIRS READ[{Path.Combine(extra, "a.txt")}]", cwd);
        arguments["additionalDirectories"] = List(extra);
        (string read, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(isError, read);
        Assert.Contains("The file was read.", read);
        Assert.Contains($"Additional directories: {extra}.", read);
        Assert.Contains($"Additional directories (read-only): {extra}", read);

        arguments = Task($"CMD[cat {Path.Combine(extra, "a.txt")}]", cwd);
        arguments["additionalDirectories"] = List(extra);
        Assert.Contains("The command ran.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        arguments = Task($"READ[{Path.Combine(other, "a.txt")}]", cwd);
        arguments["additionalDirectories"] = List(extra);
        Assert.Contains("The read was rejected.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        // The additional directories are for reading. Edits stay in the working directory.
        arguments = Task($"EDITAT[{Path.Combine(extra, "a.txt")}]", cwd, "accept-edits");
        arguments["additionalDirectories"] = List(extra);
        Assert.Contains("The edit was rejected.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);

        // A relative path starts from the working directory, so it can't name the additional directory.
        Assert.False(PermissionPolicy.CheckCommand("cat ../extra/a.txt", "/work/repo", ["/work/extra"]).Allowed);
        Assert.True(PermissionPolicy.CheckCommand("cat /work/extra/a.txt", "/work/repo", ["/work/extra"]).Allowed);
        Assert.False(PermissionPolicy.CheckCommand("cat /work/extra/../secret.txt", "/work/repo", ["/work/extra"]).Allowed);
        Assert.False(PermissionPolicy.CheckCommand("cat /work/extra/a.txt", "/work/repo").Allowed);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("relative/folder")]
    [InlineData("/definitely/not/here")]
    public async Task RefusesAdditionalDirectoriesThatAreTooBroadOrWrong(string directory)
    {
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        JsonObject arguments = Task("x", NewFolder("broad"));
        arguments["additionalDirectories"] = List(directory);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(isError);
        Assert.Contains("additional directory", text);
    }

    [Fact]
    public async Task RefusesTheHomeDirectoryAsAnAdditionalDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length == 0 || !Directory.Exists(home))
        {
            return;
        }

        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        JsonObject arguments = Task("x", NewFolder("home"));
        arguments["additionalDirectories"] = List(home);
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(isError);
        Assert.Contains("too broad", text);
    }

    [Fact]
    public async Task RunsOnlyTheApprovedCommandsExactlyAsWritten()
    {
        string cwd = NewFolder("commands");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);

        JsonObject arguments = Task("CMD[dotnet  test]", cwd, "accept-edits");
        arguments["allowCommands"] = List("dotnet test", "npm run lint");
        (string ran, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(isError, ran);
        Assert.Contains("The command ran.", ran);
        Assert.Contains("Approved commands: dotnet test; npm run lint", ran);

        // A follow-up keeps the approved commands, and anything else is still denied.
        (string more, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "CMD[dotnet test --filter Name && rm -rf x]", ["sessionId"] = "sess-1" });
        Assert.Contains("The command was rejected.", more);
        Assert.Contains("run only exactly as written", more);

        (string kept, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "CMD[npm run lint]", ["sessionId"] = "sess-1" });
        Assert.Contains("The command ran.", kept);

        // Going back to read-only drops them.
        (string dropped, _) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "CMD[npm run lint]", ["sessionId"] = "sess-1", ["permission"] = "read-only" });
        Assert.Contains("The command was rejected.", dropped);

        arguments = Task("CMD[dotnet test]", cwd);
        arguments["allowCommands"] = List("dotnet test");
        (string readOnly, bool readOnlyError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(readOnlyError);
        Assert.Contains("needs the accept-edits level", readOnly);

        arguments = Task("x", cwd, "accept-edits");
        arguments["allowCommands"] = List("dotnet test; rm -rf /");
        (string chained, bool chainedError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(chainedError);
        Assert.Contains("one plain command line", chained);
    }

    [Fact]
    public async Task ASessionKeepsItsWorktreeAfterARestart()
    {
        string repository = NewFolder("repo"), state = NewFolder("state");
        Git(repository, "init", "-q");
        File.WriteAllText(Path.Combine(repository, "readme.txt"), "hello");
        Git(repository, "add", ".");
        Git(repository, "-c", "user.name=Test", "-c", "user.email=test@example.test", "commit", "-q", "-m", "first");
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };

        string sessionId;
        await using (McpHarness first = await McpHarness.StartAsync(Modern, environment))
        {
            JsonObject arguments = Task("EDIT", repository, "accept-edits");
            arguments["worktree"] = true;
            (string text, bool isError) = await first.CallAsync("gemini_delegate", arguments);
            Assert.False(isError, text);
            sessionId = System.Text.RegularExpressions.Regex.Match(text, @"Session: (\S+)").Groups[1].Value;
        }

        await using McpHarness second = await McpHarness.StartAsync(Modern, environment);
        (string followUp, bool followUpError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "again", ["sessionId"] = sessionId });
        Assert.False(followUpError, followUp);
        Assert.Contains("resumed this session", followUp);
        Assert.Contains("The worktree ", followUp);
    }

    [Fact]
    public async Task WorksInAGitWorktreeWhenAsked()
    {
        string repository = NewFolder("repo"), state = NewFolder("state");
        Git(repository, "init", "-q");
        File.WriteAllText(Path.Combine(repository, "readme.txt"), "hello");
        Git(repository, "add", ".");
        Git(repository, "-c", "user.name=Test", "-c", "user.email=test@example.test", "commit", "-q", "-m", "first");

        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, environment);
        JsonObject arguments = Task("EDIT", repository, "accept-edits");
        arguments["worktree"] = true;
        (string text, bool isError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.False(isError, text);
        Assert.Contains("The edit was applied.", text);
        Assert.Contains("git worktree of its own", text);
        Assert.Contains("on the new branch gemini-sidekick/", text);
        Assert.Contains("has no changes", text);
        string worktree = Assert.Single(Directory.GetDirectories(Path.Combine(state, "worktrees")));
        Assert.True(File.Exists(Path.Combine(worktree, "readme.txt")));
        Assert.Contains($"Working directory: {worktree}", text);

        arguments = Task("EDIT", repository);
        arguments["worktree"] = true;
        (string readOnly, bool readOnlyError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(readOnlyError);
        Assert.Contains("worktree needs the accept-edits or full-access level", readOnly);

        arguments = Task("EDIT", NewFolder("plain"), "accept-edits");
        arguments["worktree"] = true;
        (string plain, bool plainError) = await mcp.CallAsync("gemini_delegate", arguments);
        Assert.True(plainError);
        Assert.Contains("worktree needs a git repository", plain);
    }

    private static void Git(string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(info)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    [Fact]
    public async Task KeepsTheStartAndTheEndOfALongAnswerAndServesAllOfIt()
    {
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        (string report, _) = await mcp.CallAsync("gemini_delegate", Task("LONG", NewFolder("long")));
        Assert.Contains("START-OF-ANSWER", report);
        Assert.Contains("END-OF-ANSWER", report);
        Assert.Contains("characters are omitted here", report);
        Assert.True(report.Length < 65_000);

        (string output, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-1", ["part"] = "output" });
        Assert.True(output.Length > 70_000);

        JsonNode list = await mcp.RequestAsync("resources/list");
        Assert.Contains(list["resources"]!.AsArray(), resource => (string?)resource!["uri"] == "gemini-sidekick://tasks/task-1/output");
        JsonNode read = await mcp.RequestAsync("resources/read", new JsonObject { ["uri"] = "gemini-sidekick://tasks/task-1/output" });
        Assert.True(((string)read["contents"]![0]!["text"]!).Length > 70_000);

        JsonNode templates = await mcp.RequestAsync("resources/templates/list");
        Assert.Equal("gemini-sidekick://tasks/{taskId}/{part}", (string?)templates["resourceTemplates"]![0]!["uriTemplate"]);

        JsonNode missing = await mcp.StatelessAsync("resources/read", new JsonObject { ["uri"] = "gemini-sidekick://tasks/task-9/output" });
        Assert.Equal(-32002, (int)missing["error"]!["code"]!);
    }

    [Fact]
    public async Task ServesTheToolCallsAndTheFileChangesOfATask()
    {
        string cwd = NewFolder("diff");
        string file = Path.Combine(cwd, "list.txt");
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        (string report, _) = await mcp.CallAsync("gemini_delegate", Task($"DIFF[{file}]", cwd, "accept-edits"));
        Assert.Contains("The edit was applied.", report);
        Assert.Contains("part \"tools\" or \"diff\"", report);

        (string diff, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-1", ["part"] = "diff" });
        Assert.Contains("+++ " + file.Replace('\\', '/'), diff);
        Assert.Contains("-two", diff);
        Assert.Contains("+2", diff);
        Assert.Contains("+four", diff);
        Assert.Contains(" one", diff);

        (string tools, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-1", ["part"] = "tools" });
        Assert.Contains("1. [edit] Edit list.txt (completed)", tools);

        JsonNode read = await mcp.RequestAsync("resources/read", new JsonObject { ["uri"] = "gemini-sidekick://tasks/task-1/diff" });
        Assert.Contains("+four", (string)read["contents"]![0]!["text"]!);

        // A denied edit isn't a change.
        (string denied, _) = await mcp.CallAsync("gemini_delegate", Task($"DIFF[{file}]", cwd));
        Assert.Contains("The edit was rejected.", denied);
        (string none, _) = await mcp.CallAsync("gemini_task_status", new JsonObject { ["taskId"] = "task-2", ["part"] = "diff" });
        Assert.Contains("reported the content of no file change", none);
    }

    [Theory]
    [InlineData("a\nb\nc\n", "a\nB\nc\n", "@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n")]
    [InlineData(null, "x\ny\n", "@@ -0,0 +1,2 @@\n+x\n+y\n")]
    [InlineData("x\n", "", "@@ -1,1 +0,0 @@\n-x\n")]
    public void WritesUnifiedDiffs(string? before, string after, string expected)
    {
        string diff = TextDiff.Unified("file.txt", before, after).Replace("\r\n", "\n");
        Assert.EndsWith(expected, diff);
        Assert.Contains("+++ file.txt", diff);
    }

    [Fact]
    public void WritesNoDiffForEqualTextsAndSeparateHunksForDistantChanges()
    {
        Assert.Equal("", TextDiff.Unified("f", "a\nb\n", "a\nb\n"));
        string before = string.Join('\n', Enumerable.Range(1, 40)) + "\n";
        string after = before.Replace("\n2\n", "\ntwo\n").Replace("\n39\n", "\nthirty-nine\n");
        string diff = TextDiff.Unified("f", before, after).Replace("\r\n", "\n");
        Assert.Equal(2, diff.Split("@@ -").Length - 1);
        Assert.Contains("@@ -1,5 +1,5 @@", diff);
        Assert.Contains("@@ -36,5 +36,5 @@", diff);
    }

    [Fact]
    public async Task OffersPromptsForClientsWithoutSkills()
    {
        await using McpHarness mcp = await McpHarness.StartAsync();
        JsonNode list = await mcp.RequestAsync("prompts/list");
        Assert.Equal(["second-opinion", "review", "delegate"], list["prompts"]!.AsArray().Select(prompt => (string?)prompt!["name"]));

        JsonNode opinion = await mcp.RequestAsync("prompts/get", new JsonObject { ["name"] = "second-opinion", ["arguments"] = new JsonObject { ["plan"] = "Rewrite the parser" } });
        string text = (string)opinion["messages"]![0]!["content"]!["text"]!;
        Assert.Contains("Rewrite the parser", text);
        Assert.Contains("gemini_delegate", text);
        Assert.Contains("read-only", text);

        JsonNode review = await mcp.RequestAsync("prompts/get", new JsonObject { ["name"] = "review" });
        Assert.Contains("with the gemini_delegate tool, of the uncommitted changes of this repository. Use permission", (string)review["messages"]![0]!["content"]!["text"]!);

        JsonNode missing = await mcp.StatelessAsync("prompts/get", new JsonObject { ["name"] = "delegate" });
        Assert.Equal(-32602, (int)missing["error"]!["code"]!);
        JsonNode unknown = await mcp.StatelessAsync("prompts/get", new JsonObject { ["name"] = "nope" });
        Assert.Equal(-32602, (int)unknown["error"]!["code"]!);
    }

    [Fact]
    public async Task ListsSessionsWithTheirTitleAndUse()
    {
        string state = NewFolder("state"), cwd = NewFolder("titled");
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
        await using (McpHarness first = await McpHarness.StartAsync(Modern, environment))
        {
            JsonObject arguments = Task("look around", cwd);
            arguments["title"] = "Find the login bug";
            await first.CallAsync("gemini_delegate", arguments);
            await first.CallAsync("gemini_delegate", new JsonObject { ["task"] = "more", ["sessionId"] = "sess-1", ["title"] = "Second step" });
        }

        await using McpHarness second = await McpHarness.StartAsync(Modern, environment);
        (string status, _) = await second.CallAsync("gemini_status", []);
        Assert.Contains("- sess-1 \"Find the login bug\" in " + cwd, status);
        Assert.Contains("2 tasks, last used just now", status);
    }

    [Fact]
    public async Task SelectsAgainTheModelAndTheThinkingLevelOfAResumedSession()
    {
        string state = NewFolder("state"), cwd = NewFolder("resume");
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
        await using (McpHarness first = await McpHarness.StartAsync(Modern, environment))
        {
            JsonObject arguments = Task("MODE", cwd);
            arguments["model"] = "gemini-pro";
            arguments["thinking"] = "low";
            Assert.Contains("Thinking: low.", (await first.CallAsync("gemini_delegate", arguments)).Text);
        }

        // The new agent process starts the session with its defaults, as Antigravity does.
        await using McpHarness second = await McpHarness.StartAsync(Modern, environment);
        (string resumed, bool isError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "MODE", ["sessionId"] = "sess-1" });
        Assert.False(isError, resumed);
        Assert.Contains("Thinking: low.", resumed);
        Assert.Contains("Model: gemini-pro", resumed);

        (string changed, _) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "MODE", ["sessionId"] = "sess-1", ["thinking"] = "xhigh" });
        Assert.Contains("Thinking: xhigh.", changed);
    }

    [Fact]
    public async Task SelectsTheModelAgainAfterARefusedFollowUpToAResumedSession()
    {
        string state = NewFolder("state"), cwd = NewFolder("refusedresume");
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state };
        await using (McpHarness first = await McpHarness.StartAsync(Modern, environment))
        {
            JsonObject arguments = Task("MODE", cwd);
            arguments["thinking"] = "low";
            Assert.Contains("Thinking: low.", (await first.CallAsync("gemini_delegate", arguments)).Text);
        }

        // The first follow-up resumes the session and is then refused, so nothing was selected yet.
        await using McpHarness second = await McpHarness.StartAsync(Modern, environment);
        var refused = new JsonObject { ["task"] = "MODE", ["sessionId"] = "sess-1", ["files"] = List("missing.txt") };
        Assert.True((await second.CallAsync("gemini_delegate", refused)).IsError);

        (string next, bool isError) = await second.CallAsync("gemini_delegate", new JsonObject { ["task"] = "MODE", ["sessionId"] = "sess-1" });
        Assert.False(isError, next);
        Assert.Contains("Thinking: low.", next);
    }

    [Fact]
    public async Task ClosesIdleSessionsAndResumesThemOnAFollowUp()
    {
        string state = NewFolder("state"), cwd = NewFolder("idle");
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_STATE_DIR"] = state, ["GEMINI_SIDEKICK_SESSION_IDLE"] = "1", ["GEMINI_SIDEKICK_LOG_LEVEL"] = "info" };
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, environment);
        await mcp.CallAsync("gemini_delegate", Task("first", cwd));
        await System.Threading.Tasks.Task.Delay(1500);

        // Any new task makes the server look for idle sessions.
        await mcp.CallAsync("gemini_delegate", Task("second", cwd));
        await System.Threading.Tasks.Task.Delay(500);
        (string resumed, bool isError) = await mcp.CallAsync("gemini_delegate", new JsonObject { ["task"] = "HISTORY", ["sessionId"] = "sess-1" });
        Assert.False(isError, resumed);
        Assert.Contains("resumed this session", resumed);
        Assert.Contains("Earlier prompts: 1", resumed);
    }

    private static async Task<JsonNode> PollAsync(McpHarness mcp, string taskId, Func<JsonNode, bool> until)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            JsonNode state = (await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = taskId }))["result"]!;
            if (until(state) || DateTime.UtcNow > deadline)
            {
                return state;
            }

            await System.Threading.Tasks.Task.Delay(50);
        }
    }

    [Theory]
    [InlineData("allow", "The command ran.")]
    [InlineData("deny", "The command was rejected.")]
    public async Task AsksTheUserBeforeItDeniesAnOperationWhenTurnedOn(string decision, string expected)
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_ASK_USER"] = "1" };
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, environment, handshake: false);
        JsonNode created = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("CMD[npm install]", NewFolder("ask")) });
        string taskId = (string)created["result"]!["taskId"]!;

        JsonNode asking = await PollAsync(mcp, taskId, state => (string?)state["status"] == "input_required");
        Assert.Equal("input_required", (string?)asking["status"]);
        (string key, JsonNode? question) = Assert.Single(asking["inputRequests"]!.AsObject());
        Assert.Equal("elicitation/create", (string?)question!["method"]);
        Assert.Contains("run the command `npm install`", (string?)question["params"]!["message"]);
        Assert.Contains("read-only", (string?)question["params"]!["message"]);

        // An answer for a key that the task doesn't wait for changes nothing.
        await mcp.StatelessAsync("tasks/update", new JsonObject { ["taskId"] = taskId, ["inputResponses"] = new JsonObject { ["other"] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["decision"] = "allow" } } } });
        await mcp.StatelessAsync("tasks/update", new JsonObject
        {
            ["taskId"] = taskId,
            ["inputResponses"] = new JsonObject { [key] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["decision"] = decision } } },
        });

        JsonNode done = await PollAsync(mcp, taskId, state => (string?)state["status"] == "completed");
        string report = (string)done["result"]!["content"]![0]!["text"]!;
        Assert.Contains(expected, report);
        Assert.Contains(decision == "allow" ? "The user allowed an operation beyond the 'read-only' level" : "the user was asked and denied it", report);
    }

    [Fact]
    public async Task DeniesWhenTheUserDeclinesDoesNotAnswerOrIsNotAsked()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_ASK_USER"] = "1", ["GEMINI_SIDEKICK_ASK_USER_WAIT"] = "1" };
        await using (McpHarness mcp = await McpHarness.StartAsync(Modern, environment, handshake: false))
        {
            JsonNode created = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("CMD[npm install]", NewFolder("late")) });
            JsonNode done = await PollAsync(mcp, (string)created["result"]!["taskId"]!, state => (string?)state["status"] == "completed");
            string report = (string)done["result"]!["content"]![0]!["text"]!;
            Assert.Contains("The command was rejected.", report);
            Assert.Contains("got no answer", report);

            // A declined form is a denial, whatever it holds.
            environment["GEMINI_SIDEKICK_ASK_USER_WAIT"] = "60";
        }

        await using (McpHarness mcp = await McpHarness.StartAsync(Modern, environment, handshake: false))
        {
            JsonNode created = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("CMD[npm install]", NewFolder("declined")) });
            string taskId = (string)created["result"]!["taskId"]!;
            JsonNode asking = await PollAsync(mcp, taskId, state => (string?)state["status"] == "input_required");
            string key = Assert.Single(asking["inputRequests"]!.AsObject()).Key;
            await mcp.StatelessAsync("tasks/update", new JsonObject { ["taskId"] = taskId, ["inputResponses"] = new JsonObject { [key] = new JsonObject { ["action"] = "decline", ["content"] = new JsonObject { ["decision"] = "allow" } } } });
            JsonNode done = await PollAsync(mcp, taskId, state => (string?)state["status"] == "completed");
            Assert.Contains("The command was rejected.", (string)done["result"]!["content"]![0]!["text"]!);

            // A call that waits has no MCP task to carry the question.
            JsonObject waiting = Task("CMD[npm install]", NewFolder("waiting"));
            waiting["mode"] = "wait";
            JsonNode answer = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = waiting });
            Assert.Contains("The command was rejected.", (string)answer["result"]!["content"]![0]!["text"]!);
        }

        // Without the setting, nothing asks.
        await using McpHarness off = await McpHarness.StartAsync(Modern, handshake: false);
        JsonNode plain = await off.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("CMD[npm install]", NewFolder("off")) });
        JsonNode ended = await PollAsync(off, (string)plain["result"]!["taskId"]!, state => (string?)state["status"] is "completed" or "input_required");
        Assert.Equal("completed", (string?)ended["status"]);
    }

    [Fact]
    public async Task ACancelledTaskStopsWaitingForTheUser()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_ASK_USER"] = "1" };
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, environment, handshake: false);
        JsonNode created = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("CMD[npm install] SLEEP", NewFolder("cancel")) });
        string taskId = (string)created["result"]!["taskId"]!;
        await PollAsync(mcp, taskId, state => (string?)state["status"] == "input_required");
        await mcp.StatelessAsync("tasks/cancel", new JsonObject { ["taskId"] = taskId });
        JsonNode done = await PollAsync(mcp, taskId, state => (string?)state["status"] == "cancelled");
        Assert.Equal("cancelled", (string?)done["status"]);
        Assert.Null(done["inputRequests"]);
    }

    [Fact]
    public async Task UsesTheDefaultThinkingLevelForNewSessions()
    {
        var environment = new Dictionary<string, string> { ["GEMINI_SIDEKICK_DEFAULT_THINKING"] = "low" };
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, environment);
        string cwd = NewFolder("thinking");
        Assert.Contains("Thinking: low.", (await mcp.CallAsync("gemini_delegate", Task("MODE", cwd))).Text);
        JsonObject arguments = Task("MODE", cwd);
        arguments["thinking"] = "high";
        Assert.Contains("Thinking: high.", (await mcp.CallAsync("gemini_delegate", arguments)).Text);
        Assert.Contains("Default thinking level: low", (await mcp.CallAsync("gemini_status", [])).Text);
    }

    [Fact]
    public async Task ReportsThePlanAndTheModelsBeforeTheFirstTask()
    {
        await using McpHarness mcp = await McpHarness.StartAsync(Modern);
        (string status, _) = await mcp.CallAsync("gemini_status", []);
        Assert.Contains("Sign-in: OK (plan: Test Plan)", status);
        Assert.Contains("Models: gemini-fast", status);
        Assert.Contains("Thinking levels: low, high, xhigh", status);

        await using McpHarness needsSignIn = await McpHarness.StartAsync(Modern + " --require-auth");
        (string signedOut, _) = await needsSignIn.CallAsync("gemini_status", []);
        Assert.Contains("Sign-in: NOT SIGNED IN", signedOut);
    }

    [Fact]
    public async Task ShowsTheProgressOfABackgroundTask()
    {
        await using McpHarness mcp = await McpHarness.StartAsync(Modern, handshake: false);
        JsonNode created = await mcp.StatelessAsync("tools/call", new JsonObject { ["name"] = "gemini_delegate", ["arguments"] = Task("EDIT SLEEP", NewFolder("progress")) });
        string taskId = (string)created["result"]!["taskId"]!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        string? message = null;
        while (DateTime.UtcNow < deadline)
        {
            JsonNode state = await mcp.StatelessAsync("tasks/get", new JsonObject { ["taskId"] = taskId });
            message = (string?)state["result"]!["statusMessage"];
            if (message is not null && message.Contains("tool call"))
            {
                break;
            }

            await System.Threading.Tasks.Task.Delay(100);
        }

        Assert.Contains("(1 tool call so far)", message);
        await mcp.StatelessAsync("tasks/cancel", new JsonObject { ["taskId"] = taskId });
    }
}
