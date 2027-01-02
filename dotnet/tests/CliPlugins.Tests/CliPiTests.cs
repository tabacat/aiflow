using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliPi;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
public sealed class CliPiTests : IDisposable
{
    private readonly string _tempRoot;

    public CliPiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "aiflow-clipi-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose() => PluginTestPaths.DeleteDir(_tempRoot);

    [Fact]
    public async Task DetectAsync_ReturnsNotInstalled_WhenBinaryMissing()
    {
        var plugin = new CliPiPlugin(
            runCommand: (_, _, _, _) => throw new InvalidOperationException("Should not run command"),
            getEnv: _ => null,
            resolveExecutable: _ => null,
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var result = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);

        Assert.False(result.Installed);
        Assert.False(result.SignedIn);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task DetectAsync_DetectsSignedIn_FromAuthJson()
    {
        var agentDir = Path.Combine(_tempRoot, "agent-auth");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(
            Path.Combine(agentDir, "auth.json"),
            """{"anthropic":{"apiKey":"sk-ant-test"}}""",
            new UTF8Encoding(false));

        var plugin = new CliPiPlugin(
            runCommand: (_, args, _, _) =>
            {
                Assert.Equal(["--version"], args);
                return Task.FromResult(new PiCommandOutput(0, "pi 0.55.1\n", ""));
            },
            getEnv: key => key == "PI_CODING_AGENT_DIR" ? agentDir : null,
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var result = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);

        Assert.True(result.Installed);
        Assert.True(result.SignedIn);
        Assert.Equal("0.55.1", result.Version);
        Assert.Equal("/usr/local/bin/pi", result.Executable);
    }

    [Fact]
    public async Task DetectAsync_DetectsSignedIn_FromEnvVar()
    {
        var agentDir = Path.Combine(_tempRoot, "agent-empty-env");
        Directory.CreateDirectory(agentDir);

        var plugin = new CliPiPlugin(
            runCommand: (_, args, _, _) => Task.FromResult(new PiCommandOutput(0, "0.56.0\n", "")),
            getEnv: key => key switch
            {
                "PI_CODING_AGENT_DIR" => agentDir,
                "OPENAI_API_KEY" => "sk-test",
                _ => null,
            },
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var result = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);

        Assert.True(result.Installed);
        Assert.True(result.SignedIn);
        Assert.Equal("0.56.0", result.Version);
    }

    [Fact]
    public async Task DetectAsync_FallsBackToListModels_ForOAuthAndSignedOut()
    {
        var agentDir = Path.Combine(_tempRoot, "agent-oauth");
        Directory.CreateDirectory(agentDir);

        var signedInPlugin = new CliPiPlugin(
            runCommand: (_, args, _, _) =>
            {
                if (args.SequenceEqual(["--version"]))
                {
                    return Task.FromResult(new PiCommandOutput(0, "0.56.0\n", ""));
                }
                if (args.SequenceEqual(["--list-models"]))
                {
                    return Task.FromResult(new PiCommandOutput(0, "provider  model  context\nanthropic  claude-sonnet-4-5  200K\n", ""));
                }
                throw new InvalidOperationException("Unexpected args");
            },
            getEnv: key => key == "PI_CODING_AGENT_DIR" ? agentDir : null,
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var signedIn = await signedInPlugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);
        Assert.True(signedIn.Installed);
        Assert.True(signedIn.SignedIn);
        Assert.NotNull(signedIn.Models);
        Assert.Contains("anthropic/claude-sonnet-4-5", signedIn.Models);

        var signedOutPlugin = new CliPiPlugin(
            runCommand: (_, args, _, _) =>
            {
                if (args.SequenceEqual(["--version"]))
                {
                    return Task.FromResult(new PiCommandOutput(0, "0.56.0\n", ""));
                }
                return Task.FromResult(new PiCommandOutput(0, "provider  model  context\n", ""));
            },
            getEnv: key => key == "PI_CODING_AGENT_DIR" ? agentDir : null,
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var signedOut = await signedOutPlugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);
        Assert.True(signedOut.Installed);
        Assert.False(signedOut.SignedIn);
    }

    [Fact]
    public async Task LoginAsync_ReturnsProviderGuidanceMessage()
    {
        var plugin = new CliPiPlugin(null, _ => null, _ => "/usr/local/bin/pi", CliPluginsTests.ResolveBuiltPluginDir("CliPi"));
        var res = await plugin.LoginAsync(new CliLoginRequest(), CancellationToken.None);

        Assert.False(res.Ok);
        Assert.NotNull(res.Message);
        Assert.Contains("pi auth login <provider>", res.Message, StringComparison.Ordinal);
        Assert.Contains("/login", res.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelsAsync_ParsesProviderModelTable()
    {
        const string table = """
            provider    model                  context  max-out  thinking  images
            ----------  ---------------------  -------  -------  --------  ------
            anthropic   claude-sonnet-4-5      200K     64K      yes       yes
            openai      gpt-5.4                1M       128K     yes       yes
            google/gemini-2.5-pro              1M       64K      yes       yes
            """;

        var plugin = new CliPiPlugin(
            runCommand: (_, args, _, _) =>
            {
                Assert.Equal(["--list-models"], args);
                return Task.FromResult(new PiCommandOutput(0, table, ""));
            },
            getEnv: _ => null,
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var res = await plugin.ModelsAsync(new CliModelsRequest(), CancellationToken.None);

        Assert.Null(res.Error);
        Assert.Equal(3, res.Models.Count);
        Assert.Equal("anthropic/claude-sonnet-4-5", res.Models[0].Id);
        Assert.Equal(200_000, res.Models[0].ContextWindow);
        Assert.Equal("openai/gpt-5.4", res.Models[1].Id);
        Assert.Equal(1_000_000, res.Models[1].ContextWindow);
        Assert.Equal("google/gemini-2.5-pro", res.Models[2].Id);
    }

    [Fact]
    public async Task PrepareSessionAndReview_BuildExpectedLaunchAndIsolationConfig()
    {
        var pluginDir = CliPluginsTests.ResolveBuiltPluginDir("CliPi");
        var jobDir = Path.Combine(_tempRoot, "job");
        var promptDir = Path.Combine(_tempRoot, "prompts");
        Directory.CreateDirectory(jobDir);
        Directory.CreateDirectory(promptDir);

        var plugin = new CliPiPlugin(null, _ => null, _ => "/usr/local/bin/pi", pluginDir);

        var writeLaunch = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "sess-12345678",
            WorkFolder = _tempRoot,
            Role = "worker",
            Model = "anthropic/claude-sonnet-4-5",
            Effort = "xhigh",
            Access = "write",
            SystemPrompt = "You are a worker.",
            JobDir = jobDir,
            PromptDir = promptDir,
            AiflowExe = "/bin/aiflow",
        }, CancellationToken.None);

        Assert.Null(writeLaunch.Error);
        Assert.Equal("adapter", writeLaunch.Harness);
        Assert.Equal(["/bin/aiflow", "cli-adapter", "--folder", pluginDir, "--entry", "CliPi.dll"], writeLaunch.AdapterArgv);
        Assert.NotNull(writeLaunch.AdapterConfig);
        Assert.Equal(Path.Combine(jobDir, "pi-sessions"), writeLaunch.AdapterConfig["session_dir"]?.GetValue<string>());
        Assert.Equal("anthropic/claude-sonnet-4-5", writeLaunch.AdapterConfig["model"]?.GetValue<string>());
        Assert.Equal("xhigh", writeLaunch.AdapterConfig["effort"]?.GetValue<string>());
        Assert.Equal("write", writeLaunch.AdapterConfig["access"]?.GetValue<string>());
        Assert.False(writeLaunch.AdapterConfig["is_review"]?.GetValue<bool>());
        Assert.EndsWith("takt-hooks.js", writeLaunch.AdapterConfig["hook_extension_path"]?.GetValue<string>());
        var promptFile = writeLaunch.AdapterConfig["system_prompt_file"]?.GetValue<string>();
        Assert.NotNull(promptFile);
        Assert.True(File.Exists(promptFile));
        Assert.Equal("You are a worker.", File.ReadAllText(promptFile));

        var readLaunch = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "sess-readonly",
            WorkFolder = _tempRoot,
            Role = "planner",
            Access = "read",
            JobDir = jobDir,
            AiflowExe = "/bin/aiflow",
        }, CancellationToken.None);
        Assert.Equal("read", readLaunch.AdapterConfig?["access"]?.GetValue<string>());
        Assert.Null(readLaunch.AdapterConfig?["hook_extension_path"]);

        var reviewLaunch = await plugin.PrepareReviewAsync(new CliReviewRequest
        {
            WorkFolder = _tempRoot,
            Model = "openai/gpt-5.4",
            Effort = "high",
            SystemPrompt = "Review carefully.",
            JobDir = jobDir,
            PromptDir = promptDir,
            AiflowExe = "/bin/aiflow",
        }, CancellationToken.None);

        Assert.Null(reviewLaunch.Error);
        Assert.Equal("adapter", reviewLaunch.Harness);
        Assert.NotNull(reviewLaunch.AdapterConfig);
        Assert.Equal(Path.Combine(jobDir, "pi-review-sessions"), reviewLaunch.AdapterConfig["session_dir"]?.GetValue<string>());
        Assert.Equal("read", reviewLaunch.AdapterConfig["access"]?.GetValue<string>());
        Assert.True(reviewLaunch.AdapterConfig["is_review"]?.GetValue<bool>());
        Assert.Null(reviewLaunch.AdapterConfig["hook_extension_path"]);
        var reviewPromptFile = reviewLaunch.AdapterConfig["system_prompt_file"]?.GetValue<string>();
        Assert.NotNull(reviewPromptFile);
        Assert.True(File.Exists(reviewPromptFile));
    }

