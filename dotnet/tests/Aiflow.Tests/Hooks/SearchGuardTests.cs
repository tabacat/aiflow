using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Hooks;

namespace Aiflow.Tests.Hooks;

/// <summary>What the search hook refuses: the commands come from real worker sessions.</summary>
public sealed class SearchGuardRulesTests
{
    private const string Wt = "C:/repo/.claude/worktrees/a";

    private static bool Refused(string command) => SearchGuard.Offending("Bash", Bash(command)) is not null;

    private static JsonObject Bash(string command) => new() { ["command"] = command };

    private static string? Tests(string command) => SearchGuard.TestOffending("Bash", Bash(command));

    [Theory]
    [InlineData(@"git grep -n 'class EntryLink\b' -- src/Acme.Data/Entities")]
    [InlineData(@"git grep -n 'class SourceChallengeException\|class UpstreamException' -- src/Acme.Contracts")]
    [InlineData("git grep -n IImageShrinker -- src/Acme.Contracts")]
    [InlineData("git grep -n IAboutService -- src/Acme.Api")] // a folder with a dot in its name is not a file
    [InlineData("git grep -n IImageShrinker")] // no paths: the whole repository
    [InlineData("git grep -n 'Task<SourceResponse>' -- src/Acme.Sources.Abstractions")]
    [InlineData(@"git grep -ln 'ExtensionTypes\.' -- tests")]
    [InlineData("grep -n 'SourceImageDto(' -r src/Acme.Contracts")]
    [InlineData(@"grep -rn 'syncChapters\|getBrowseItem' hooks/")]
    [InlineData(@"grep -rn 'export function \(isVisible\|visible\|seesEntry\|hiddenFrom\)' .")]
    [InlineData("grep -rn 'function BrowseCard' browse")]
    [InlineData("cd frontend; grep -rn changeLanguage --include=*.ts --include=*.tsx ..")]
    [InlineData("rg -n useArcsPanel frontend/app/src")]
    [InlineData("cd " + Wt + " && git -C . grep -n sampleCh1En -- frontend/packages/api-client/src/mocks")]
    [InlineData("sed -n 1,20p a.cs; git grep -n 'class Forged' -- tests | head -3")] // the second command of the line
    public void SymbolOverADirectoryOrTheTreeIsRefused(string command) => Assert.True(Refused(command));

    [Theory]
    [InlineData(@"git grep -n '""/api/v1\|\$""/api/v1\|""api/v1/' -- 'src/Acme.Services.*' | head -5")]
    [InlineData(@"grep -rn ""name: 'Основное'\|'Основное…'"" --include=*.tsx ..")]
    [InlineData(@"git grep -n 'Релизы\|Основное\|Изменить' -- docs/screens")]
    [InlineData("grep -rn 'entry/:id' handlers/")]
    [InlineData("git grep -n 'no checks reported' -- src")]
    [InlineData("git grep -n recommendation -- docs")]
    public void LiteralStringsAreSearchedAsBefore(string command) => Assert.False(Refused(command));

    [Theory]
    [InlineData(@"git grep -n 'ExtensionTypes\.' -- tests/Acme.Services.Sources.Tests/ExtensionIndexTests.cs | head -5")]
    [InlineData("git grep -n GetBrowseImage -- src/Acme.Api/Controllers/BrowseController.cs src/Acme.Api/Program.cs")]
    [InlineData("grep -n MarkingShrinker tests/Acme.Api.Tests/Fakes.cs")] // not recursive
    [InlineData("sed -n 100,140p src/Acme.Services.Sources/SourceBrowser.cs")]
    [InlineData("cat src/Acme.Data/Entities/EntryLink.cs")]
    [InlineData("dotnet build 2>&1 | grep -n EntryLink")] // a filter of the output
    [InlineData("grep -rn EntryLink \"$CLAUDE_JOB_DIR/tmp\"")]
    [InlineData("grep -rn EntryLink /tmp/acme-check")]
    [InlineData("git log --oneline -5; git status --short")]
    [InlineData("git grep -n IImageShrinker -- src  # explore failed: the subagent returned nothing")]
    public void NamedFilesLogsAndFiltersAreNotATreeSearch(string command) => Assert.False(Refused(command));

