using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.Plugins.Shared.Acp;
using CliAntigravity;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
public sealed class CliAntigravityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aiflow-cliagy-{Guid.NewGuid():N}");

    public CliAntigravityTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose() => PluginTestPaths.DeleteDir(_tempDir);

    [Fact]
    public async Task DetectAndModelsAndLogin_ParseVersionIdentityAndEffortStrippedModels()
    {
        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                var cmd = string.Join(' ', argv.Skip(1));
                return cmd switch
                {
                    "--version" => Task.FromResult(new AgyCommandResult(0, "agy 1.6.2\n", string.Empty)),
                    "login --status" => Task.FromResult(new AgyCommandResult(0, "Signed in as alice@example.com (Google OAuth).\n", string.Empty)),
                    "models" => Task.FromResult(new AgyCommandResult(0,
                        "gemini-4-neon-low\tGemini 4 Neon Low\n"
                        + "gemini-4-neon-high  Gemini 4 Neon High\n"
                        + "claude-sonnet-4-xhigh\tClaude Sonnet 4\n",
                        string.Empty)),
                    _ => Task.FromResult(new AgyCommandResult(1, string.Empty, "unexpected")),
                };
            },
            name => name == "agy" ? "/usr/local/bin/agy" : null);

        var detect = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);
        Assert.True(detect.Installed);
        Assert.True(detect.SignedIn);
        Assert.Equal("1.6.2", detect.Version);
        Assert.Equal("alice@example.com", detect.Account);

        var models = await plugin.ModelsAsync(new CliModelsRequest(), CancellationToken.None);
        Assert.Null(models.Error);
        Assert.Equal(["gemini-4-neon", "claude-sonnet-4"], models.Models.Select(m => m.Id).ToArray());

        var login = await plugin.LoginAsync(new CliLoginRequest(), CancellationToken.None);
        Assert.True(login.Ok);
        Assert.Equal(["/usr/local/bin/agy", "login"], login.Command);
    }

    [Fact]
    public async Task PrepareSession_ProbesVersionAndStagesWorkspaceAndHandlesAgentRunCleanup()
    {
        var fakeExe = Path.Combine(_tempDir, "agy-old.exe");
        File.WriteAllText(fakeExe, "old");

        var oldPlugin = new CliAntigravityPlugin(
            (argv, _, _, _) => Task.FromResult(new AgyCommandResult(0, "agy 1.5.30\n", string.Empty)),
            _ => fakeExe);

        var oldRes = await oldPlugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s-old",
            WorkFolder = _tempDir,
            JobDir = Path.Combine(_tempDir, "job-old"),
        }, CancellationToken.None);
        Assert.Contains("1.5.31", oldRes.Error);

        var goodExe = Path.Combine(_tempDir, "agy-good.exe");
        File.WriteAllText(goodExe, "good");
        var pluginDir = Path.Combine(_tempDir, "plugin");
        Directory.CreateDirectory(Path.Combine(pluginDir, "harness", "agents"));
        File.WriteAllText(Path.Combine(pluginDir, "harness", "agents", "explorer.md"), "# explorer");
        File.WriteAllText(Path.Combine(pluginDir, "harness", "agents", "researcher.md"), "# researcher");

        var workDir = Path.Combine(_tempDir, "work");
        Directory.CreateDirectory(Path.Combine(workDir, ".agents"));
        File.WriteAllText(Path.Combine(workDir, ".agents", "mcp_config.json"),
            """{"mcpServers":{"aiflow":{"command":"old"},"aiflow-lsp":{"command":"old"},"keep":{"command":"k"}}}""");

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                var arg = argv.Count > 1 ? argv[1] : string.Empty;
                return arg switch
                {
                    "--version" => Task.FromResult(new AgyCommandResult(0, "agy 1.6.0\n", string.Empty)),
                    "--help" => Task.FromResult(new AgyCommandResult(0, "Commands:\n  acp  Run ACP server\n", string.Empty)),
                    _ => Task.FromResult(new AgyCommandResult(0, string.Empty, string.Empty)),
                };
            },
            _ => goodExe,
            isTracked: (_, _) => false,
            pluginDirOverride: pluginDir);

        var jobDir = Path.Combine(_tempDir, "job-1");
        var launch = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s1",
            WorkFolder = workDir,
            Role = "worker",
            PermissionMode = "acceptEdits",
            Model = "gemini-4-neon",
            Effort = "high",
            SystemPrompt = "RULES",
            JobDir = jobDir,
            AiflowArgv = ["dotnet", "/app/Aiflow.dll"],
            AutoApproveAiflow = true,
        }, CancellationToken.None);

        Assert.Null(launch.Error);
        Assert.Equal("adapter", launch.Harness);
        Assert.Equal(["dotnet", "/app/Aiflow.dll", "cli-adapter", "--folder", pluginDir, "--entry", "CliAntigravity.dll"], launch.AdapterArgv);
        Assert.Equal("accept-edits", launch.Mode);
        Assert.True(launch.AdapterConfig!["auto_approve_aiflow"]!.GetValue<bool>());
        Assert.Contains("<takt-instructions>", launch.Preface);
        Assert.True(File.Exists(Path.Combine(workDir, ".agents", "hooks.json")));
        Assert.True(File.Exists(Path.Combine(workDir, ".agents", "plugins", "takt-session", "mcp_config.json")));
        Assert.True(File.Exists(Path.Combine(workDir, ".agents", "agents", "explorer.md")));

        var legacyMcp = JsonNode.Parse(File.ReadAllText(Path.Combine(workDir, ".agents", "mcp_config.json")))!.AsObject();
        var legacyServers = legacyMcp["mcpServers"]!.AsObject();
        Assert.Null(legacyServers["aiflow"]);
        Assert.Null(legacyServers["aiflow-lsp"]);
        Assert.NotNull(legacyServers["keep"]);

        // Agent run removes untracked takt-session plugin and disables auto_approve_aiflow
        var runLaunch = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s2",
            WorkFolder = workDir,
            Role = "agent",
            Access = "write",
            PermissionMode = "acceptEdits",
            JobDir = Path.Combine(_tempDir, "job-2"),
            AiflowArgv = ["aiflow"],
            AutoApproveAiflow = false,
        }, CancellationToken.None);
        Assert.Null(runLaunch.Error);
        Assert.False(runLaunch.AdapterConfig!["auto_approve_aiflow"]!.GetValue<bool>());
        Assert.False(Directory.Exists(Path.Combine(workDir, ".agents", "plugins", "takt-session")));
    }

    [Fact]
    public async Task HookInAndOut_TranslateCamelCaseAndDenyAndDropPostToolContext()
    {
        var plugin = new CliAntigravityPlugin(
            (_, _, _, _) => Task.FromResult(new AgyCommandResult(0, string.Empty, string.Empty)),
            _ => null);

        var preIn = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            SessionId = "sid-1",
            PayloadJson = """{"hookEventName":"PreToolUse","conversationId":"conv-9","cwd":"/repo","toolCall":{"name":"run_command","args":{"CommandLine":"rg Foo"}}}""",
        }, CancellationToken.None);
        Assert.False(preIn.PassThrough);
        var parsed = JsonNode.Parse(preIn.CanonicalJson!)!.AsObject();
        Assert.Equal("sid-1", parsed["session_id"]!.GetValue<string>());
        Assert.Equal("conv-9", parsed["conversation_id"]!.GetValue<string>());
        Assert.Equal("Bash", parsed["tool_name"]!.GetValue<string>());
        Assert.Equal("rg Foo", parsed["tool_input"]!["command"]!.GetValue<string>());

        var nonZeroPreInv = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "prompt",
            SessionId = "sid-1",
            PayloadJson = """{"hookEventName":"PreInvocation","invocationNum":1,"lastUserInput":"hi"}""",
        }, CancellationToken.None);
        Assert.True(nonZeroPreInv.PassThrough);

        var denyOut = await plugin.HookOutAsync(new CliHookOutRequest
        {
            Event = "search-guard",
            CanonicalResultJson = """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"nope"}}""",
        }, CancellationToken.None);
        var denyObj = JsonNode.Parse(denyOut.OutputJson!)!.AsObject();
        Assert.Equal("deny", denyObj["decision"]!.GetValue<string>());
        Assert.Equal("nope", denyObj["reason"]!.GetValue<string>());

        var postOut = await plugin.HookOutAsync(new CliHookOutRequest
        {
            Event = "search-guard",
            CanonicalResultJson = """{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"note"}}""",
        }, CancellationToken.None);
        Assert.Null(postOut.OutputJson);
    }

    [Fact]
    public async Task LimitsAsync_ParsesDualGroupsNotStartedIdentityAndExitClassification()
    {
        const string usageJson = """
            {
              "status": "SUCCESS",
              "command": {
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.4, "reset_time": "2026-12-29T18:00:00Z" },
                        { "id": "gemini-week", "window": "weekly", "remaining_fraction": 1.0 }
                      ]
                    },
                    {
                      "name": "Claude and GPT models",
                      "buckets": [
                        { "id": "3p-5h", "window": "5h", "remaining_fraction": 0.25, "reset_time": "2026-12-29T19:00:00Z" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                var cmd = string.Join(' ', argv.Skip(1));
                return cmd switch
                {
                    "usage --json" => Task.FromResult(new AgyCommandResult(0, usageJson, string.Empty)),
                    "login --status" => Task.FromResult(new AgyCommandResult(0, "Signed in as user@example.com (Google OAuth)\n", string.Empty)),
                    _ => Task.FromResult(new AgyCommandResult(1, string.Empty, string.Empty)),
                };
            },
            name => name == "agy" ? "/bin/agy" : null);

        var limits = await plugin.LimitsAsync(new CliLimitsRequest(), CancellationToken.None);
        Assert.NotNull(limits);
        Assert.Equal("antigravity", limits!.Provider);
        Assert.Equal("ok", limits.State);
        Assert.True(limits.Complete);
        Assert.Equal("user@example.com", limits.AccountId);
        Assert.Equal(2, limits.Windows.Count);
        Assert.Equal("five_hour", limits.Windows[0].Key);
        Assert.Equal(60.0, limits.Windows[0].UsedPercent, 1);
        Assert.True(limits.Windows[1].NotStarted);

        Assert.NotNull(limits.AdditionalProviders);
        var tp = Assert.Single(limits.AdditionalProviders!);
        Assert.Equal("antigravity_3p", tp.Provider);
        Assert.Equal("user@example.com", tp.AccountId);
        Assert.Single(tp.Windows);
        Assert.Equal(75.0, tp.Windows[0].UsedPercent, 1);

        Assert.Equal("no_limits", CliAntigravityPlugin.ClassifyExit("Usage is not available for API key"));
        Assert.Equal("no_login", CliAntigravityPlugin.ClassifyExit("Error: not signed in"));
        Assert.Equal("unavailable", CliAntigravityPlugin.ClassifyExit("unknown command: usage"));
        Assert.Null(CliAntigravityPlugin.ClassifyExit("connection reset"));
    }

    [Fact]
    public void DefaultIsTracked_DetectsTrackedAndUntrackedFilesQuickly()
    {
        var repo = Path.Combine(_tempDir, "git-repo");
        Directory.CreateDirectory(repo);
        RunGit(repo, "init");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "hello\n");
        File.WriteAllText(Path.Combine(repo, "untracked.txt"), "world\n");
        RunGit(repo, "add", "tracked.txt");

        var watch = Stopwatch.StartNew();
        Assert.True(CliAntigravityPlugin.DefaultIsTracked(repo, "tracked.txt"));
        Assert.False(CliAntigravityPlugin.DefaultIsTracked(repo, "untracked.txt"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"DefaultIsTracked took {watch.Elapsed}");
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        Assert.True(p.WaitForExit(15000), $"git {string.Join(' ', args)} timed out");
        Assert.Equal(0, p.ExitCode);
    }

    [Theory]
    [InlineData("aiflow status", true)]
    [InlineData("aiflow doctor --json", true)]
    [InlineData("cd C:/repo; aiflow enqueue --file x.json", true)]
    [InlineData("Set-Location C:/repo; aiflow status", true)]
    [InlineData("aiflow ui --open --detach", true)]
    [InlineData("aiflow up --open", true)]
    [InlineData("takt serve my-task", true)]
    [InlineData("takt serve my-task --list", true)]
    [InlineData("takt serve my-task --stop", true)]
    [InlineData("takt serve my-task --stop --name web", true)]
    [InlineData("takt serve my-task --name web --port 5173 --wait 30", true)]
    [InlineData("takt serve my-task --name=preview --port=5173 --wait=15", true)]
    [InlineData("takt serve", false)]
    [InlineData("takt serve my-task -- npm run dev", false)]
    [InlineData("takt serve my-task --dir web", false)]
    [InlineData("takt serve my-task --dir=web", false)]
    [InlineData("takt serve my-task npm run dev", false)]
    [InlineData("aiflow approve task-1", false)]
    [InlineData("aiflow allow-path task-1", false)]
    [InlineData("aiflow down", false)]
    [InlineData("aiflow up --hub", false)]
    [InlineData("aiflow up --fore", false)]
    [InlineData("aiflow ui --open", false)]
    [InlineData("aiflow ui --detach --demo", false)]
    [InlineData("aiflow ui --detach --port=8080", false)]
    [InlineData("aiflow status | grep foo", false)]
    [InlineData("aiflow status && git push", false)]
    [InlineData("aiflow status > out.txt", false)]
    [InlineData("aiflow status $(whoami)", false)]
    [InlineData("git status", false)]
    public void AiflowCommandAllowlist_EnforcesSafeSubcommandsAndShellSafety(string cmd, bool expected)
    {
        Assert.Equal(expected, AiflowCommandAllowlist.IsAllowedCommand(cmd, "/usr/bin/aiflow"));
    }

    [Fact]
    public async Task AntigravitySessionAdapter_EndToEndProtocol_WithFakeAcpProcess()
    {
        var script = Path.Combine(_tempDir, "fake-agy-acp.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const out = (m) => process.stdout.write(JSON.stringify({ jsonrpc: "2.0", ...m }) + "\n");
            let seenMcp = null;
            let seenMode = null;
            let seenConfig = [];
            let pendingReq = new Map();
            let reqId = 100;
            const ask = (method, params) => new Promise((resolve) => {
              const id = ++reqId;
              pendingReq.set(id, resolve);
              out({ id, method, params });
            });
            rl.on("line", async (line) => {
              const m = JSON.parse(line);
              if (!m.method && m.id && pendingReq.has(m.id)) {
                pendingReq.get(m.id)(m.result);
                pendingReq.delete(m.id);
                return;
              }
              if (m.method === "initialize") {
                out({ id: m.id, result: { protocolVersion: 1, agentCapabilities: { sessionCapabilities: { resume: {} } } } });
              } else if (m.method === "session/new") {
                seenMcp = m.params.mcpServers;
                out({
                  id: m.id,
                  result: {
                    sessionId: "agy_1",
                    modes: { currentModeId: "default", availableModes: [{ id: "default" }, { id: "accept-edits" }] },
                    configOptions: [
                      { id: "model", type: "select", currentValue: "m0", options: [{ value: "m0", name: "M0" }, { value: "gemini-4-neon", name: "Gemini 4 Neon" }] },
                      { id: "thought_level", type: "select", currentValue: "medium", options: [{ value: "medium", name: "Medium" }, { value: "extra", name: "Extra" }] }
                    ]
                  }
                });
              } else if (m.method === "session/set_mode") {
                seenMode = m.params.modeId;
                out({ id: m.id, result: {} });
              } else if (m.method === "session/set_config_option") {
                seenConfig.push(m.params);
                out({ id: m.id, result: {} });
              } else if (m.method === "session/prompt") {
                const perm = await ask("session/request_permission", {
                  toolCall: { toolCallId: "t1", kind: "execute", title: "run_command", rawInput: { CommandLine: "aiflow status" } },
                  options: [{ optionId: "once1", kind: "allow_once" }, { optionId: "rej1", kind: "reject_once" }]
                });
                const elic = await ask("elicitation/create", {
                  mode: "form",
                  message: "Pick db",
                  requestedSchema: {
                    type: "object",
                    properties: {
                      db: { type: "string", oneOf: [{ const: "pg", title: "Postgres" }] },
                      db_other: { type: "string" }
                    }
                  }
                });
                out({
                  method: "session/update",
                  params: {
                    sessionId: "agy_1",
                    update: {
                      sessionUpdate: "usage_update",
                      used: 1200,
                      size: 500000,
                      _meta: { antigravity: { turnUsage: { inputTokens: 1000, cachedReadTokens: 200, outputTokens: 300, thoughtTokens: 100, totalTokens: 1500 } } }
                    }
                  }
                });
                out({
                  method: "session/update",
                  params: {
                    sessionId: "agy_1",
                    update: {
                      sessionUpdate: "agent_message_chunk",
                      messageId: "m1",
                      content: { type: "text", text: JSON.stringify({ seenMcp, seenMode, seenConfig, perm, elic }) }
                    }
                  }
                });
                out({ id: m.id, result: { stopReason: "end_turn" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new RecordingAdapterSink();
        var launch = new JsonObject
        {
            ["mode"] = "auto",
            ["model"] = "gemini-4-neon-xhigh",
            ["mcp_servers"] = new JsonArray(new JsonObject
            {
                ["name"] = "aiflow_run",
                ["command"] = "aiflow",
                ["args"] = new JsonArray("mcp"),
                ["env"] = new JsonObject { ["TOKEN"] = "abc" },
            }),
            ["adapter_config"] = new JsonObject
            {
                ["auto_approve_aiflow"] = true,
                ["aiflow_exe"] = "aiflow",
            },
        };

        var opened = await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject
            {
                ["serve_argv"] = new JsonArray("node", script),
                ["auto_approve_aiflow"] = true,
                ["aiflow_exe"] = "aiflow",
            },
            Launch = launch,
        }, sink, CancellationToken.None);

        Assert.Equal("agy_1", opened.ThreadId);
        Assert.Null(opened.MidTurn);

        var sent = await adapter.SendAsync(new AdapterSendRequest { Text = "hello", Busy = false, Source = "user" }, CancellationToken.None);
        Assert.Equal("sent", sent);

        // Wait for elicitation ask (safe `aiflow status` permission is auto-approved without asking!)
        var ask = await sink.WaitForAskAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("question", ask["kind"]!.GetValue<string>());
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = ask["id"]!.GetValue<string>(),
            AskKind = "question",
            Reply = JsonValue.Create("SQLite"),
        }, CancellationToken.None);

        var endReason = await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stop", endReason);

        var textPart = sink.Parts.Last(p => p["kind"]?.GetValue<string>() == "text");
        var report = JsonNode.Parse(textPart["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("accept-edits", report["seenMode"]!.GetValue<string>());
        Assert.Equal("once1", report["perm"]!["outcome"]!["optionId"]!.GetValue<string>());
        Assert.Equal("SQLite", report["elic"]!["content"]!["db_other"]!.GetValue<string>());
        // Verify mcp_servers[].env object was normalized to ACP array [{ name, value }]
        var envArr = report["seenMcp"]![0]!["env"]!.AsArray();
        Assert.Equal("TOKEN", envArr[0]!["name"]!.GetValue<string>());
        Assert.Equal("abc", envArr[0]!["value"]!.GetValue<string>());

        var usagePart = sink.Parts.Last(p => p["kind"]?.GetValue<string>() == "usage");
        Assert.Equal(1200, usagePart["input"]!.GetValue<long>());
        Assert.Equal(200, usagePart["output"]!.GetValue<long>());
        Assert.Equal(100, usagePart["reasoning"]!.GetValue<long>());
        Assert.Equal(200, usagePart["cache_read"]!.GetValue<long>());

        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PrepareReview_UsesPlanModeWithoutStagingWorkspaceAndMarksReviewer()
    {
        var goodExe = Path.Combine(_tempDir, "agy-review.exe");
        File.WriteAllText(goodExe, "good");
        var pluginDir = Path.Combine(_tempDir, "review-plugin");
        var workDir = Path.Combine(_tempDir, "review-work");
        Directory.CreateDirectory(workDir);
        var extraDir = Path.Combine(_tempDir, "extra-dir");
        Directory.CreateDirectory(extraDir);
        var jobDir = Path.Combine(_tempDir, "review-job");

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                var arg = argv.Count > 1 ? argv[1] : string.Empty;
                return arg switch
                {
                    "--version" => Task.FromResult(new AgyCommandResult(0, "agy 1.6.0\n", string.Empty)),
                    "--help" => Task.FromResult(new AgyCommandResult(0, "Commands:\n  acp  Run ACP server\n", string.Empty)),
                    _ => Task.FromResult(new AgyCommandResult(0, string.Empty, string.Empty)),
                };
            },
            _ => goodExe,
            isTracked: (_, _) => false,
            pluginDirOverride: pluginDir);

        var launch = await plugin.PrepareReviewAsync(new CliReviewRequest
        {
            SessionId = "rev-1",
            WorkFolder = workDir,
            Model = "gemini-4-neon",
            Effort = "high",
            SystemPrompt = "REVIEW RULES",
            JobDir = jobDir,
            AdditionalDirs = [extraDir],
            AiflowArgv = ["dotnet", "/app/Aiflow.dll"],
        }, CancellationToken.None);

        Assert.Null(launch.Error);
        Assert.Equal("adapter", launch.Harness);
        Assert.Equal("plan", launch.Mode);
        Assert.Equal("gemini-4-neon", launch.Model);
        Assert.Equal("high", launch.Effort);
        Assert.Equal(jobDir, launch.PromptDir);
        Assert.Equal(["dotnet", "/app/Aiflow.dll", "cli-adapter", "--folder", pluginDir, "--entry", "CliAntigravity.dll"], launch.AdapterArgv);
        Assert.True(launch.AdapterConfig!["reviewer"]!.GetValue<bool>());
        Assert.False(launch.AdapterConfig["auto_approve_aiflow"]!.GetValue<bool>());

        var serveArgv = launch.AdapterConfig["serve_argv"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal([goodExe, "acp", "--add-dir", jobDir, "--add-dir", extraDir], serveArgv);
        Assert.DoesNotContain("--dangerously-skip-permissions", serveArgv);

        Assert.Contains("<takt-instructions>", launch.Preface);
        Assert.Contains("REVIEW RULES", launch.Preface);
        Assert.Equal("REVIEW RULES", File.ReadAllText(Path.Combine(jobDir, "takt-rules.md")));
        // Reviewer must not modify the PR worktree by staging .agents/ files
        Assert.False(Directory.Exists(Path.Combine(workDir, ".agents")));
    }

    [Fact]
    public async Task PrepareReview_ReturnsErrorWhenMissingOrTooOld()
    {
        var missingPlugin = new CliAntigravityPlugin(
            (_, _, _, _) => Task.FromResult(new AgyCommandResult(0, string.Empty, string.Empty)),
            _ => null);
        var missingRes = await missingPlugin.PrepareReviewAsync(new CliReviewRequest(), CancellationToken.None);
        Assert.Equal("agy is not found", missingRes.Error);

        var oldExe = Path.Combine(_tempDir, "agy-review-old.exe");
        File.WriteAllText(oldExe, "old");
        var oldPlugin = new CliAntigravityPlugin(
            (_, _, _, _) => Task.FromResult(new AgyCommandResult(0, "agy 1.5.30\n", string.Empty)),
            _ => oldExe);
        var oldRes = await oldPlugin.PrepareReviewAsync(new CliReviewRequest(), CancellationToken.None);
        Assert.Contains("1.5.31", oldRes.Error);
    }

    [Theory]
    [InlineData("git diff origin/master...HEAD", true)]
    [InlineData("git --no-pager -C /repo diff --stat", true)]
    [InlineData("git log -n 5 --oneline", true)]
    [InlineData("git show HEAD:README.md", true)]
    [InlineData("git status -sb", true)]
    [InlineData("git grep -n PrepareReviewAsync dotnet/", true)]
    [InlineData("gh pr view 42", true)]
    [InlineData("gh pr diff 42 --name-only", true)]
    [InlineData("cd /repo; git diff HEAD~1", true)]
    [InlineData("git diff --output=/tmp/out.txt", false)]
    [InlineData("git diff --output /tmp/out.txt", false)]
    [InlineData("git diff --ext-diff", false)]
    [InlineData("git commit -m nope", false)]
    [InlineData("git checkout master", false)]
    [InlineData("gh pr merge 42", false)]
    [InlineData("gh pr view 42 --web", false)]
    [InlineData("gh api repos/owner/repo", false)]
    [InlineData("takt status", false)]
    [InlineData("git diff > out.txt", false)]
    [InlineData("git diff | cat", false)]
    [InlineData("git diff && rm -rf .", false)]
    [InlineData("git diff $(whoami)", false)]
    public void ReviewerCommandAllowlist_OnlyAllowsReadOnlyGitAndGhPrCommands(string command, bool expected)
    {
        var reviewerLaunch = new JsonObject
        {
            ["adapter_config"] = new JsonObject { ["reviewer"] = true },
        };
        var input = new JsonObject { ["CommandLine"] = command };

        Assert.Equal(expected, ReviewerCommandAllowlist.IsAllowed("execute", input, reviewerLaunch));
        // Non-reviewer sessions never match ReviewerCommandAllowlist
        Assert.False(ReviewerCommandAllowlist.IsAllowed("execute", input, new JsonObject()));
    }

    [Fact]
    public void ReviewerCommandAllowlist_AllowsReadAndSearchToolsButRejectsEditAndDelete()
    {
        var reviewerLaunch = new JsonObject
        {
            ["adapter_config"] = new JsonObject { ["reviewer"] = true },
        };

        Assert.True(ReviewerCommandAllowlist.IsAllowed("read", null, reviewerLaunch));
        Assert.True(ReviewerCommandAllowlist.IsAllowed("search", null, reviewerLaunch));
        Assert.False(ReviewerCommandAllowlist.IsAllowed("edit", null, reviewerLaunch));
        Assert.False(ReviewerCommandAllowlist.IsAllowed("delete", null, reviewerLaunch));
    }
}

internal sealed class RecordingAdapterSink : IAdapterSink
{
    private readonly Lock _gate = new();
    private TaskCompletionSource<JsonObject> _askTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<string> _endTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<JsonObject> Parts { get; } = [];
    public List<JsonObject> Asks { get; } = [];
    public List<JsonObject> States { get; } = [];

    public void TurnStarted(string? turnRef = null) { }

    public void Part(JsonObject partEvent)
    {
        lock (_gate)
        {
            Parts.Add((JsonObject)partEvent.DeepClone());
        }
    }

    public void Asked(JsonObject ask)
    {
        var copy = (JsonObject)ask.DeepClone();
        lock (_gate)
        {
            Asks.Add(copy);
            _askTcs.TrySetResult(copy);
        }
    }

    public void Answered(string askId, string reply) { }

    public void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null)
    {
        lock (_gate)
        {
            if (reason == "error")
            {
                _askTcs.TrySetException(new InvalidOperationException($"ACP turn ended with error: {error ?? "unknown"}"));
            }

            _endTcs.TrySetResult(reason);
        }
    }

    public void State(JsonObject patch)
    {
        lock (_gate)
        {
            States.Add((JsonObject)patch.DeepClone());
        }
    }

    public void Delivered(string text, string source) { }
    public Task<bool> FreeAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public void Reconnecting(string error) { }
    public Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<JsonObject> WaitForAskAsync(TimeSpan timeout) => _askTcs.Task.WaitAsync(timeout);

    public Task<string> WaitForTurnEndAsync(TimeSpan timeout) => _endTcs.Task.WaitAsync(timeout);

    public void ResetAsk()
    {
        lock (_gate)
        {
            _askTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