    [Fact]
    public async Task HookInAndHookOut_NormalizeToolsAndTranslateDeny()
    {
        var plugin = new CliPiPlugin(null, _ => null, _ => "/usr/local/bin/pi", CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        // Missing session_id in non-plugin mode -> pass through.
        var pass = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            PayloadJson = """{"tool_name":"read","tool_input":{"path":"a.cs"}}""",
            Plugin = false,
        }, CancellationToken.None);
        Assert.True(pass.PassThrough);

        // Normalizes Pi tool name and `path` -> `file_path`.
        var hookIn = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            SessionId = "session-12345678",
            WorkFolder = _tempRoot,
            PayloadJson = """{"tool_name":"edit","tool_input":{"path":"src/App.cs","oldText":"a","newText":"b"}}""",
        }, CancellationToken.None);
        Assert.False(hookIn.PassThrough);
        Assert.NotNull(hookIn.CanonicalJson);
        var parsedIn = JsonNode.Parse(hookIn.CanonicalJson) as JsonObject;
        Assert.NotNull(parsedIn);
        Assert.Equal("Edit", parsedIn["tool_name"]?.GetValue<string>());
        Assert.Equal("session-12345678", parsedIn["session_id"]?.GetValue<string>());
        Assert.Equal("src/App.cs", parsedIn["tool_input"]?["file_path"]?.GetValue<string>());

        Assert.Equal("Bash", CliPiPlugin.MapToolName("bash"));
        Assert.Equal("Write", CliPiPlugin.MapToolName("write"));
        Assert.Equal("Read", CliPiPlugin.MapToolName("read"));
        Assert.Equal("Grep", CliPiPlugin.MapToolName("grep"));
        Assert.Equal("Glob", CliPiPlugin.MapToolName("find"));
        Assert.Equal("Glob", CliPiPlugin.MapToolName("ls"));

        // Deny -> { block: true, reason }.
        var hookOutDeny = await plugin.HookOutAsync(new CliHookOutRequest
        {
            Event = "search-guard",
            CanonicalResultJson = """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Use explorer subagent"}}""",
        }, CancellationToken.None);
        Assert.Equal(0, hookOutDeny.ExitCode);
        Assert.NotNull(hookOutDeny.OutputJson);
        var parsedOut = JsonNode.Parse(hookOutDeny.OutputJson) as JsonObject;
        Assert.True(parsedOut?["block"]?.GetValue<bool>());
        Assert.Equal("Use explorer subagent", parsedOut?["reason"]?.GetValue<string>());

        // Allow -> null output.
        var hookOutAllow = await plugin.HookOutAsync(new CliHookOutRequest
        {
            Event = "search-guard",
            CanonicalResultJson = "",
        }, CancellationToken.None);
        Assert.Equal(0, hookOutAllow.ExitCode);
        Assert.Null(hookOutAllow.OutputJson);
    }

    [Fact]
    public async Task HarnessAndMcpInstall_WriteStampedAssetsAndMergeMcpNonDestructively()
    {
        var agentDir = Path.Combine(_tempRoot, "pi-agent");
        Directory.CreateDirectory(agentDir);

        // Seed an existing unrelated MCP server.
        var mcpPath = Path.Combine(agentDir, "mcp.json");
        File.WriteAllText(
            mcpPath,
            """
            {
              "mcpServers": {
                "custom-server": {
                  "command": "node",
                  "args": ["custom.js"]
                }
              }
            }
            """,
            new UTF8Encoding(false));

        var plugin = new CliPiPlugin(
            runCommand: null,
            getEnv: key => key == "PI_CODING_AGENT_DIR" ? agentDir : null,
            resolveExecutable: _ => "/usr/local/bin/pi",
            pluginDirOverride: CliPluginsTests.ResolveBuiltPluginDir("CliPi"));

        var statusBefore = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "pi" }, CancellationToken.None);
        Assert.False(statusBefore.Installed);
        Assert.False(statusBefore.UpToDate);

        var install = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
        {
            HarnessId = "pi",
            AiflowExe = "/opt/aiflow",
        }, CancellationToken.None);
        Assert.True(install.Ok, install.Error);
        Assert.True(File.Exists(Path.Combine(agentDir, "skills", "takt", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(agentDir, "skills", "takt", ".takt-version")));
        Assert.True(File.Exists(Path.Combine(agentDir, "extensions", "takt.js")));

        var statusAfter = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "pi" }, CancellationToken.None);
        Assert.True(statusAfter.Installed);
        Assert.True(statusAfter.UpToDate);
        Assert.Equal("1.0.2", statusAfter.InstalledVersion);

        var mcpRoot = JsonNode.Parse(File.ReadAllText(mcpPath)) as JsonObject;
        var servers = mcpRoot?["mcpServers"] as JsonObject;
        Assert.NotNull(servers);
        Assert.NotNull(servers["custom-server"]);
        Assert.Equal("/opt/aiflow", servers["takt"]?["command"]?.GetValue<string>());
        Assert.Equal("/opt/aiflow", servers["takt-lsp"]?["command"]?.GetValue<string>());

        // Simulate older installed stamp -> HarnessUpdateAsync restores up-to-date.
        File.WriteAllText(Path.Combine(agentDir, "skills", "takt", ".takt-version"), "0.9.0", new UTF8Encoding(false));
        var stale = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "pi" }, CancellationToken.None);
        Assert.True(stale.Installed);
        Assert.False(stale.UpToDate);

        var update = await plugin.HarnessUpdateAsync(new CliHarnessActionRequest
        {
            HarnessId = "pi",
            AiflowExe = "/opt/aiflow-v2",
        }, CancellationToken.None);
        Assert.True(update.Ok, update.Error);
        var updatedStatus = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "pi" }, CancellationToken.None);
        Assert.True(updatedStatus.UpToDate);

        var mcpInstall = await plugin.McpInstallAsync(new CliMcpInstallRequest
        {
            AiflowExe = "/opt/aiflow-v3",
        }, CancellationToken.None);
        Assert.True(mcpInstall.Ok, mcpInstall.Error);
        var updatedMcp = JsonNode.Parse(File.ReadAllText(mcpPath)) as JsonObject;
        Assert.Equal("/opt/aiflow-v3", updatedMcp?["mcpServers"]?["takt"]?["command"]?.GetValue<string>());
        Assert.NotNull(updatedMcp?["mcpServers"]?["custom-server"]);
    }

    [Fact]
    public async Task PiSessionAdapter_EndToEndProtocol_WithFakeRpcProcess()
    {
        var pluginDir = CliPluginsTests.ResolveBuiltPluginDir("CliPi");
        var hookExtPath = Path.Combine(pluginDir, "adapter", "takt-hooks.js");
        var promptDir = Path.Combine(_tempRoot, "prompts");
        Directory.CreateDirectory(promptDir);
        var promptFile = Path.Combine(promptDir, "pi-system-prompt.md");
        File.WriteAllText(promptFile, "You are a worker.", new UTF8Encoding(false));

        var fakeScript = WriteFakePiScript();
        var argsCaptureFile = Path.Combine(_tempRoot, "captured-args.json");
        var uiCaptureFile = Path.Combine(_tempRoot, "captured-ui.jsonl");
        var sessionDir = Path.Combine(_tempRoot, "sessions");
        var sink = new RecordingSink();

        await using var adapter = new PiSessionAdapter { AgentEndGracePeriod = TimeSpan.FromMilliseconds(50) };
        var opened = await adapter.OpenAsync(
            new AdapterOpenRequest
            {
                Cwd = _tempRoot,
                Config = new JsonObject
                {
                    ["exe"] = "node",
                    ["extra_args"] = new JsonArray(fakeScript),
                    ["session_dir"] = sessionDir,
                    ["model"] = "anthropic/claude-sonnet-4-5",
                    ["effort"] = "xhigh",
                    ["access"] = "write",
                    ["hook_extension_path"] = hookExtPath,
                    ["system_prompt_file"] = promptFile,
                },
                Env = new Dictionary<string, string>
                {
                    ["FAKE_PI_ARGS_FILE"] = argsCaptureFile,
                    ["FAKE_PI_UI_FILE"] = uiCaptureFile,
                },
            },
            sink,
            CancellationToken.None);

        Assert.Equal("pi-sess-1", opened.ThreadId);
        Assert.Equal("reported", opened.MidTurn);
        Assert.True(opened.SupportsCompact);
        Assert.True(opened.SupportsRewind);
        Assert.True(opened.SupportsContextUsage);

        // State persisted snake_case session_file from camelCase sessionFile.
        Assert.Contains(sink.States, s => s["session_file"]?.GetValue<string>() == "/tmp/pi-sess-1.jsonl");

        // Verify CLI args passed to pi --mode rpc, including write-mode `-e` hook and prompt-file offloading.
        var capturedArgs = JsonNode.Parse(File.ReadAllText(argsCaptureFile)) as JsonArray;
        Assert.NotNull(capturedArgs);
        var argList = capturedArgs.Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("--mode", argList);
        Assert.Contains("rpc", argList);
        Assert.Contains("--model", argList);
        Assert.Contains("anthropic/claude-sonnet-4-5", argList);
        Assert.Contains("--thinking", argList);
        Assert.Contains("xhigh", argList);
        Assert.Contains("-e", argList);
        Assert.Contains(hookExtPath, argList);
        Assert.Contains("--append-system-prompt", argList);
        Assert.Contains(promptFile, argList);

        // 1) Normal streaming turn: thinking, text (with U+2028 line separator), tool, assistant-only usage, turnRef.
        var sendRes = await adapter.SendAsync(new AdapterSendRequest { Text = "hello", Busy = false, Source = "panel" }, CancellationToken.None);
        Assert.Equal("sent", sendRes);
        var turn1 = await sink.WaitForTurnEndAsync(1, TimeSpan.FromSeconds(20));
        Assert.Equal("stop", turn1.Reason);
        Assert.Equal("entry-u1", turn1.TurnRef);

        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "reasoning" && p["text"]?.GetValue<string>() == "thinking step");
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "text" && (p["text"]?.GetValue<string>()?.Contains("Hello\u2028world") ?? false));
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "tool" && p["status"]?.GetValue<string>() == "done" && p["output"]?.GetValue<string>() == "file contents");

        // Assistant-only usage normalization: canonical input = pi.input (100) + pi.cacheRead (400) = 500; context = 500 + 50 = 550.
        var usageParts = sink.Parts.Where(p => p["kind"]?.GetValue<string>() == "usage").ToList();
        var usage = Assert.Single(usageParts);
        Assert.Equal(500L, usage["input"]?.GetValue<long>());
        Assert.Equal(400L, usage["cache_read"]?.GetValue<long>());
        Assert.Equal(50L, usage["cache_write"]?.GetValue<long>());
        Assert.Equal(25L, usage["output"]?.GetValue<long>());
        Assert.Equal(550L, usage["context"]?.GetValue<long>());

        // 2) Interactive extension_ui_request ("once" -> confirmed: true) + mid-turn steer (no duplicate Delivered).
        await adapter.SendAsync(new AdapterSendRequest { Text = "ask-confirm", Busy = false, Source = "panel" }, CancellationToken.None);
        var ask = await sink.WaitForAskAsync(1, TimeSpan.FromSeconds(20));
        Assert.Equal("permission", ask["kind"]?.GetValue<string>());
        Assert.Equal("ui-1", ask["id"]?.GetValue<string>());

        var steerRes = await adapter.SendAsync(new AdapterSendRequest { Text = "extra guidance", Busy = true, Source = "queue" }, CancellationToken.None);
        Assert.Equal("sent", steerRes);
        Assert.Empty(sink.DeliveredMessages);

        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = "ui-1",
            AskKind = "permission",
            Reply = JsonValue.Create("once"),
        }, CancellationToken.None);
        var turn2 = await sink.WaitForTurnEndAsync(2, TimeSpan.FromSeconds(20));
        Assert.Equal("stop", turn2.Reason);
        Assert.Contains(sink.AnsweredList, a => a.AskId == "ui-1" && a.Reply == "once");

        // 2b) Interactive extension_ui_request ("reject" -> confirmed: false).
        await adapter.SendAsync(new AdapterSendRequest { Text = "ask-confirm-2", Busy = false, Source = "panel" }, CancellationToken.None);
        var ask2 = await sink.WaitForAskAsync(2, TimeSpan.FromSeconds(20));
        Assert.Equal("ui-2", ask2["id"]?.GetValue<string>());
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = "ui-2",
            AskKind = "permission",
            Reply = JsonValue.Create("reject"),
        }, CancellationToken.None);
        var turn2b = await sink.WaitForTurnEndAsync(3, TimeSpan.FromSeconds(20));
        Assert.Equal("stop", turn2b.Reason);

        var uiLines = File.ReadAllLines(uiCaptureFile)
            .Select(l => (JsonObject)JsonNode.Parse(l)!)
            .ToList();
        Assert.Contains(uiLines, o => o["id"]?.GetValue<string>() == "ui-1" && o["confirmed"]?.GetValue<bool>() == true);
        Assert.Contains(uiLines, o => o["id"]?.GetValue<string>() == "ui-2" && o["confirmed"]?.GetValue<bool>() == false);

        // 3) Compact + ContextUsage.
        var compacted = await adapter.CompactAsync(CancellationToken.None);
        Assert.NotNull(compacted);
        Assert.Equal(1234, compacted.After);

        var ctx = await adapter.ContextUsageAsync(CancellationToken.None);
        Assert.NotNull(ctx);
        Assert.Equal("context", ctx["kind"]?.GetValue<string>());
        Assert.Equal("context", ctx["id"]?.GetValue<string>());
        Assert.Equal(4200L, ctx["used"]?.GetValue<long>());
        Assert.Equal(200_000L, ctx["window"]?.GetValue<long>());
        Assert.NotNull(ctx["categories"] as JsonArray);

        // 4) Rewind (unknown ref -> false, known ref -> fork + get_state refresh).
        var rewoundMiss = await adapter.RewindAsync(new AdapterRewindRequest { ThreadId = "pi-sess-1", Ref = "unknown" }, CancellationToken.None);
        Assert.NotNull(rewoundMiss);
        Assert.False(rewoundMiss.Rewound);

        var rewoundHit = await adapter.RewindAsync(new AdapterRewindRequest { ThreadId = "pi-sess-1", Ref = "entry-u1" }, CancellationToken.None);
        Assert.NotNull(rewoundHit);
        Assert.True(rewoundHit.Rewound);
        Assert.Equal("pi-sess-2", rewoundHit.ThreadId);
        Assert.Contains(sink.States, s => s["session_file"]?.GetValue<string>() == "/tmp/pi-sess-2.jsonl");

        // 5) Rate-limit error turn.
        await adapter.SendAsync(new AdapterSendRequest { Text = "rate-limit", Busy = false, Source = "panel" }, CancellationToken.None);
        var turn3 = await sink.WaitForTurnEndAsync(4, TimeSpan.FromSeconds(20));
        Assert.Equal("error", turn3.Reason);
        Assert.NotNull(turn3.Limit);

        // 6) Interrupt (abort).
        var startsBeforeHang = sink.TurnStartCount;
        await adapter.SendAsync(new AdapterSendRequest { Text = "hang", Busy = false, Source = "panel" }, CancellationToken.None);
        await PluginTestPaths.WaitUntilAsync(() => sink.TurnStartCount > startsBeforeHang, TimeSpan.FromSeconds(15), "Timed out waiting for hang turn to start.");
        await adapter.InterruptAsync(CancellationToken.None);
        var turn4 = await sink.WaitForTurnEndAsync(5, TimeSpan.FromSeconds(20));
        Assert.Equal("interrupted", turn4.Reason);

        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PiSessionAdapter_ResumeAndReadOnlyReviewAndCrashHandling()
    {
        var fakeScript = WriteFakePiScript();
        var argsCaptureFile = Path.Combine(_tempRoot, "review-args.json");
        var sink = new RecordingSink();

        await using var adapter = new PiSessionAdapter();
        var opened = await adapter.OpenAsync(
            new AdapterOpenRequest
            {
                ThreadId = "old-thread",
                Cwd = _tempRoot,
                AdapterState = new JsonObject { ["session_file"] = "/tmp/existing-session.jsonl" },
                Config = new JsonObject
                {
                    ["exe"] = "node",
                    ["extra_args"] = new JsonArray(fakeScript),
                    ["access"] = "read",
                    ["is_review"] = true,
                },
                Env = new Dictionary<string, string>
                {
                    ["FAKE_PI_ARGS_FILE"] = argsCaptureFile,
                },
            },
            sink,
            CancellationToken.None);

        Assert.Equal("pi-sess-1", opened.ThreadId);

        var capturedArgs = (JsonNode.Parse(File.ReadAllText(argsCaptureFile)) as JsonArray)!
            .Select(a => a!.GetValue<string>())
            .ToList();
        Assert.Contains("--session", capturedArgs);
        Assert.Contains("/tmp/existing-session.jsonl", capturedArgs);
        Assert.Contains("--tools", capturedArgs);
        Assert.Contains("read,grep,find,ls", capturedArgs);
        Assert.Contains("--no-extensions", capturedArgs);
        Assert.Contains("--no-skills", capturedArgs);
        Assert.Contains("--no-prompt-templates", capturedArgs);
        Assert.Contains("--no-themes", capturedArgs);
        Assert.Contains("--no-approve", capturedArgs);
        Assert.DoesNotContain("-e", capturedArgs);

        // Crash mid-turn -> TurnEnded("error", ...).
        await adapter.SendAsync(new AdapterSendRequest { Text = "crash", Busy = false, Source = "panel" }, CancellationToken.None);
        var crashTurn = await sink.WaitForTurnEndAsync(1, TimeSpan.FromSeconds(20));
        Assert.Equal("error", crashTurn.Reason);
        Assert.Contains("exited unexpectedly", crashTurn.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private string WriteFakePiScript()
    {
        var path = Path.Combine(_tempRoot, "fake-pi.mjs");
        const string script = """
            import fs from "node:fs";
            import readline from "node:readline";

            const argsFile = process.env.FAKE_PI_ARGS_FILE;
            const uiFile = process.env.FAKE_PI_UI_FILE;
            if (argsFile) {
              fs.writeFileSync(argsFile, JSON.stringify(process.argv.slice(2)), "utf8");
            }

            let sessionId = "pi-sess-1";
            let sessionFile = "/tmp/pi-sess-1.jsonl";
            let forkMessages = [];
            let waitingConfirm = false;

            function send(obj) {
              process.stdout.write(JSON.stringify(obj) + "\n");
            }

            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              const id = msg.id;

              if (msg.type === "get_state") {
                send({
                  id,
                  type: "response",
                  command: "get_state",
                  success: true,
                  data: { sessionId, sessionFile, isStreaming: false }
                });
                return;
              }

              if (msg.type === "get_fork_messages") {
                send({
                  id,
                  type: "response",
                  command: "get_fork_messages",
                  success: true,
                  data: forkMessages
                });
                return;
              }

              if (msg.type === "fork") {
                sessionId = "pi-sess-2";
                sessionFile = "/tmp/pi-sess-2.jsonl";
                send({ id, type: "response", command: "fork", success: true, data: { text: "hello" } });
                return;
              }

              if (msg.type === "compact") {
                send({ type: "compaction_start" });
                send({ type: "compaction_end" });
                send({
                  id,
                  type: "response",
                  command: "compact",
                  success: true,
                  data: { summary: "compacted", estimatedTokensAfter: 1234 }
                });
                return;
              }

              if (msg.type === "get_session_stats") {
                send({
                  id,
                  type: "response",
                  command: "get_session_stats",
                  success: true,
                  data: {
                    tokens: { input: 1000, output: 200, cacheRead: 3000, cacheWrite: 0, total: 4200 },
                    contextUsage: { tokens: 4200, contextWindow: 200000 }
                  }
                });
                return;
              }

              if (msg.type === "steer") {
                send({ id, type: "response", command: "steer", success: true, data: {} });
                return;
              }

              if (msg.type === "abort") {
                send({ id, type: "response", command: "abort", success: true, data: {} });
                send({ type: "message_end", message: { role: "assistant", stopReason: "aborted" } });
                send({ type: "agent_end" });
                send({ type: "agent_settled" });
                return;
              }

              if (msg.type === "extension_ui_response") {
                if (uiFile) {
                  fs.appendFileSync(uiFile, JSON.stringify(msg) + "\n", "utf8");
                }
                if (waitingConfirm) {
                  waitingConfirm = false;
                  send({ type: "message_end", message: { role: "assistant", stopReason: "stop" } });
                  send({ type: "agent_end" });
                  send({ type: "agent_settled" });
                }
                return;
              }

              if (msg.type === "prompt") {
                send({ id, type: "response", command: "prompt", success: true, data: {} });
                const text = msg.message || "";
                forkMessages.push({ entryId: "entry-u" + (forkMessages.length + 1), text });

                if (text === "crash") {
                  send({ type: "agent_start" });
                  process.stderr.write("fatal boom\n");
                  process.exit(42);
                  return;
                }

                if (text === "hang") {
                  send({ type: "agent_start" });
                  send({ type: "turn_start" });
                  return;
                }

                if (text === "ask-confirm" || text === "ask-confirm-2") {
                  waitingConfirm = true;
                  send({ type: "agent_start" });
                  send({ type: "turn_start" });
                  send({
                    type: "extension_ui_request",
                    id: text === "ask-confirm" ? "ui-1" : "ui-2",
                    method: "confirm",
                    title: "Run command",
                    message: "Allow running tests?"
                  });
                  return;
                }

                if (text === "rate-limit") {
                  send({ type: "agent_start" });
                  send({
                    type: "message_end",
                    message: {
                      role: "assistant",
                      stopReason: "error",
                      errorMessage: "HTTP 429 rate limit exceeded"
                    }
                  });
                  send({ type: "agent_end" });
                  send({ type: "agent_settled" });
                  return;
                }

                send({ type: "agent_start" });
                send({ type: "turn_start" });
                send({ type: "message_end", message: { role: "user", content: text } });
                send({ type: "message_update", assistantMessageEvent: { type: "thinking_start" } });
                send({ type: "message_update", assistantMessageEvent: { type: "thinking_delta", delta: "thinking step" } });
                send({ type: "message_update", assistantMessageEvent: { type: "thinking_end" } });
                send({ type: "tool_execution_start", toolCallId: "tc-1", toolName: "read", args: { path: "a.txt" } });
                send({ type: "tool_execution_update", toolCallId: "tc-1", toolName: "read", partialResult: "file " });
                send({ type: "tool_execution_end", toolCallId: "tc-1", toolName: "read", result: { content: [{ type: "text", text: "file contents" }] }, isError: false });
                send({ type: "message_update", assistantMessageEvent: { type: "text_start" } });
                send({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "Hello\u2028world" } });
                send({ type: "message_update", assistantMessageEvent: { type: "text_end" } });
                send({
                  type: "message_end",
                  message: {
                    role: "assistant",
                    stopReason: "stop",
                    usage: { input: 100, output: 25, cacheRead: 400, cacheWrite: 50, reasoning: 10, cost: { total: 0.01 } }
                  }
                });
                send({ type: "agent_end" });
                send({ type: "agent_settled" });
              }
            });
            """;
        File.WriteAllText(path, script, new UTF8Encoding(false));
        return path;
    }

    private sealed record TurnEndRecord(string Reason, string? Error, JsonObject? Limit, string? TurnRef);

    private sealed class RecordingSink : IAdapterSink
    {
        public ConcurrentQueue<JsonObject> Parts { get; } = new();
        public ConcurrentQueue<JsonObject> States { get; } = new();
        public ConcurrentQueue<JsonObject> Asks { get; } = new();
        public ConcurrentQueue<(string AskId, string Reply)> AnsweredList { get; } = new();
        public ConcurrentQueue<(string Text, string Source)> DeliveredMessages { get; } = new();
        private readonly List<TurnEndRecord> _turnEnds = [];
        private readonly Lock _lock = new();
        private int _turnStartCount;

        public int TurnStartCount => Volatile.Read(ref _turnStartCount);

        public void TurnStarted(string? turnRef = null) => Interlocked.Increment(ref _turnStartCount);
        public void Part(JsonObject partEvent) => Parts.Enqueue((JsonObject)partEvent.DeepClone());
        public void Asked(JsonObject ask) => Asks.Enqueue((JsonObject)ask.DeepClone());
        public void Answered(string askId, string reply) => AnsweredList.Enqueue((askId, reply));
        public void State(JsonObject patch) => States.Enqueue((JsonObject)patch.DeepClone());
        public void Delivered(string text, string source) => DeliveredMessages.Enqueue((text, source));
        public Task<bool> FreeAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Reconnecting(string error) { }
        public Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null)
        {
            lock (_lock)
            {
                _turnEnds.Add(new TurnEndRecord(reason, error, limit is not null ? (JsonObject)limit.DeepClone() : null, turnRef));
            }
        }

        public async Task<TurnEndRecord> WaitForTurnEndAsync(int count, TimeSpan timeout)
        {
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < timeout)
            {
                lock (_lock)
                {
                    if (_turnEnds.Count >= count)
                    {
                        return _turnEnds[count - 1];
                    }
                }
                await Task.Delay(15);
            }
            throw new TimeoutException($"Timed out waiting for turn end #{count}.");
        }

        public async Task<JsonObject> WaitForAskAsync(int count, TimeSpan timeout)
        {
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < timeout)
            {
                var snapshot = Asks.ToArray();
                if (snapshot.Length >= count)
                {
                    return snapshot[count - 1];
                }
                await Task.Delay(15);
            }
            throw new TimeoutException($"Timed out waiting for ask #{count}.");
        }
    }
}