    [Theory]
    [InlineData("git grep -n IImageShrinker -- src/Templates", true)]
    [InlineData("git grep -n IImageShrinker -- src/Temporal/", true)]
    [InlineData("grep -rn IImageShrinker $TEMPLATES", true)]
    [InlineData("(ls);git grep -n IImageShrinker -- src", true)]
    [InlineData("ls&&(git grep -n IImageShrinker -- src)", true)]
    [InlineData("ls |(grep -rn IImageShrinker)", false)]
    [InlineData("ls ||(git grep -n IImageShrinker -- src)", true)]
    [InlineData("grep -rn IImageShrinker /tmp/x", false)]
    [InlineData("grep -rn IImageShrinker C:/Users/u/AppData/Local/Temp/x", false)]
    [InlineData(@"grep -rn IImageShrinker 'C:\Users\u\AppData\Local\Temp\x'", false)]
    [InlineData("grep -rn IImageShrinker $TEMP/x", false)]
    [InlineData("grep -rn IImageShrinker ${TMP}/x", false)]
    [InlineData("grep -rn IImageShrinker $TMPDIR", false)]
    [InlineData("grep -rn IImageShrinker %TEMP%", false)]
    [InlineData("ls 2>/dev/null; git grep -n IImageShrinker -- src", true)]
    [InlineData("git grep -n IImageShrinker -- /tmp/x 2>&1", false)] // the stream number and the target are not paths
    [InlineData("ls || grep -rn IImageShrinker", true)]
    [InlineData("ls | grep -rn IImageShrinker", false)]
    [InlineData("ls |\ngrep -rn IImageShrinker", true)] // the last operator decides: the newline ends the pipe
    public void OnlyRealTemporaryFoldersAreOpenToTreeSearch(string command, bool refused) => Assert.Equal(refused, Refused(command));

