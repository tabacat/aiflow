using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliCursor;

namespace CliPlugins.Tests;

public sealed class CliCursorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aiflow-clicursor-{Guid.NewGuid():N}");

    public CliCursorTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }

    [Fact]
    public async Task DetectModelsAndLogin_WorkAsExpected()
    {
        var plugin = new CliCursorPlugin(
            (argv, _, _, _) =>
            {
                var cmd = string.Join(' ', argv.Skip(1));
                return cmd switch
                {
                    "--version" => Task.FromResult(new CursorCommandResult(0, "cursor-agent 0.9.1\n", string.Empty)),
                    "status" => Task.FromResult(new CursorCommandResult(0, "Logged in\n", string.Empty)),
                    "models" => Task.FromResult(new CursorCommandResult(0, "claude-4-sonnet\ngpt-5\n", string.Empty)),
                    _ => Task.FromResult(new CursorCommandResult(1, string.Empty, "err")),
                };
            },
            name => name == "cursor-agent" ? "/bin/cursor-agent" : null);

        var detect = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);
        Assert.True(detect.Installed);
        Assert.True(detect.SignedIn);
        Assert.Equal("0.9.1", detect.Version);

        var models = await plugin.ModelsAsync(new CliModelsRequest(), CancellationToken.None);
        Assert.Equal(["claude-4-sonnet", "gpt-5"], models.Models.Select(m => m.Id).ToArray());

        var login = await plugin.LoginAsync(new CliLoginRequest(), CancellationToken.None);
        Assert.True(login.Ok);
        Assert.Equal(["/bin/cursor-agent", "login"], login.Command);
    }

    [Fact]
    public async Task PrepareAndCleanupSession_ManageCursorCliJsonLifecycleAndRefuseTracked()
    {
        var workDir = Path.Combine(_tempDir, "work");
        var dataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(workDir);
        var tracked = false;

        var plugin = new CliCursorPlugin(
            (_, _, _, _) => Task.FromResult(new CursorCommandResult(0, string.Empty, string.Empty)),
            name => name == "cursor-agent" ? "/bin/cursor-agent" : null,
            isTracked: (_, _) => tracked,
            pluginDirOverride: _tempDir,
            dataDirOverride: dataDir);

        var job1 = Path.Combine(_tempDir, "job-1");
        var launch1 = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s1",
            WorkFolder = workDir,
            PermissionMode = "acceptEdits",
            SystemPrompt = "CURSOR RULES",
            JobDir = job1,
            AiflowArgv = ["dotnet", "/app/Aiflow.dll"],
        }, CancellationToken.None);

        Assert.Null(launch1.Error);
        Assert.Equal("adapter", launch1.Harness);
        Assert.Contains(".cursor/cli.json", launch1.ExcludePaths!);
        var cliJsonPath = Path.Combine(workDir, ".cursor", "cli.json");
        Assert.True(File.Exists(cliJsonPath));
        Assert.Equal("CURSOR RULES", File.ReadAllText(Path.Combine(job1, "instructions.md")));

        // Second session in same cwd keeps .cursor/cli.json alive when s1 cleans up
        var job2 = Path.Combine(_tempDir, "job-2");
        var launch2 = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s2",
            WorkFolder = workDir,
            PermissionMode = "acceptEdits",
            JobDir = job2,
            AiflowArgv = ["aiflow"],
        }, CancellationToken.None);
        Assert.Null(launch2.Error);

        await plugin.CleanupSessionAsync(new CliCleanupRequest { SessionId = "s1", WorkFolder = workDir, JobDir = job1 }, CancellationToken.None);
        Assert.True(File.Exists(cliJsonPath));

        // Cleanup of last session deletes untracked .cursor/cli.json when free of user rules
        await plugin.CleanupSessionAsync(new CliCleanupRequest { SessionId = "s2", WorkFolder = workDir, JobDir = job2 }, CancellationToken.None);
        Assert.False(File.Exists(cliJsonPath));

        // Tracked .cursor/cli.json is refused outside bypassPermissions
        tracked = true;
        var refused = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s3",
            WorkFolder = workDir,
            PermissionMode = "acceptEdits",
            JobDir = Path.Combine(_tempDir, "job-3"),
        }, CancellationToken.None);
        Assert.Contains(".cursor/cli.json", refused.Error);

        // bypassPermissions skips .cursor/cli.json and adds --force
        var bypassed = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s4",
            WorkFolder = workDir,
            PermissionMode = "bypassPermissions",
            JobDir = Path.Combine(_tempDir, "job-4"),
        }, CancellationToken.None);
        Assert.Null(bypassed.Error);
        var serveArgv = bypassed.AdapterConfig!["serve_argv"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("--force", serveArgv);
    }

    [Fact]
    public async Task CursorSessionAdapter_EndToEndProtocol_HandlesExtensionsAuthSpillAndMcpEnv()
    {
        var script = Path.Combine(_tempDir, "fake-cursor-acp.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const out = (m) => process.stdout.write(JSON.stringify({ jsonrpc: "2.0", ...m }) + "\n");
            let authed = false;
            let seenMcp = null;
            let pendingReq = new Map();
            let reqId = 200;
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
                out({ id: m.id, result: { protocolVersion: 1, authMethods: [{ id: "cursor_login", name: "Cursor" }], agentCapabilities: {} } });
              } else if (m.method === "authenticate") {
                authed = m.params.methodId === "cursor_login";
                out({ id: m.id, result: {} });
              } else if (m.method === "session/new") {
                if (!authed) {
                  out({ id: m.id, error: { code: -32000, message: "Authentication required" } });
                  return;
                }
                seenMcp = m.params.mcpServers;
                out({ id: m.id, result: { sessionId: "cur_1" } });
              } else if (m.method === "session/prompt") {
                const promptText = m.params.prompt[0].text;
                out({ method: "cursor/update_todos", params: { todos: [{ id: "1", content: "Step 1", status: "in_progress" }], merge: false } });
                const qRes = await ask("cursor/ask_question", {
                  title: "DB",
                  questions: [{ id: "db", prompt: "Which?", options: [{ id: "pg", label: "Postgres" }] }]
                });
                const pRes = await ask("cursor/create_plan", {
                  name: "My Plan",
                  overview: "Do X",
                  plan: "Detailed plan",
                  todos: [{ id: "1", content: "Step 1", status: "completed" }]
                });
                out({
                  method: "session/update",
                  params: {
                    sessionId: "cur_1",
                    update: {
                      sessionUpdate: "agent_message_chunk",
                      messageId: "m1",
                      content: { type: "text", text: JSON.stringify({ promptText, seenMcp, qRes, pRes }) }
                    }
                  }
                });
                out({ id: m.id, result: { stopReason: "end_turn" } });
              }
            });
            """);

        await using var adapter = new CursorSessionAdapter();
        var sink = new RecordingAdapterSink();
        var promptDir = Path.Combine(_tempDir, "prompts");
        var launch = new JsonObject
        {
            ["preface"] = "PREFACE ",
            ["prompt_dir"] = promptDir,
            ["mcp_servers"] = new JsonArray(new JsonObject
            {
                ["name"] = "aiflow_run",
                ["command"] = "aiflow",
                ["args"] = new JsonArray("mcp"),
                ["env"] = new JsonObject { ["KEY"] = "VAL" },
            }),
        };

        var opened = await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = launch,
        }, sink, CancellationToken.None);

        Assert.Equal("cur_1", opened.ThreadId);
        Assert.Equal("never", opened.MidTurn);

        var longPrompt = new string('x', CursorSessionAdapter.InlinePrompt + 50);
        await adapter.SendAsync(new AdapterSendRequest { Text = longPrompt, Busy = false, Source = "user" }, CancellationToken.None);

        // Answer cursor/ask_question
        var qAsk = await sink.WaitForAskAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("question", qAsk["kind"]!.GetValue<string>());
        sink.ResetAsk();
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = qAsk["id"]!.GetValue<string>(),
            AskKind = "question",
            Reply = new JsonArray("Postgres"),
        }, CancellationToken.None);

        // Answer cursor/create_plan
        var pAsk = await sink.WaitForAskAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("permission", pAsk["kind"]!.GetValue<string>());
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = pAsk["id"]!.GetValue<string>(),
            AskKind = "permission",
            Reply = JsonValue.Create("once"),
        }, CancellationToken.None);

        var endReason = await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stop", endReason);

        var textPart = sink.Parts.Last(p => p["kind"]?.GetValue<string>() == "text");
        var report = JsonNode.Parse(textPart["text"]!.GetValue<string>())!.AsObject();
        var promptSent = report["promptText"]!.GetValue<string>();
        Assert.StartsWith("PREFACE Your message is in the file ", promptSent);
        Assert.Equal("answered", report["qRes"]!["outcome"]!["outcome"]!.GetValue<string>());
        Assert.Equal("accepted", report["pRes"]!["outcome"]!["outcome"]!.GetValue<string>());

        var envArr = report["seenMcp"]![0]!["env"]!.AsArray();
        Assert.Equal("KEY", envArr[0]!["name"]!.GetValue<string>());
        Assert.Equal("VAL", envArr[0]!["value"]!.GetValue<string>());

        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "plan");
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DefaultPluginDir_PointsAdapterArgvToPluginAssemblyDirectory()
    {
        var plugin = new CliCursorPlugin(
            (_, _, _, _) => Task.FromResult(new CursorCommandResult(0, "1.0.0", string.Empty)),
            name => name == "cursor-agent" ? "/bin/cursor-agent" : null,
            (_, _) => false,
            pluginDirOverride: null,
            dataDirOverride: Path.Combine(_tempDir, "data"));

        var jobDir = Path.Combine(_tempDir, "job-default-dir");
        Directory.CreateDirectory(jobDir);
        var res = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s-dir",
            WorkFolder = _tempDir,
            JobDir = jobDir,
            AiflowArgv = ["/opt/aiflow"],
        }, CancellationToken.None);

        var expectedDir = Path.GetDirectoryName(typeof(CliCursorPlugin).Assembly.Location)!;
        Assert.NotNull(res.AdapterArgv);
        var folderIdx = res.AdapterArgv!.ToList().IndexOf("--folder");
        Assert.True(folderIdx >= 0);
        Assert.Equal(expectedDir, res.AdapterArgv![folderIdx + 1]);
        Assert.True(File.Exists(Path.Combine(expectedDir, "plugin.json")));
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
        Assert.True(CliCursorPlugin.DefaultIsTracked(repo, "tracked.txt"));
        Assert.False(CliCursorPlugin.DefaultIsTracked(repo, "untracked.txt"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"DefaultIsTracked took {watch.Elapsed}");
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
        p.WaitForExit(5000);
        Assert.Equal(0, p.ExitCode);
    }
}
