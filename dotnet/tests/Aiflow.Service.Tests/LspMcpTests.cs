using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Lsp;
using Aiflow.Testing;

namespace Aiflow.Service.Tests;

/// <summary>Protocol and pool tests for <c>aiflow lsp-mcp</c> using an in-process fake stdio LSP server.</summary>
public sealed class LspMcpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aiflow-lsp-").FullName;

    public void Dispose() => TempDirs.Delete(_root);

    [Fact]
    public void Monorepo_root_resolution_picks_highest_sln_for_csharp_and_nearest_tsconfig_for_ts_within_cwd()
    {
        var dotnetDir = Directory.CreateDirectory(Path.Combine(_root, "dotnet")).FullName;
        var projDir = Directory.CreateDirectory(Path.Combine(dotnetDir, "src", "App")).FullName;
        File.WriteAllText(Path.Combine(dotnetDir, "App.slnx"), "");
        File.WriteAllText(Path.Combine(projDir, "App.csproj"), "");
        var csFile = Path.Combine(projDir, "Program.cs");
        File.WriteAllText(csFile, "class Program {}");

        var panelDir = Directory.CreateDirectory(Path.Combine(_root, "panel")).FullName;
        var nestedTs = Directory.CreateDirectory(Path.Combine(panelDir, "src", "ui")).FullName;
        File.WriteAllText(Path.Combine(_root, "package.json"), "{}");
        File.WriteAllText(Path.Combine(panelDir, "tsconfig.json"), "{}");
        var tsFile = Path.Combine(nestedTs, "view.ts");
        File.WriteAllText(tsFile, "export const x = 1;");

        var builtIn = LspConfig.BuiltIn();
        Assert.Equal(dotnetDir, LspConfig.ResolveRoot(csFile, _root, builtIn["csharp"]));
        Assert.Equal(panelDir, LspConfig.ResolveRoot(tsFile, _root, builtIn["typescript"]));

        // Must never escape above --cwd even if a marker exists in parent directory
        var subCwd = Directory.CreateDirectory(Path.Combine(_root, "isolated")).FullName;
        var isoFile = Path.Combine(subCwd, "a.ts");
        File.WriteAllText(isoFile, "const a = 1;");
        Assert.Equal(subCwd, LspConfig.ResolveRoot(isoFile, subCwd, builtIn["typescript"]));

        // When queried with an absolute path outside --cwd (e.g. plugin-only mode), resolves from file's directory up to git root
        var pluginDir = Directory.CreateDirectory(Path.Combine(_root, "plugin-home")).FullName;
        Assert.Equal(dotnetDir, LspConfig.ResolveRoot(csFile, pluginDir, builtIn["csharp"]));
    }

    [Fact]
    public void Config_overrides_merge_home_and_project_lsp_json()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var cwd = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        File.WriteAllText(Path.Combine(home, "lsp.json"), """
            {
              "servers": {
                "python": { "disabled": true },
                "zig": { "extensions": [".zig"], "command": ["zls"], "rootMarkers": ["build.zig"] }
              }
            }
            """);
        Directory.CreateDirectory(Path.Combine(cwd, ".aiflow"));
        File.WriteAllText(Path.Combine(cwd, ".aiflow", "lsp.json"), """
            {
              "servers": {
                "typescript": { "command": ["custom-ts-lsp", "--stdio"] }
              }
            }
            """);

        var cfg = LspConfig.Load(cwd, home, name => name == "custom-ts-lsp" ? "/bin/custom-ts-lsp" : null);

        Assert.Null(cfg.ForFile(Path.Combine(cwd, "a.py"))); // disabled
        var zig = cfg.ForFile(Path.Combine(cwd, "main.zig"));
        Assert.NotNull(zig);
        Assert.Equal("zig", zig.Id);
        var ts = cfg.ForFile(Path.Combine(cwd, "a.ts"));
        Assert.NotNull(ts);
        Assert.Equal(["/bin/custom-ts-lsp", "--stdio"], cfg.ResolveCommand(ts));
    }

    [Fact]
    public void Fuzzy_symbol_lookup_matches_whole_word_within_line_plus_minus_two()
    {
        string[] lines =
        [
            "const helperFoo = 1;",
            "function helper() {",
            "  return helperFoo + helper();",
            "}",
        ];

        // Searching near line 0 (1-based line 1) for "helper" prefers whole-word match on line 1 over substring "helperFoo" on line 0
        Assert.True(LspMcpServer.TryFindSymbol(lines, 0, "helper", out var foundLine, out var foundCol));
        Assert.Equal(1, foundLine);
        Assert.Equal(9, foundCol);
    }

    [Fact]
    public void Percent_encoded_windows_drive_uri_decodes_without_leading_slash()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(@"c:\repo\panel\src\main.ts", LspClient.UriToPath("file:///c%3A/repo/panel/src/main.ts"));
    }

    [Fact]
    public void Plugin_flag_with_aiflow_session_steps_aside_with_zero_tools_and_spawns_nothing()
    {
        var started = 0;
        var cfg = FakeConfig();
        using var pool = new LspPool(cfg, launcher: (_, _) => { started++; throw new InvalidOperationException("should not spawn"); });
        using var server = new LspMcpServer(_root, plugin: true, env: k => k == "AIFLOW_SESSION" ? "antigravity-123" : null, config: cfg, pool: pool);

        var responses = RunMcpSession(server,
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject() },
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list" },
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = LspMcp.Definition, ["arguments"] = new JsonObject { ["file"] = "a.cs", ["line"] = 1 } },
            });

        Assert.Empty(responses[1]["result"]!["tools"]!.AsArray());
        Assert.True(JsonRead.Truthy(responses[2]["result"]!["isError"]));
        Assert.Contains("takt-lsp", JsonRead.Str(responses[2]["result"]!["content"]![0]!["text"]), StringComparison.Ordinal);
        Assert.Equal(0, started);
    }

    [Fact]
    public void Missing_language_server_returns_concise_fallback_hint_without_crashing()
    {
        var file = Path.Combine(_root, "app.ts");
        File.WriteAllText(file, "export const x = 1;\n");
        var cfg = new LspConfig(LspConfig.BuiltIn(), which: _ => null);
        using var server = new LspMcpServer(_root, plugin: false, env: _ => null, config: cfg);

        var responses = RunMcpSession(server,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Definition,
                    ["arguments"] = new JsonObject { ["file"] = "app.ts", ["line"] = 1 },
                },
            });

        var text = JsonRead.Str(responses[0]["result"]!["content"]![0]!["text"]);
        Assert.Contains("ast-grep", text, StringComparison.OrdinalIgnoreCase);
        Assert.False(JsonRead.Truthy(responses[0]["result"]!["isError"]));
    }

    [Fact]
    public async Task Full_lsp_lifecycle_handles_utf8_framing_server_requests_didchange_diagnostics_and_cleanup()
    {
        var file = Path.Combine(_root, "demo.cs");
        File.WriteAllText(file, "// Привет мир 🚀\npublic class Greeter { public void Hello() {} }\n");
        var fake = new FakeLspServer(file, supportsPullDiagnostics: false);

        var cfg = FakeConfig();
        using var pool = new LspPool(cfg, launcher: (_, root) => fake.Connect(root));
        using var server = new LspMcpServer(_root, plugin: false, env: _ => null, config: cfg, pool: pool);

        var responses = RunMcpSession(server,
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" },
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Definition,
                    ["arguments"] = new JsonObject { ["file"] = "demo.cs", ["line"] = 2, ["symbol"] = "Hello" },
                },
            },
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Hover,
                    ["arguments"] = new JsonObject { ["file"] = "demo.cs", ["line"] = 2, ["symbol"] = "Greeter" },
                },
            },
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 4,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Diagnostics,
                    ["arguments"] = new JsonObject { ["file"] = "demo.cs", ["severity"] = "error" },
                },
            });

        Assert.Equal(LspMcp.Tools, responses[0]["result"]!["tools"]!.AsArray().Select(t => JsonRead.Str(t!["name"])));
        Assert.Contains("demo.cs:2:", JsonRead.Str(responses[1]["result"]!["content"]![0]!["text"]));
        Assert.Contains("Привет 🚀", JsonRead.Str(responses[2]["result"]!["content"]![0]!["text"]));
        var diagText = JsonRead.Str(responses[3]["result"]!["content"]![0]!["text"]);
        Assert.Contains("[error] demo.cs:2:1", diagText);
        Assert.DoesNotContain("[warning]", diagText);

        // Server-to-client requests were answered
        await fake.ServerRequestsAnswered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fake.AnsweredWorkspaceConfig);
        Assert.True(fake.AnsweredRegisterCapability);
        Assert.True(fake.AnsweredProgressCreate);
        Assert.Equal(1, fake.DidOpenCount);

        // Modify file and query again -> didChange must be sent
        File.WriteAllText(file, "// Привет мир 🚀 updated!\npublic class Greeter { public void Hello() {} }\n");
        var second = RunMcpSession(server,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 5,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Symbols,
                    ["arguments"] = new JsonObject { ["file"] = "demo.cs" },
                },
            });
        Assert.Equal(1, fake.DidChangeCount);
        Assert.Contains("Class Greeter", JsonRead.Str(second[0]["result"]!["content"]![0]!["text"]));

        // Disposing pool shuts down the fake LSP cleanly
        await pool.DisposeAsync();
        Assert.True(fake.ShutdownReceived);
    }

    [Fact]
    public void Pull_diagnostics_are_used_when_server_advertises_diagnostic_provider()
    {
        var file = Path.Combine(_root, "pull.cs");
        File.WriteAllText(file, "class PullTest {}\n");
        var fake = new FakeLspServer(file, supportsPullDiagnostics: true);

        var cfg = FakeConfig();
        using var pool = new LspPool(cfg, launcher: (_, root) => fake.Connect(root));
        using var server = new LspMcpServer(_root, plugin: false, env: _ => null, config: cfg, pool: pool);

        var responses = RunMcpSession(server,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = LspMcp.Diagnostics,
                    ["arguments"] = new JsonObject { ["file"] = "pull.cs" },
                },
            });

        var diagText = JsonRead.Str(responses[0]["result"]!["content"]![0]!["text"]);
        Assert.False(
            JsonRead.Truthy(responses[0]["result"]!["isError"]),
            $"MCP tools/call returned error: {diagText} (fake server error: {fake.ServerError})");
        Assert.Null(fake.ServerError);
        Assert.True(fake.PullDiagnosticsCalled, $"Expected pull diagnostics to be called. Response text: {diagText}");
        Assert.Contains("CS0168", diagText);
    }

    [Fact]
    public async Task Plugin_mode_uses_mcp_roots_list_to_resolve_relative_paths_from_workspace()
    {
        var pluginDir = Directory.CreateDirectory(Path.Combine(_root, "plugin-dir")).FullName;
        var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "user-workspace")).FullName;
        var file = Path.Combine(workspaceDir, "demo.cs");
        File.WriteAllText(file, "public class Greeter { public void Hello() {} }\n");
        var fake = new FakeLspServer(file, supportsPullDiagnostics: false);

        var cfg = FakeConfig();
        using var pool = new LspPool(cfg, launcher: (_, root) => fake.Connect(root));
        using var server = new LspMcpServer(pluginDir, plugin: true, env: _ => null, config: cfg, pool: pool, explicitCwd: false);

        using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);
        var rootsReqId = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var defRespTask = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = new StreamWriter(pipeServer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        using var writer = new CallbackTextWriter(line =>
        {
            if (AiflowJson.Parse(line) is not JsonObject obj)
            {
                return;
            }

            if (JsonRead.AsString(obj["method"]) == "roots/list" && obj["id"] is { } reqId)
            {
                rootsReqId.TrySetResult(reqId.DeepClone());
                return;
            }

            if (JsonRead.Int(obj["id"]) == 2)
            {
                defRespTask.TrySetResult(obj);
            }
        });

        var serveTask = Task.Factory.StartNew(
            () => server.Serve(pipeClient, writer),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        _ = serveTask.ContinueWith(
            t =>
            {
                Exception ex = t.Exception is not null ? t.Exception : new InvalidOperationException("LspMcpServer.Serve exited before sending roots/list or definition response.");
                rootsReqId.TrySetException(ex);
                defRespTask.TrySetException(ex);
            },
            TaskContinuationOptions.ExecuteSynchronously);
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject { ["capabilities"] = new JsonObject { ["roots"] = new JsonObject() } },
        }));

        var reqId = await rootsReqId.Task.WaitAsync(TimeSpan.FromSeconds(30));
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reqId,
            ["result"] = new JsonObject
            {
                ["roots"] = new JsonArray(new JsonObject
                {
                    ["uri"] = LspClient.PathToUri(workspaceDir),
                    ["name"] = "user-workspace",
                }),
            },
        }));
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = LspMcp.Definition,
                ["arguments"] = new JsonObject { ["file"] = "demo.cs", ["line"] = 1, ["symbol"] = "Hello" },
            },
        }));

        var defResp = await defRespTask.Task.WaitAsync(TimeSpan.FromSeconds(30));
        sw.Dispose();
        pipeServer.Dispose();
        await serveTask.WaitAsync(TimeSpan.FromSeconds(15));

        var text = JsonRead.Str(defResp["result"]!["content"]![0]!["text"]);
        Assert.StartsWith("demo.cs:2:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("..", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Malformed_roots_list_reply_does_not_break_subsequent_tool_calls()
    {
        var file = Path.Combine(_root, "demo.cs");
        File.WriteAllText(file, "public class Greeter { public void Hello() {} }\n");
        var fake = new FakeLspServer(file, supportsPullDiagnostics: false);

        var cfg = FakeConfig();
        using var pool = new LspPool(cfg, launcher: (_, root) => fake.Connect(root));
        using var server = new LspMcpServer(_root, plugin: true, env: _ => null, config: cfg, pool: pool, explicitCwd: false);

        using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);
        var rootsReqId = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var defRespTask = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = new StreamWriter(pipeServer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        using var writer = new CallbackTextWriter(line =>
        {
            if (AiflowJson.Parse(line) is not JsonObject obj)
            {
                return;
            }

            if (JsonRead.AsString(obj["method"]) == "roots/list" && obj["id"] is { } reqId)
            {
                rootsReqId.TrySetResult(reqId.DeepClone());
                return;
            }

            if (JsonRead.Int(obj["id"]) == 2)
            {
                defRespTask.TrySetResult(obj);
            }
        });

        var serveTask = Task.Factory.StartNew(
            () => server.Serve(pipeClient, writer),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        _ = serveTask.ContinueWith(
            t =>
            {
                Exception ex = t.Exception is not null ? t.Exception : new InvalidOperationException("LspMcpServer.Serve exited before sending roots/list or definition response.");
                rootsReqId.TrySetException(ex);
                defRespTask.TrySetException(ex);
            },
            TaskContinuationOptions.ExecuteSynchronously);
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject { ["capabilities"] = new JsonObject { ["roots"] = new JsonObject() } },
        }));

        var reqId = await rootsReqId.Task.WaitAsync(TimeSpan.FromSeconds(30));
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reqId,
            ["result"] = new JsonArray(), // malformed: non-object result
        }));
        sw.WriteLine(AiflowJson.Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = LspMcp.Definition,
                ["arguments"] = new JsonObject { ["file"] = "demo.cs", ["line"] = 1, ["symbol"] = "Hello" },
            },
        }));

        var defResp = await defRespTask.Task.WaitAsync(TimeSpan.FromSeconds(30));
        sw.Dispose();
        pipeServer.Dispose();
        await serveTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(JsonRead.Truthy(defResp["result"]!["isError"]));
        Assert.StartsWith("demo.cs:2:", JsonRead.Str(defResp["result"]!["content"]![0]!["text"]), StringComparison.Ordinal);
    }

    private static LspConfig FakeConfig() => new(
        new Dictionary<string, LspServerSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["csharp"] = new LspServerSpec("csharp", [".cs"], [new(["fake-cs-lsp"])], [".slnx", ".sln", ".csproj"], HighestRoot: true),
        },
        which: name => name == "fake-cs-lsp" ? "/fake/fake-cs-lsp" : null);

    private static List<JsonObject> RunMcpSession(LspMcpServer server, params JsonObject[] requests)
    {
        // McpLines.Read returns on EOF immediately, while tools/call runs on Task.Run.
        // Feed requests over an AnonymousPipeStream and close the writer once all responses are read.
        using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);
        var received = new List<JsonObject>();
        var allDone = new ManualResetEventSlim(false);
        using var writer = new CallbackTextWriter(line =>
        {
            if (AiflowJson.Parse(line) is JsonObject obj)
            {
                lock (received)
                {
                    received.Add(obj);
                    if (received.Count >= requests.Length)
                    {
                        allDone.Set();
                    }
                }
            }
        });

        var serveTask = Task.Factory.StartNew(
            () => server.Serve(pipeClient, writer),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        using (var sw = new StreamWriter(pipeServer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
        {
            foreach (var req in requests)
            {
                sw.WriteLine(AiflowJson.Line(req));
            }

            Assert.True(allDone.Wait(TimeSpan.FromSeconds(30)), $"Timed out waiting for {requests.Length} MCP responses (got {received.Count}).");
        }

        pipeServer.Dispose();
        Assert.True(serveTask.Wait(TimeSpan.FromSeconds(15)), "LspMcpServer.Serve did not exit within 15s after closing stdin pipe.");
        return received.OrderBy(r => JsonRead.Int(r["id"]) ?? 0).ToList();
    }

    private sealed class CallbackTextWriter(Action<string> onLine) : TextWriter
    {
        private readonly Lock _lock = new();
        private readonly StringBuilder _buf = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            List<string>? lines = null;
            lock (_lock)
            {
                _buf.Append(value);
                var text = _buf.ToString();
                int nl;
                while ((nl = text.IndexOf('\n')) >= 0)
                {
                    var line = text[..nl].TrimEnd('\r');
                    text = text[(nl + 1)..];
                    if (line.Length > 0)
                    {
                        (lines ??= []).Add(line);
                    }
                }

                _buf.Clear();
                _buf.Append(text);
            }

            if (lines is not null)
            {
                foreach (var line in lines)
                {
                    onLine(line);
                }
            }
        }
    }

    /// <summary>In-process fake LSP server communicating via Content-Length framed anonymous pipes.</summary>
    private sealed class FakeLspServer(string targetFile, bool supportsPullDiagnostics)
    {
        private readonly string _uri = LspClient.PathToUri(targetFile);
        public bool AnsweredWorkspaceConfig { get; private set; }
        public bool AnsweredRegisterCapability { get; private set; }
        public bool AnsweredProgressCreate { get; private set; }
        public TaskCompletionSource ServerRequestsAnswered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DidOpenCount { get; private set; }
        public int DidChangeCount { get; private set; }
        public bool PullDiagnosticsCalled { get; private set; }
        public bool ShutdownReceived { get; private set; }
        public Exception? ServerError { get; private set; }

        public LspClient Connect(string root)
        {
            var clientToServerOut = new AnonymousPipeServerStream(PipeDirection.Out);
            var clientToServerIn = new AnonymousPipeClientStream(PipeDirection.In, clientToServerOut.ClientSafePipeHandle);
            var serverToClientOut = new AnonymousPipeServerStream(PipeDirection.Out);
            var serverToClientIn = new AnonymousPipeClientStream(PipeDirection.In, serverToClientOut.ClientSafePipeHandle);

            _ = Task.Factory.StartNew(
                () => ServeLoop(clientToServerIn, serverToClientOut),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return new LspClient(root, clientToServerOut, serverToClientIn, onDispose: () =>
            {
                clientToServerOut.Dispose();
                serverToClientIn.Dispose();
            });
        }

        private void ServeLoop(Stream input, Stream output)
        {
            var writeLock = new Lock();
            void Send(JsonObject msg)
            {
                var body = Encoding.UTF8.GetBytes(AiflowJson.Line(msg));
                var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
                lock (writeLock)
                {
                    output.Write(header, 0, header.Length);
                    output.Write(body, 0, body.Length);
                    output.Flush();
                }
            }

            try
            {
                using var buffered = new BufferedStream(input);
                while (true)
                {
                    var len = ReadLength(buffered);
                    if (len is null)
                    {
                        break;
                    }

                    var buf = new byte[len.Value];
                    var off = 0;
                    while (off < buf.Length)
                    {
                        var r = buffered.Read(buf, off, buf.Length - off);
                        if (r == 0)
                        {
                            return;
                        }

                        off += r;
                    }

                    if (AiflowJson.Parse(Encoding.UTF8.GetString(buf)) is not JsonObject msg)
                    {
                        continue;
                    }

                    var method = JsonRead.AsString(msg["method"]);
                    var id = msg["id"];

                    if (method is null && id is not null)
                    {
                        var replyId = JsonRead.Int(id);
                        if (replyId == 9001 && msg["result"] is JsonArray)
                        {
                            AnsweredWorkspaceConfig = true;
                        }
                        else if (replyId == 9002)
                        {
                            AnsweredRegisterCapability = true;
                        }
                        else if (replyId == 9003)
                        {
                            AnsweredProgressCreate = true;
                        }

                        if (AnsweredWorkspaceConfig && AnsweredRegisterCapability && AnsweredProgressCreate)
                        {
                            ServerRequestsAnswered.TrySetResult();
                        }

                        continue;
                    }

                    switch (method)
                    {
                        case "initialize":
                            var caps = new JsonObject { ["definitionProvider"] = true, ["hoverProvider"] = true, ["documentSymbolProvider"] = true };
                            if (supportsPullDiagnostics)
                            {
                                caps["diagnosticProvider"] = new JsonObject { ["interFileDependencies"] = false, ["workspaceDiagnostics"] = false };
                            }

                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = new JsonObject { ["capabilities"] = caps },
                            });
                            break;
                        case "initialized":
                            // Send server-to-client requests like csharp-ls does
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = 9001,
                                ["method"] = "workspace/configuration",
                                ["params"] = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["section"] = "csharp" }) },
                            });
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = 9002,
                                ["method"] = "client/registerCapability",
                                ["params"] = new JsonObject { ["registrations"] = new JsonArray() },
                            });
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = 9003,
                                ["method"] = "window/workDoneProgress/create",
                                ["params"] = new JsonObject { ["token"] = "idx" },
                            });
                            break;
                        case "textDocument/didOpen":
                            DidOpenCount++;
                            if (!supportsPullDiagnostics)
                            {
                                Send(new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["method"] = "textDocument/publishDiagnostics",
                                    ["params"] = new JsonObject
                                    {
                                        ["uri"] = _uri,
                                        ["diagnostics"] = new JsonArray(
                                            new JsonObject
                                            {
                                                ["severity"] = 1,
                                                ["message"] = "Sample error",
                                                ["source"] = "csharp",
                                                ["code"] = "CS1002",
                                                ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 1, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = 1, ["character"] = 5 } },
                                            },
                                            new JsonObject
                                            {
                                                ["severity"] = 2,
                                                ["message"] = "Sample warning",
                                                ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 1, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = 1, ["character"] = 5 } },
                                            }),
                                    },
                                });
                            }

                            break;
                        case "textDocument/didChange":
                            DidChangeCount++;
                            break;
                        case "textDocument/definition":
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = new JsonArray(new JsonObject
                                {
                                    ["uri"] = _uri,
                                    ["range"] = new JsonObject
                                    {
                                        ["start"] = new JsonObject { ["line"] = 1, ["character"] = 35 },
                                        ["end"] = new JsonObject { ["line"] = 1, ["character"] = 40 },
                                    },
                                }),
                            });
                            break;
                        case "textDocument/hover":
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = new JsonObject
                                {
                                    ["contents"] = new JsonObject
                                    {
                                        ["kind"] = "markdown",
                                        ["value"] = "```csharp\nclass Greeter // Привет 🚀\n```",
                                    },
                                },
                            });
                            break;
                        case "textDocument/documentSymbol":
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = new JsonArray(new JsonObject
                                {
                                    ["name"] = "Greeter",
                                    ["kind"] = 5,
                                    ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 1, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = 1, ["character"] = 45 } },
                                    ["selectionRange"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 1, ["character"] = 13 }, ["end"] = new JsonObject { ["line"] = 1, ["character"] = 20 } },
                                }),
                            });
                            break;
                        case "textDocument/diagnostic":
                            PullDiagnosticsCalled = true;
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = new JsonObject
                                {
                                    ["kind"] = "full",
                                    ["items"] = new JsonArray(new JsonObject
                                    {
                                        ["severity"] = 2,
                                        ["message"] = "Unused variable",
                                        ["source"] = "csharp",
                                        ["code"] = "CS0168",
                                        ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = 0, ["character"] = 5 } },
                                    }),
                                },
                            });
                            break;
                        case "shutdown":
                            ShutdownReceived = true;
                            Send(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id!.DeepClone(),
                                ["result"] = null,
                            });
                            break;
                        case "exit":
                            return;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                ServerError = e;
            }
            finally
            {
                input.Dispose();
                output.Dispose();
            }
        }

        private static int? ReadLength(Stream stream)
        {
            var line = new List<byte>();
            var b = new byte[1];
            int? len = null;
            while (true)
            {
                line.Clear();
                while (true)
                {
                    if (stream.Read(b, 0, 1) == 0)
                    {
                        return null;
                    }

                    if (b[0] == (byte)'\n')
                    {
                        break;
                    }

                    if (b[0] != (byte)'\r')
                    {
                        line.Add(b[0]);
                    }
                }

                if (line.Count == 0)
                {
                    if (len is not null)
                    {
                        return len;
                    }

                    continue;
                }

                var header = Encoding.ASCII.GetString(line.ToArray());
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(header["Content-Length:".Length..].Trim(), out var parsed))
                {
                    len = parsed;
                }
            }
        }
    }
}