    [Fact]
    public void DiskSaysWhetherAPathIsAFile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "aiflow-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tmp, "pkg.v2")); // a folder that looks like a file with an extension
        File.WriteAllText(Path.Combine(tmp, "Makefile"), string.Empty); // a file without an extension
        try
        {
            Assert.NotNull(SearchGuard.Offending("Bash", Bash("git grep -n IImageShrinker -- pkg.v2"), tmp));
            Assert.Null(SearchGuard.Offending("Bash", Bash("git grep -n IImageShrinker -- Makefile"), tmp));
            Assert.NotNull(SearchGuard.Offending("Bash", Bash("git grep -n IImageShrinker -- Makefile"))); // no disk: by its look
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void HeredocBodyAndBrokenQuotesDoNotTripTheGuard()
    {
        Assert.False(Refused("python - <<'EOF'\nimport re\ns = 'git grep -n IImageShrinker -- src'\nEOF\ngit status"));
        Assert.False(Refused("git grep -n 'IImageShrinker -- src")); // the line does not parse: let it pass
    }

    [Fact]
    public void GrepToolIsJudgedTheSameWay()
    {
        Assert.NotNull(SearchGuard.Offending("Grep", new JsonObject { ["pattern"] = "sampleCh1En", ["path"] = $"{Wt}/frontend/packages" }));
        Assert.NotNull(SearchGuard.Offending("Grep", new JsonObject { ["pattern"] = @"MarkingShrinker\(|new MarkingShrinker" }));
        Assert.Null(SearchGuard.Offending("Grep", new JsonObject { ["pattern"] = "sampleCh1En", ["path"] = $"{Wt}/frontend/app/src/mocks/data.ts" }));
        Assert.Null(SearchGuard.Offending("Grep", new JsonObject { ["pattern"] = "takes the whole series", ["path"] = $"{Wt}/frontend" }));
        Assert.Null(SearchGuard.Offending("Read", new JsonObject { ["file_path"] = "a.cs" }));
    }

    [Theory]
    [InlineData("IImageShrinker", true)]
    [InlineData("getBrowseItem", true)]
    [InlineData("class Forged", true)]
    [InlineData("export function setMockSession", true)]
    [InlineData(@"BrowseItem\b", true)]
    [InlineData("SourceImageDto(", true)]
    [InlineData("snake_case_name", true)]
    [InlineData("Task<SourceResponse>", true)]
    [InlineData("/api/v1", false)]
    [InlineData("no checks reported", false)]
    [InlineData("recommendation", false)]
    [InlineData("TODO", false)]
    [InlineData("Основное", false)]
    [InlineData("read-only", false)]
    [InlineData("x", false)]
    public void WhatLooksLikeASymbol(string pattern, bool symbol) => Assert.Equal(symbol, SearchGuard.SymbolLike(pattern));

    [Theory]
    [InlineData("timeout 15m dotnet test tests/Billing.Service.Tests -c Release --no-build --filter \"A\"")]
    [InlineData("cd .claude/worktrees/a && dotnet test")]
    [InlineData("dotnet.exe test")]
    [InlineData("pytest -k slow")]
    [InlineData("python -m pytest tests")]
    [InlineData("uv run pytest")]
    [InlineData("npm test")]
    [InlineData("CI=1 pnpm test")]
    [InlineData("npm run test:unit")]
    [InlineData("npx vitest run a.test.ts")]
    [InlineData("go test ./...")]
    [InlineData("cargo test")]
    [InlineData("./gradlew test")]
    [InlineData("timeout -k 5s 10m jest")]
    public void DirectRunnersAreFound(string command) => Assert.NotNull(Tests(command));

    [Theory]
    [InlineData("MSYS_NO_PATHCONV=1 docker run --rm -v \"$(pwd -W):/src:ro\" project-tests --filter \"A\"")]
    [InlineData("tests/docker/test.sh --filter A")]
    [InlineData("dotnet build -c Release")]
    [InlineData("dotnet format --verify-no-changes")]
    [InlineData("npm run build")]
    [InlineData("npm install")]
    [InlineData("go build ./...")]
    [InlineData("git grep -n dotnet -- ci.yml")]
    [InlineData("echo dotnet test")]
    [InlineData("cat check.log | grep -c Failed")]
    public void OtherCommandsAreNotRunners(string command) => Assert.Null(Tests(command));

    [Fact]
    public void ARunnerIsNamedByTheWholeCommandOfIt()
    {
        Assert.Equal("timeout 5m dotnet test --filter A", Tests("git status; timeout 5m dotnet test --filter A"));
        Assert.Equal("git grep -n IImageShrinker -- src", SearchGuard.Offending("Bash", Bash("git status && git grep -n IImageShrinker -- src")));
    }

    [Theory]
    [InlineData(@"Select-String -Pattern IImageShrinker -Path src\")]
    [InlineData(@"Select-String -Pattern '\bIImageShrinker\b' -Path src\*.cs")]
    [InlineData(@"sls -LiteralPath src\Acme.Api -Pattern IAboutService")]
    [InlineData(@"Select-String -Pattern FooBar -Path src\A,src\B")]
    [InlineData(@"Select-String IImageShrinker src\*.cs")]
    [InlineData(@"sls FooBar src\")]
    [InlineData(@"Get-ChildItem -Recurse | Select-String -Pattern IImageShrinker")]
    [InlineData(@"gci src\ -r | sls FooBar")]
    [InlineData(@"dir src\*.cs | Select-String FooBar")]
    [InlineData(@"git ls-files | Select-String -Pattern IImageShrinker")]
    public void PowerShellSelectStringTreeSearchIsRefused(string command)
    {
        Assert.NotNull(SearchGuard.Offending("Bash", Bash(command)));
        Assert.NotNull(SearchGuard.Offending("PowerShell", Bash(command)));
    }

    [Theory]
    [InlineData(@"Select-String -Pattern IImageShrinker -Path src\Foo\Bar.cs")]
    [InlineData(@"sls -Pattern 'no checks reported' -Path src\*.cs")]
    [InlineData(@"gh run view 123 --log | Select-String -Pattern IImageShrinker")]
    [InlineData(@"git log --oneline -5 | sls FooBar")]
    [InlineData(@"Get-ChildItem -Recurse $env:TEMP | Select-String FooBar")]
    [InlineData(@"Get-Content src\Foo\Bar.cs | Select-String FooBar")]
    public void PowerShellSelectStringSingleFileLiteralAndNonTreePipePass(string command)
    {
        Assert.Null(SearchGuard.Offending("Bash", Bash(command)));
        Assert.Null(SearchGuard.Offending("PowerShell", Bash(command)));
    }

    [Fact]
    public void CustomSearchGuardReasonReplacesFoundAndMarkPlaceholders()
    {
        var template = "custom `{found}` use aiflow-lsp or `# {mark}`";
        var reason = SearchGuard.Reason("git grep -n FooBar -- src", "aiflow", template);
        Assert.Contains("git grep -n FooBar -- src", reason);
        Assert.Contains("aiflow-lsp", reason);
        Assert.Contains(SearchGuard.Mark, reason);
        Assert.DoesNotContain("ToolSearch", reason);
    }
}

/// <summary>The search hook in a session of a task: <c>aiflow hook search-guard</c> with the guard file of the session.</summary>
public sealed class SearchGuardHookTests : HookCase
{
    private const string Search = "git grep -n IImageShrinker -- src";

    [Fact]
    public void CommandRunsAndAReminderComesWithItsOutput()
    {
        // a refusal would cost a model turn for a call that is already written: by default the command runs
        GuardOf();
        Assert.Null(Before()); // before the command the hook is silent
        var output = Specific(After());
        Assert.Equal("PostToolUse", JsonRead.Str(output["hookEventName"]));
        var text = JsonRead.Str(output["additionalContext"]);
        Assert.Contains(Search, text);
        Assert.Contains("the LSP tool yourself", text);
        Assert.Contains("ToolSearch, `select:LSP`", text);
        Assert.Contains("the subagent that the project CLAUDE.md names for code search", text);
        Assert.Contains("A search for a literal string and a search limited to named files are right", text);
    }

    [Fact]
    public void LaterRemindersAreOneLine()
    {
        GuardOf();
        var first = JsonRead.Str(Specific(After())["additionalContext"]);
        var second = JsonRead.Str(Specific(After())["additionalContext"]);
        Assert.Contains("again (2 times in this session)", second);
        Assert.True(second.Length < first.Length / 3.0);
        Assert.Equal("2", File.ReadAllText(Path.Combine(Home, "guard", $"{SessionId}.count")));
    }

    [Fact]
    public void DenyModeRefusesBeforeTheCommand()
    {
        GuardOf(mode: "deny");
        var output = Specific(Before());
        Assert.Equal(("PreToolUse", "deny"), (JsonRead.Str(output["hookEventName"]), JsonRead.Str(output["permissionDecision"])));
        var why = JsonRead.Str(output["permissionDecisionReason"]);
        Assert.Contains(Search, why);
        Assert.Contains("# explore failed: <why>", why);
        Assert.Null(After()); // and after the command it no longer reminds
    }

    [Fact]
    public void PluginExplorerIsNamedWhenTheProjectHasNone()
    {
        GuardOf(explorer: "aiflow");
        Assert.Contains("aiflow:explorer", JsonRead.Str(Specific(After())["additionalContext"]));
    }

    [Fact]
    public void SubagentSearchesAsItLikes()
    {
        foreach (var mode in new[] { "note", "deny" })
        {
            GuardOf(mode: mode);
            var agent = new JsonObject { ["agent_id"] = "agent-1", ["agent_type"] = "Explore" };
            Assert.Null(Before(agent));
            Assert.Null(After((JsonObject)agent.DeepClone()));
        }
    }

    [Fact]
    public void SessionThatIsNotATaskIsLeftAlone()
    {
        Assert.Null(After()); // the session is not in the list: an ordinary session of the user
        GuardOf();
        Assert.Null(After(new JsonObject { ["session_id"] = "another-session-0000" }));
    }

    [Fact]
    public void OtherCommandsPass()
    {
        GuardOf();
        Assert.Null(After(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "git status --short" } }));
        Assert.Null(After(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "git grep -n 'no checks reported' -- src" } }));
        Assert.Null(After(new JsonObject { ["tool_name"] = "Read", ["tool_input"] = new JsonObject { ["file_path"] = "a.cs" } }));
    }

    [Fact]
    public void ABrokenGuardFileOrPayloadGivesNoAnswer()
    {
        AiflowJson.Write(Path.Combine(Home, "guard", $"{SessionId}.json"), new JsonArray("not", "an", "object"));
        Assert.Null(After());
        Assert.Equal(string.Empty, HookText("search-guard", "not json"));
        Assert.Equal(string.Empty, HookText("search-guard", "[1, 2]"));
    }

    [Fact]
    public void DirectRunIsRefusedWithTheProjectCommand()
    {
        GuardOf(tests: "docker run --rm t {args}");
        foreach (var extra in new[] { new JsonObject(), new JsonObject { ["agent_id"] = "agent-1", ["agent_type"] = "general-purpose" } })
        {
            extra["tool_input"] = new JsonObject { ["command"] = "timeout 5m dotnet test --filter A" };
            var output = Specific(Before(extra));
            Assert.Equal("deny", JsonRead.Str(output["permissionDecision"]));
            Assert.Contains("`docker run --rm t {args}`", JsonRead.Str(output["permissionDecisionReason"]));
            Assert.Contains("in place of {args}", JsonRead.Str(output["permissionDecisionReason"]));
        }
    }

    [Fact]
    public void ProjectCommandAndOtherCommandsPass()
    {
        GuardOf(tests: "docker run --rm t {args}");
        Assert.Null(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "docker run --rm t --filter A" } }));
        Assert.Null(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "dotnet build" } }));
    }

    [Fact]
    public void PowerShellCallsAreCheckedLikeBash()
    {
        GuardOf(mode: "deny", tests: "docker run --rm t {args}");
        foreach (var command in new[] { "dotnet test", @"& C:\tools\dotnet.exe test", Search })
        {
            var extra = new JsonObject { ["tool_name"] = "PowerShell", ["tool_input"] = new JsonObject { ["command"] = command } };
            Assert.Equal("deny", JsonRead.Str(Specific(Before(extra))["permissionDecision"]));
        }
    }

    [Fact]
    public void SearchGuardOffStillGuardsTheTests()
    {
        GuardOf(mode: "off", tests: "docker run --rm t");
        var why = JsonRead.Str(Specific(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "pytest" } }))["permissionDecisionReason"]);
        Assert.Contains("at its end", why);
        Assert.Null(After()); // with off the search is not reminded
    }

    [Fact]
    public void WithoutATestCommandTestsRunAsUsual()
    {
        GuardOf();
        Assert.Null(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "dotnet test" } }));
    }

    [Theory]
    [InlineData("dotnet test")]
    [InlineData("dotnet test Server.sln {args}")]
    [InlineData("cd tests && python -m pytest {args}")]
    public void ATestCommandThatRunsTheTestsHereIsNotRefused(string tests)
    {
        // test_command "dotnet test": refusing the runner, the hook would refuse the project's own command too
        GuardOf(tests: tests);
        Assert.Null(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "dotnet test --filter A" } }));
        Assert.Null(Before(new JsonObject { ["tool_input"] = new JsonObject { ["command"] = "cd tests && python -m pytest -k a" } }));
    }

    [Fact]
    public void SessionOfARunningTaskIsListed()
    {
        var sid = Start();
        var entry = (JsonObject)((JsonArray)Task("a")["sessions"]!["planner"]!)[0]!;
        var root = JsonRead.AsString(entry["cwd"]) is { Length: > 0 } cwd ? cwd : Root;
        var expected = new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "planner",
            ["mode"] = "deny",
            ["explorer"] = "aiflow",
            ["root"] = root,
            ["cli"] = "claude",
            ["window"] = entry["window"]!.DeepClone(), // the launch window of the session: the statusline shows it
        };
        Assert.Equal([sid], Files().Keys);
        Assert.True(JsonNode.DeepEquals(expected, Files()[sid]), Files()[sid].ToJsonString());
    }

    [Fact]
    public void FinishedTaskLeavesTheList()
    {
        Start();
        Patch("a", new JsonObject { ["state"] = "merged" });
        Tick();
        Assert.Empty(Files());
    }

    [Fact]
    public void SettingChoosesTheMode()
    {
        var sid = Start();
        foreach (var (value, mode) in new (JsonNode Value, string Mode)[]
        {
            (true, "deny"), ("note", "note"), ("deny", "deny"), ("что-то", "deny"), (false, "off"), ("off", "off"),
        })
        {
            SetConfig(new JsonObject { ["search_guard"] = value.DeepClone() });
            Tick();
            Assert.Equal(mode, JsonRead.Str(Files()[sid]["mode"]));
        }
    }

    [Fact]
    public void TestCommandGoesToTheList()
    {
        var sid = Start();
        SetConfig(new JsonObject { ["test_command"] = "docker  run --rm t {args}", ["search_guard"] = "off" });
        Tick();
        Assert.Equal("docker run --rm t {args}", JsonRead.Str(Files()[sid]["test_command"]));
        Assert.Equal("off", JsonRead.Str(Files()[sid]["mode"]));
        SetConfig(new JsonObject { ["test_command"] = string.Empty });
        Tick();
        Assert.False(Files()[sid].ContainsKey("test_command"));
    }

    [Fact]
    public void OtherProjectsSessionsAreNotTouched()
    {
        Guard(new JsonObject { ["project"] = "D:/elsewhere", ["task"] = "x", ["role"] = "worker", ["explorer"] = "aiflow" },
            "uuid-of-another-project");
        Start();
        Patch("a", new JsonObject { ["state"] = "merged" });
        Tick();
        Assert.Equal(["uuid-of-another-project"], Files().Keys);
    }

    [Fact]
    public void GenericSubagentGuardBypassSkipsSearchAndReadGuardsWhileKeepingWriteFenceAndTests()
    {
        var wt = Path.Combine(Root, ".claude", "worktrees", "a");
        Guard(new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "planner",
            ["mode"] = "deny",
            ["cli"] = "antigravity",
            ["subagent_guard_bypass"] = true,
            ["thread_id"] = "main-conv-1",
            ["read_guard"] = new JsonObject { ["default_budget"] = 3, ["worker_budget"] = 6 },
            ["search_guard_reason"] = "custom `{found}` use aiflow-lsp (`# {mark}`)",
            ["root"] = wt,
            ["test_command"] = "docker run --rm t {args}",
        });

        // main session is blocked on symbol search with Antigravity-specific message
        var mainSearch = Specific(Before(new JsonObject { ["conversation_id"] = "main-conv-1", ["cwd"] = wt }));
        Assert.Equal("deny", JsonRead.Str(mainSearch["permissionDecision"]));
        Assert.Contains("aiflow-lsp", JsonRead.Str(mainSearch["permissionDecisionReason"]));

        // subagent (different conversation_id) bypasses symbol search and Read guard
        Assert.Null(Before(new JsonObject { ["conversation_id"] = "sub-conv-2", ["cwd"] = wt }));
        for (var i = 1; i <= 5; i++)
        {
            Assert.Null(Before(new JsonObject
            {
                ["conversation_id"] = "sub-conv-2",
                ["cwd"] = wt,
                ["tool_name"] = "Read",
                ["tool_input"] = new JsonObject { ["file_path"] = Path.Combine(wt, $"src/F{i}.cs") },
            }));
        }

        // WriteFence and test_command still deny the subagent
        var subWrite = Specific(Before(new JsonObject
        {
            ["conversation_id"] = "sub-conv-2",
            ["cwd"] = wt,
            ["tool_name"] = "Write",
            ["tool_input"] = new JsonObject { ["file_path"] = Path.Combine(Root, "README.md") },
        }));
        Assert.Equal("deny", JsonRead.Str(subWrite["permissionDecision"]));

        var subTest = Specific(Before(new JsonObject
        {
            ["conversation_id"] = "sub-conv-2",
            ["cwd"] = wt,
            ["tool_name"] = "Bash",
            ["tool_input"] = new JsonObject { ["command"] = "dotnet test" },
        }));
        Assert.Equal("deny", JsonRead.Str(subTest["permissionDecision"]));
    }

    [Fact]
    public void SubagentGuardThreadIdFallsBackToHostedSessionAndHandlesMissingIds()
    {
        var wt = Path.Combine(Root, ".claude", "worktrees", "a");
        Guard(new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "planner",
            ["mode"] = "deny",
            ["cli"] = "antigravity",
            ["subagent_guard_bypass"] = true,
            ["root"] = wt,
            ["test_command"] = "docker run --rm t {args}",
        });

        // without thread_id anywhere: fail open on search/Read guard, keep test_command active
        Assert.Null(Before(new JsonObject { ["conversation_id"] = "any-conv", ["cwd"] = wt }));
        Assert.Equal("deny", JsonRead.Str(Specific(Before(new JsonObject
        {
            ["conversation_id"] = "any-conv",
            ["cwd"] = wt,
            ["tool_name"] = "Bash",
            ["tool_input"] = new JsonObject { ["command"] = "dotnet test" },
        }))["permissionDecision"]));

        // once holder writes thread_id to hosted/<sid>.json, SearchGuard picks it up
        var hostedDir = Path.Combine(Home, "sessions", "hosted");
        Directory.CreateDirectory(hostedDir);
        AiflowJson.Write(Path.Combine(hostedDir, $"{SessionId}.json"), new JsonObject { ["thread_id"] = "hosted-main-1" });

        Assert.Null(Before(new JsonObject { ["conversation_id"] = "hosted-sub-2", ["cwd"] = wt }));
        Assert.Equal("deny", JsonRead.Str(Specific(Before(new JsonObject { ["conversation_id"] = "hosted-main-1", ["cwd"] = wt }))["permissionDecision"]));
        // missing conversation_id when thread_id is known -> treated as main session
        Assert.Equal("deny", JsonRead.Str(Specific(Before(new JsonObject { ["cwd"] = wt }))["permissionDecision"]));
    }

    [Fact]
    public void GenericSoftReadGuardEnforcesRoleBudgetExemptionsPaginationAndRetry()
    {
        var wt = Path.Combine(Root, ".claude", "worktrees", "a");
        Guard(new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "planner",
            ["mode"] = "deny",
            ["cli"] = "antigravity",
            ["subagent_guard_bypass"] = true,
            ["thread_id"] = "main-conv",
            ["read_guard"] = new JsonObject
            {
                ["default_budget"] = 3,
                ["worker_budget"] = 6,
                ["reason_template"] = "aiflow: `{path}` is code file #{count} (budget: {budget}). Use explorer.",
            },
            ["root"] = wt,
        });

        JsonObject? Read(string path) => Before(new JsonObject
        {
            ["conversation_id"] = "main-conv",
            ["cwd"] = wt,
            ["tool_name"] = "Read",
            ["tool_input"] = new JsonObject { ["file_path"] = path },
        });

        // docs, configs, and paths outside worktree never count or get nudged
        foreach (var exempt in new[]
        {
            "README.md", "appsettings.json", "App.csproj", ".editorconfig", "Dockerfile.dev",
            ".env.local", ".aiflow/notes.cs", Path.Combine(Root, "outside.cs"),
        })
        {
            Assert.Null(Read(exempt));
        }

        // first 3 distinct code files pass; paginated re-reads of allowed files pass
        Assert.Null(Read("src/One.cs"));
        Assert.Null(Read("src/One.cs"));
        Assert.Null(Read("src/Two.cs"));
        Assert.Null(Read("src/Three.cs"));

        // 4th distinct code file is denied once with soft nudge, then allowed on retry
        var fourth = Specific(Read("src/Four.cs"));
        Assert.Equal("deny", JsonRead.Str(fourth["permissionDecision"]));
        Assert.Contains("explorer", JsonRead.Str(fourth["permissionDecisionReason"]));
        Assert.Null(Read("src/Four.cs")); // retry escape hatch
        Assert.Null(Read("src/Four.cs")); // stays allowed on subsequent reads

        // worker role gets budget of 6 distinct code files
        var workerSid = "antigravity-worker01";
        Guard(new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "worker",
            ["mode"] = "deny",
            ["cli"] = "antigravity",
            ["subagent_guard_bypass"] = true,
            ["thread_id"] = "worker-conv",
            ["read_guard"] = new JsonObject { ["default_budget"] = 3, ["worker_budget"] = 6 },
            ["root"] = wt,
        }, workerSid);

        JsonObject? WorkerRead(string path) => Before(new JsonObject
        {
            ["session_id"] = workerSid,
            ["conversation_id"] = "worker-conv",
            ["cwd"] = wt,
            ["tool_name"] = "Read",
            ["tool_input"] = new JsonObject { ["file_path"] = path },
        });

        for (var i = 1; i <= 6; i++)
        {
            Assert.Null(WorkerRead($"src/W{i}.cs"));
        }

        Assert.Equal("deny", JsonRead.Str(Specific(WorkerRead("src/W7.cs"))["permissionDecision"]));

        // mode: off disables soft Read guard
        Guard(new JsonObject
        {
            ["project"] = Root,
            ["task"] = "a",
            ["role"] = "planner",
            ["mode"] = "off",
            ["cli"] = "antigravity",
            ["subagent_guard_bypass"] = true,
            ["thread_id"] = "main-conv",
            ["read_guard"] = new JsonObject { ["default_budget"] = 3, ["worker_budget"] = 6 },
            ["root"] = wt,
        });
        Assert.Null(Read("src/Five.cs"));
    }

    private void GuardOf(string explorer = "project", string mode = "note", string? tests = null)
    {
        var info = new JsonObject { ["project"] = Root, ["task"] = "a", ["role"] = "worker", ["mode"] = mode, ["explorer"] = explorer };
        if (tests is not null)
        {
            info["test_command"] = tests;
        }

        Guard(info);
    }

    private JsonObject? Before(JsonObject? data = null) => Call("PreToolUse", data);

    private JsonObject? After(JsonObject? data = null) => Call("PostToolUse", data);

    private JsonObject? Call(string evt, JsonObject? data)
    {
        var payload = new JsonObject
        {
            ["session_id"] = SessionId,
            ["hook_event_name"] = evt,
            ["tool_name"] = "Bash",
            ["tool_input"] = new JsonObject { ["command"] = Search },
        };
        foreach (var (key, value) in data ?? [])
        {
            payload[key] = value?.DeepClone();
        }

        return Hook("search-guard", payload);
    }

    private Dictionary<string, JsonObject> Files()
    {
        var folder = Path.Combine(Home, "guard");
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").ToDictionary(p => Path.GetFileNameWithoutExtension(p), p => (JsonObject)AiflowJson.Read(p)!)
            : [];
    }

    private string Start()
    {
        Add("a");
        Tick();
        var t = Task("a");
        ((JsonArray)t["sessions"]!["planner"]!)[0]!["session_id"] = "uuid-planner-0001";
        Store.SaveTask(t);
        Tick();
        return "uuid-planner-0001";
    }
}
