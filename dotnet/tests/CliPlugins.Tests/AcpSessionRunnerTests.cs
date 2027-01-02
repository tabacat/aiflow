using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliAntigravity;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
public sealed class AcpSessionRunnerTests : IDisposable
{
    private const string HolderWithdrawn =
        "The question was withdrawn, the user did not answer it: a message came meanwhile and follows. Read it and act on it. " +
        "If you still need the answer after that, ask again.";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aiflow-acp-{Guid.NewGuid():N}");

    public AcpSessionRunnerTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose() => PluginTestPaths.DeleteDir(_tempDir);

    [Fact]
    public async Task MultiHunkDiff_ComputesExactLcsCountsAndContextLines()
    {
        var script = Path.Combine(_tempDir, "fake-acp-diff.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_diff" } });
              } else if (msg.method === "session/prompt") {
                const oldText = ["line1", "line2", "middle1", "middle2", "middle3", "line6", "line7"].join("\n") + "\n";
                const newText = ["line1", "LINE2", "middle1", "middle2", "middle3", "LINE6", "line7"].join("\n") + "\n";
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_diff",
                    update: {
                      sessionUpdate: "tool_call_update",
                      toolCallId: "tc_diff",
                      title: "Edit a.txt",
                      kind: "edit",
                      status: "completed",
                      content: [{ type: "diff", path: "a.txt", oldText, newText }]
                    }
                  }
                });
                send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        await adapter.SendAsync(new AdapterSendRequest { Text = "edit", Busy = false, Source = "user" }, CancellationToken.None);
        Assert.Equal("stop", await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10)));

        var toolPart = sink.Parts.Last(p => p["kind"]?.GetValue<string>() == "tool");
        var diff = toolPart["diff"]!.AsArray()[0]!.AsObject();
        Assert.Equal(2, diff["added"]!.GetValue<int>());
        Assert.Equal(2, diff["removed"]!.GetValue<int>());
        var patch = diff["patch"]!.GetValue<string>();
        Assert.Contains(" middle1", patch, StringComparison.Ordinal);
        Assert.Contains(" middle2", patch, StringComparison.Ordinal);
        Assert.Contains(" middle3", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("-middle1", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("+middle1", patch, StringComparison.Ordinal);
        Assert.Contains("-line2", patch, StringComparison.Ordinal);
        Assert.Contains("+LINE2", patch, StringComparison.Ordinal);
        Assert.Contains("-line6", patch, StringComparison.Ordinal);
        Assert.Contains("+LINE6", patch, StringComparison.Ordinal);
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ToolLocationsAndDiffs_NormalizeLeadingSlashWindowsDrivePaths()
    {
        var script = Path.Combine(_tempDir, "fake-acp-paths.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_paths" } });
              } else if (msg.method === "session/prompt") {
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_paths",
                    update: {
                      sessionUpdate: "tool_call",
                      toolCallId: "tc_read",
                      kind: "read",
                      status: "completed",
                      locations: [{ path: "/C:/repo/src/app.cs" }]
                    }
                  }
                });
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_paths",
                    update: {
                      sessionUpdate: "tool_call_update",
                      toolCallId: "tc_edit",
                      title: "Edit",
                      kind: "edit",
                      status: "completed",
                      locations: [{ path: "/c:\\repo\\src\\b.cs" }],
                      content: [{ type: "diff", path: "/C:/repo/src/b.cs", oldText: "a\n", newText: "b\n" }]
                    }
                  }
                });
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_paths",
                    update: {
                      sessionUpdate: "tool_call",
                      toolCallId: "tc_posix",
                      kind: "read",
                      status: "completed",
                      locations: [{ path: "/etc/hosts" }]
                    }
                  }
                });
                send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        await adapter.SendAsync(new AdapterSendRequest { Text = "paths", Busy = false, Source = "user" }, CancellationToken.None);
        Assert.Equal("stop", await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10)));

        var tools = sink.Parts.Where(p => p["kind"]?.GetValue<string>() == "tool").ToList();
        Assert.Equal(3, tools.Count);
        Assert.Equal("C:/repo/src/app.cs", tools[0]["input"]?["path"]?.GetValue<string>());
        Assert.Equal(@"c:\repo\src\b.cs", tools[1]["input"]?["path"]?.GetValue<string>());
        Assert.Equal("C:/repo/src/b.cs", tools[1]["diff"]?[0]?["path"]?.GetValue<string>());
        Assert.Equal("/etc/hosts", tools[2]["input"]?["path"]?.GetValue<string>());
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WithdrawnAsk_CancelsElicitationAndWithdrawsQueuedQuestions()
    {
        var script = Path.Combine(_tempDir, "fake-acp-withdraw.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            let nextId = 100;
            const pending = new Map();
            const call = (method, params) => new Promise((resolve) => {
              const id = nextId++;
              pending.set(id, resolve);
              send({ jsonrpc: "2.0", id, method, params });
            });
            rl.on("line", async (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.id !== undefined && !msg.method) {
                const fn = pending.get(msg.id);
                if (fn) { pending.delete(msg.id); fn(msg.result); }
                return;
              }
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_w" } });
              } else if (msg.method === "session/prompt") {
                const p1 = call("elicitation/create", {
                  mode: "form",
                  message: "First question?",
                  requestedSchema: { type: "object", properties: { a: { type: "string", title: "A" } } }
                });
                const p2 = call("elicitation/create", {
                  mode: "form",
                  message: "Second queued question?",
                  requestedSchema: { type: "object", properties: { b: { type: "string", title: "B" } } }
                });
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: { sessionId: "s_w", update: { sessionUpdate: "plan", entries: [{ content: "both_queued", status: "in_progress" }] } }
                });
                const [r1, r2] = await Promise.all([p1, p2]);
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: { sessionId: "s_w", update: { sessionUpdate: "agent_message_chunk", content: { type: "text", text: JSON.stringify({ r1, r2 }) } } }
                });
                send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        await adapter.SendAsync(new AdapterSendRequest { Text = "ask two", Busy = false, Source = "user" }, CancellationToken.None);

        var firstAsk = await sink.WaitForAskAsync(TimeSpan.FromSeconds(20));
        await sink.WaitForPartAsync(
            p => p["kind"]?.GetValue<string>() == "plan",
            TimeSpan.FromSeconds(20));

        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = firstAsk["id"]!.GetValue<string>(),
            AskKind = "question",
            Reply = new JsonArray(),
            Text = HolderWithdrawn,
        }, CancellationToken.None);

        var endReason = await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("stop", endReason);

        var textPart = sink.Parts.Last(p => p["kind"]?.GetValue<string>() == "text");
        var report = JsonNode.Parse(textPart["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("cancel", report["r1"]!["action"]!.GetValue<string>());
        Assert.Equal("cancel", report["r2"]!["action"]!.GetValue<string>());
        Assert.Single(sink.Asks);
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RpcError_WrapsWithNameMethodAndAntigravityTrustAdvice()
    {
        var script = Path.Combine(_tempDir, "fake-acp-rpc-err.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({ jsonrpc: "2.0", id: msg.id, error: { code: -32603, message: "folder is not trusted: trust_folder required" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None));

        Assert.Contains("Antigravity CLI: session/new:", ex.Message, StringComparison.Ordinal);
        Assert.Contains("trust", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agy", ex.Message, StringComparison.OrdinalIgnoreCase);
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ResumeAndLoadFallback_SuppressesReplayAndEmitsNotifications()
    {
        var script = Path.Combine(_tempDir, "fake-acp-resume.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1, agentCapabilities: { loadSession: true } } });
              } else if (msg.method === "session/load") {
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "agent_message_chunk", content: { type: "text", text: "REPLAYED_OLD_TEXT" } } } });
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "prev_1" } });
              } else if (msg.method === "session/prompt") {
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "agent_thought_chunk", content: { type: "text", text: "thinking..." } } } });
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "tool_call", toolCallId: "tc1", title: "Edit a.txt", kind: "edit", status: "in_progress" } } });
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "tool_call_update", toolCallId: "tc1", status: "completed", content: [{ type: "diff", path: "a.txt", oldText: "a\nb\nc\n", newText: "a\nB\nc\n" }] } } });
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "plan", entries: [{ content: "Step 1", status: "completed" }] } } });
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "prev_1", update: { sessionUpdate: "agent_message_chunk", content: { type: "text", text: "LIVE_TEXT" } } } });
                send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn", usage: { inputTokens: 10, outputTokens: 5 } } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        var opened = await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            ThreadId = "prev_1",
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        Assert.Equal("prev_1", opened.ThreadId);
        Assert.DoesNotContain(sink.Parts, p => p["text"]?.GetValue<string>() == "REPLAYED_OLD_TEXT");

        await adapter.SendAsync(new AdapterSendRequest { Text = "continue", Busy = false, Source = "user" }, CancellationToken.None);
        Assert.Equal("stop", await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "reasoning" && p["text"]?.GetValue<string>() == "thinking...");
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "tool" && p["diff"]?[0]?["added"]?.GetValue<int>() == 1);
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "plan");
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "text" && p["text"]?.GetValue<string>() == "LIVE_TEXT");
        Assert.Contains(sink.Parts, p => p["kind"]?.GetValue<string>() == "usage" && p["input"]?.GetValue<long>() == 10);
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SecondAdapterRestart_ProducesDistinctPartToolUsageAndAskIds()
    {
        var script = Path.Combine(_tempDir, "fake-acp-restart.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            let nextId = 50;
            const pending = new Map();
            const call = (method, params) => new Promise((resolve) => {
              const id = nextId++;
              pending.set(id, resolve);
              send({ jsonrpc: "2.0", id, method, params });
            });
            rl.on("line", async (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.id !== undefined && !msg.method) {
                const fn = pending.get(msg.id);
                if (fn) { pending.delete(msg.id); fn(msg.result); }
                return;
              }
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_same" } });
              } else if (msg.method === "session/prompt") {
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "s_same", update: { sessionUpdate: "tool_call", toolCallId: "t1", title: "Run", kind: "execute", status: "completed" } } });
                await call("elicitation/create", { mode: "form", message: "Proceed?", requestedSchema: { type: "object", properties: { ok: { type: "string", title: "OK" } } } });
                send({ jsonrpc: "2.0", method: "session/update", params: { sessionId: "s_same", update: { sessionUpdate: "agent_message_chunk", content: { type: "text", text: "done" } } } });
                send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn", usage: { inputTokens: 1, outputTokens: 1 } } });
              }
            });
            """);

        async Task<(HashSet<string> PartIds, HashSet<string> AskIds)> RunOnceAsync()
        {
            await using var adapter = new AntigravitySessionAdapter();
            var sink = new AcpTestSink();
            await adapter.OpenAsync(new AdapterOpenRequest
            {
                Cwd = _tempDir,
                Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
                Launch = new JsonObject { ["cwd"] = _tempDir },
            }, sink, CancellationToken.None);

            await adapter.SendAsync(new AdapterSendRequest { Text = "go", Busy = false, Source = "user" }, CancellationToken.None);
            var ask = await sink.WaitForAskAsync(TimeSpan.FromSeconds(10));
            await adapter.ReplyAsync(new AdapterReplyRequest
            {
                AskId = ask["id"]!.GetValue<string>(),
                AskKind = "question",
                Reply = new JsonArray("yes"),
            }, CancellationToken.None);
            Assert.Equal("stop", await sink.WaitForTurnEndAsync(TimeSpan.FromSeconds(10)));
            await adapter.CloseAsync(CancellationToken.None);

            var partIds = sink.Parts.Select(p => p["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var askIds = sink.Asks.Select(a => a["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            return (partIds, askIds);
        }

        var first = await RunOnceAsync();
        var second = await RunOnceAsync();

        Assert.NotEmpty(first.PartIds);
        Assert.NotEmpty(first.AskIds);
        Assert.Empty(first.PartIds.Intersect(second.PartIds));
        Assert.Empty(first.AskIds.Intersect(second.AskIds));
    }

    [Fact]
    public async Task CompactAsync_SendsSlashCompactAndReturnsPostTokens()
    {
        var script = Path.Combine(_tempDir, "fake-acp-compact.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_cmp",
                    update: {
                      sessionUpdate: "available_commands_update",
                      availableCommands: [{ name: "plan" }, { name: "compact" }]
                    }
                  }
                });
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_cmp" } });
              } else if (msg.method === "session/prompt") {
                const text = msg.params.prompt[0].text;
                if (text === "/compact") {
                  send({
                    jsonrpc: "2.0",
                    method: "session/update",
                    params: {
                      sessionId: "s_cmp",
                      update: {
                        sessionUpdate: "agent_message_chunk",
                        messageId: "m_cmp",
                        content: { type: "text", text: "Compacted." }
                      }
                    }
                  });
                  send({
                    jsonrpc: "2.0",
                    method: "session/update",
                    params: {
                      sessionId: "s_cmp",
                      update: { sessionUpdate: "usage_update", used: 18500, size: 1048576 }
                    }
                  });
                  send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn" } });
                } else {
                  send({ jsonrpc: "2.0", id: msg.id, result: { stopReason: "end_turn" } });
                }
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        var opened = await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        Assert.True(opened.SupportsCompact);

        var res = await adapter.CompactAsync(CancellationToken.None);
        Assert.NotNull(res);
        Assert.False(res.Unsupported);
        Assert.Equal(18500, res.After);
        Assert.Empty(sink.Parts);
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CompactAsync_ReturnsUnsupportedWhenCommandNotAdvertised()
    {
        var script = Path.Combine(_tempDir, "fake-acp-nocompact.mjs");
        File.WriteAllText(script, """
            import readline from "node:readline";
            const rl = readline.createInterface({ input: process.stdin });
            const send = (m) => process.stdout.write(JSON.stringify(m) + "\n");
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === "initialize") {
                send({ jsonrpc: "2.0", id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === "session/new") {
                send({
                  jsonrpc: "2.0",
                  method: "session/update",
                  params: {
                    sessionId: "s_nocmp",
                    update: {
                      sessionUpdate: "available_commands_update",
                      availableCommands: [{ name: "plan" }]
                    }
                  }
                });
                send({ jsonrpc: "2.0", id: msg.id, result: { sessionId: "s_nocmp" } });
              } else if (msg.method === "session/prompt") {
                send({ jsonrpc: "2.0", id: msg.id, error: { code: -32603, message: "unexpected prompt" } });
              }
            });
            """);

        await using var adapter = new AntigravitySessionAdapter();
        var sink = new AcpTestSink();
        await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = _tempDir,
            Config = new JsonObject { ["serve_argv"] = new JsonArray("node", script) },
            Launch = new JsonObject { ["cwd"] = _tempDir },
        }, sink, CancellationToken.None);

        var res = await adapter.CompactAsync(CancellationToken.None);
        Assert.NotNull(res);
        Assert.True(res.Unsupported);
        await adapter.CloseAsync(CancellationToken.None);
    }

    private sealed class AcpTestSink : IAdapterSink
    {
        private readonly Lock _gate = new();
        private readonly List<(Func<JsonObject, bool> Match, TaskCompletionSource<JsonObject> Tcs)> _partWaiters = [];
        private TaskCompletionSource<JsonObject> _askTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<string> _endTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _turnError;

        public List<JsonObject> Parts { get; } = [];
        public List<JsonObject> Asks { get; } = [];

        public void Part(JsonObject partEvent)
        {
            var copy = (JsonObject)partEvent.DeepClone();
            lock (_gate)
            {
                Parts.Add(copy);
                for (var i = _partWaiters.Count - 1; i >= 0; i--)
                {
                    if (_partWaiters[i].Match(copy))
                    {
                        _partWaiters[i].Tcs.TrySetResult(copy);
                        _partWaiters.RemoveAt(i);
                    }
                }
            }
        }

        public Task<JsonObject> WaitForPartAsync(Func<JsonObject, bool> match, TimeSpan timeout)
        {
            lock (_gate)
            {
                if (Parts.FirstOrDefault(match) is { } existing)
                {
                    return Task.FromResult(existing);
                }

                if (_turnError is not null)
                {
                    return Task.FromException<JsonObject>(_turnError);
                }

                var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                _partWaiters.Add((match, tcs));
                return tcs.Task.WaitAsync(timeout);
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

        public void TurnStarted(string? turnRef = null) { }

        public void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null)
        {
            lock (_gate)
            {
                if (reason == "error")
                {
                    var ex = new InvalidOperationException($"ACP turn ended with error: {error ?? "unknown"}");
                    _turnError ??= ex;
                    _askTcs.TrySetException(ex);
                    foreach (var (_, tcs) in _partWaiters)
                    {
                        tcs.TrySetException(ex);
                    }

                    _partWaiters.Clear();
                }

                _endTcs.TrySetResult(reason);
            }
        }

        public void State(JsonObject patch) { }
        public void Delivered(string text, string source) { }
        public Task<bool> FreeAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public void Reconnecting(string error) { }
        public Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<JsonObject> WaitForAskAsync(TimeSpan timeout) => _askTcs.Task.WaitAsync(timeout);
        public Task<string> WaitForTurnEndAsync(TimeSpan timeout) => _endTcs.Task.WaitAsync(timeout);
    }
}
