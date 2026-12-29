using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using CliCodex;

namespace CliPlugins.Tests;

public sealed class CliCodexTests
{
    [Fact]
    public async Task HookInAsync_ExpandsApplyPatchAndInlineShellPatches()
    {
        var plugin = new CliCodexPlugin(
            run: (_, _, _, _, _) => Task.FromResult((0, "", "")),
            which: _ => null);

        var patch = "*** Begin Patch\n*** Update File: src/A.cs\n*** Add File: src/B.cs\n*** End Patch";
        var res = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "PreToolUse",
            SessionId = "s-1",
            PayloadJson = new JsonObject
            {
                ["tool_name"] = "apply_patch",
                ["tool_input"] = new JsonObject { ["input"] = patch },
            }.ToJsonString(),
        }, CancellationToken.None);

        Assert.False(res.PassThrough);
        var arr = JsonNode.Parse(res.CanonicalJson!) as JsonArray;
        Assert.NotNull(arr);
        Assert.Equal(2, arr.Count);
        Assert.Equal("Edit", arr[0]?["tool_name"]?.GetValue<string>());
        Assert.Equal("src/A.cs", arr[0]?["tool_input"]?["file_path"]?.GetValue<string>());
        Assert.Equal("src/B.cs", arr[1]?["tool_input"]?["file_path"]?.GetValue<string>());

        var inline = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "PreToolUse",
            PayloadJson = new JsonObject
            {
                ["tool_name"] = "shell",
                ["tool_input"] = new JsonObject { ["command"] = "apply_patch <<'EOF'\n" + patch + "\nEOF" },
            }.ToJsonString(),
        }, CancellationToken.None);
        var inlineArr = JsonNode.Parse(inline.CanonicalJson!) as JsonArray;
        Assert.NotNull(inlineArr);
        Assert.Equal(2, inlineArr.Count);

        var pass = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "PreToolUse",
            SessionId = "s-1",
            Plugin = true,
            PayloadJson = "{}",
        }, CancellationToken.None);
        Assert.True(pass.PassThrough);
    }

    [Fact]
    public async Task CodexSessionAdapter_HandlesJsonRpcLifecycleTriStateLimitAndUnsupportedCompact()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var serverReads = new AnonymousPipeClientStream(PipeDirection.In, toServer.GetClientHandleAsString());
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var adapterReads = new AnonymousPipeClientStream(PipeDirection.In, fromServer.GetClientHandleAsString());

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(serverReads, new UTF8Encoding(false));
            await using var writer = new StreamWriter(fromServer, new UTF8Encoding(false)) { AutoFlush = true };

            while (await reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                var id = req["id"]?.DeepClone();
                if (method == "initialize")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject() }.ToJsonString());
                }
                else if (method == "thread/start")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["thread"] = new JsonObject { ["id"] = "thr-cx" } } }.ToJsonString());
                }
                else if (method == "turn/start")
                {
                    await writer.WriteLineAsync("""{"method":"turn/started","params":{"turn":{"id":"turn-1"}}}""");
                    await writer.WriteLineAsync("""{"method":"item/completed","params":{"item":{"type":"agentMessage","id":"m1","text":"Done"}}}""");
                    await writer.WriteLineAsync("""{"method":"turn/completed","params":{"turn":{"id":"turn-1","status":"failed","error":{"message":"bad request","codexErrorInfo":"invalidRequest"}}}}""");
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["turn"] = new JsonObject { ["id"] = "turn-1" } } }.ToJsonString());
                }
                else if (method == "thread/compact/start")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["message"] = "unknown variant `thread/compact/start`" } }.ToJsonString());
                }
            }
        });

        var adapter = new CodexSessionAdapter(toServer, adapterReads);
        using var hostInWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        using var hostInRead = new AnonymousPipeClientStream(PipeDirection.In, hostInWrite.GetClientHandleAsString());
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var loopTask = CliAdapterHost.RunLoopAsync(adapter, hostInRead, stdout, stderr);
        await using (var hostWriter = new StreamWriter(hostInWrite, new UTF8Encoding(false)) { AutoFlush = true })
        {
            await hostWriter.WriteLineAsync("""{"type":"open","id":"1","cwd":"/repo","config":{"codex":{"thread":{"cwd":"/repo"},"turn":{}}}}""");
            await hostWriter.WriteLineAsync("""{"type":"send","id":"2","text":"go","busy":false,"source":"user"}""");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!stdout.ToString().Contains("\"turn_ended\"", StringComparison.Ordinal) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            await hostWriter.WriteLineAsync("""{"type":"compact","id":"3"}""");
            await hostWriter.WriteLineAsync("""{"type":"close","id":"4"}""");
        }

        hostInWrite.Dispose();
        var exit = await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, exit);
        toServer.Dispose();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        var msgs = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();

        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "opened" && m["thread_id"]?.GetValue<string>() == "thr-cx");
        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "compacted" && m["unsupported"]?.GetValue<bool>() == true);
        var turnEnd = msgs.FirstOrDefault(m => m["type"]?.GetValue<string>() == "turn_ended");
        Assert.NotNull(turnEnd);
        Assert.True(turnEnd.ContainsKey("limit"));
        Assert.Null(turnEnd["limit"]);
    }

    [Fact]
    public async Task ReadLimitsOverStreamsAsync_ParsesChatGptAccountAndWindows()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var serverReads = new AnonymousPipeClientStream(PipeDirection.In, toServer.GetClientHandleAsString());
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var clientReads = new AnonymousPipeClientStream(PipeDirection.In, fromServer.GetClientHandleAsString());

        var serverTask = Task.Run(async () =>
        {
            using var r = new StreamReader(serverReads, new UTF8Encoding(false));
            await using var w = new StreamWriter(fromServer, new UTF8Encoding(false)) { AutoFlush = true };
            while (await r.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                var id = req["id"]?.DeepClone();
                if (method == "initialize")
                {
                    await w.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject() }.ToJsonString());
                }
                else if (method == "account/read")
                {
                    await w.WriteLineAsync(new JsonObject
                    {
                        ["id"] = id,
                        ["result"] = new JsonObject
                        {
                            ["userId"] = "user-456",
                            ["account"] = new JsonObject
                            {
                                ["type"] = "chatgpt",
                                ["planType"] = "pro",
                            },
                        },
                    }.ToJsonString());
                }
                else if (method == "account/rateLimits/read")
                {
                    await w.WriteLineAsync(new JsonObject
                    {
                        ["id"] = id,
                        ["result"] = new JsonObject
                        {
                            ["accountId"] = "acct-123",
                            ["rateLimits"] = new JsonObject
                            {
                                ["limitId"] = "codex",
                                ["primary"] = new JsonObject { ["usedPercent"] = 35, ["windowDurationMins"] = 300, ["resetsAt"] = 1800000000 },
                                ["secondary"] = new JsonObject { ["usedPercent"] = 12, ["windowDurationMins"] = 10080, ["resetsAt"] = 1800500000 },
                            },
                        },
                    }.ToJsonString());
                }
            }
        });

        CliLimitsResult res;
        using (var reader = new StreamReader(clientReads, new UTF8Encoding(false)))
        await using (var writer = new StreamWriter(toServer, new UTF8Encoding(false)) { AutoFlush = true })
        {
            res = await CodexSessionAdapter.ReadLimitsOverStreamsAsync(writer, reader, CancellationToken.None);
        }

        toServer.Dispose();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("ok", res.State);
        Assert.Equal("Pro", res.Plan);
        Assert.Equal("acct-123", res.AccountId);
        Assert.Equal("user-456", res.UserId);
        Assert.Equal(2, res.Windows.Count);
        Assert.Contains(res.Windows, w => w.Key == "five_hour" && w.UsedPercent == 35);
        Assert.Contains(res.Windows, w => w.Key == "week" && w.UsedPercent == 12);
    }

    [Fact]
    public async Task CodexSessionAdapter_ReportsFailedTurnOnServerEofMidTurn()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var serverReads = new AnonymousPipeClientStream(PipeDirection.In, toServer.GetClientHandleAsString());
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var adapterReads = new AnonymousPipeClientStream(PipeDirection.In, fromServer.GetClientHandleAsString());

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(serverReads, new UTF8Encoding(false));
            await using var writer = new StreamWriter(fromServer, new UTF8Encoding(false)) { AutoFlush = true };
            while (await reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                var id = req["id"]?.DeepClone();
                if (method == "initialize")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject() }.ToJsonString());
                }
                else if (method == "thread/start")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["thread"] = new JsonObject { ["id"] = "thr-eof" } } }.ToJsonString());
                }
                else if (method == "turn/start")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["turn"] = new JsonObject { ["id"] = "turn-eof" } } }.ToJsonString());
                    await writer.WriteLineAsync("""{"method":"turn/started","params":{"turn":{"id":"turn-eof"}}}""");
                    break; // simulate abrupt child exit mid-turn
                }
            }
        });

        var adapter = new CodexSessionAdapter(toServer, adapterReads);
        using var hostInWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        using var hostInRead = new AnonymousPipeClientStream(PipeDirection.In, hostInWrite.GetClientHandleAsString());
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var loopTask = CliAdapterHost.RunLoopAsync(adapter, hostInRead, stdout, stderr);
        await using (var hostWriter = new StreamWriter(hostInWrite, new UTF8Encoding(false)) { AutoFlush = true })
        {
            await hostWriter.WriteLineAsync("""{"type":"open","id":"1","cwd":"/repo","config":{"codex":{"thread":{"cwd":"/repo"},"turn":{}}}}""");
            await hostWriter.WriteLineAsync("""{"type":"send","id":"2","text":"go","busy":false,"source":"user"}""");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!stdout.ToString().Contains("\"turn_ended\"", StringComparison.Ordinal) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            await hostWriter.WriteLineAsync("""{"type":"close","id":"3"}""");
        }

        hostInWrite.Dispose();
        await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        toServer.Dispose();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        var msgs = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();
        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "turn_ended" && m["reason"]?.GetValue<string>() == "error");
    }

    [Fact]
    public async Task PrepareReviewAndHarnessStatus_WorkAsExpected()
    {
        var plugin = new CliCodexPlugin(
            run: (_, args, _, _, _) => Task.FromResult(args[0] == "plugin"
                ? (0, """{"installed":[{"name":"aiflow","marketplaceName":"aiflow-local","version":"1.0.0"}]}""", "")
                : (0, "0.1.0", "")),
            which: name => name == "codex" ? "/usr/bin/codex" : null,
            pluginFolder: "/plugins/cli-codex");

        var review = await plugin.PrepareReviewAsync(new CliReviewRequest
        {
            WorkFolder = "/repo",
            Model = "o3",
            Effort = "high",
            AiflowArgv = ["/bin/aiflow"],
        }, CancellationToken.None);
        Assert.Null(review.Error);
        Assert.Equal("read-only", review.AdapterConfig?["codex"]?["thread"]?["sandbox"]?.GetValue<string>());
        Assert.True(review.AdapterConfig?["codex"]?["thread"]?["ephemeral"]?.GetValue<bool>());

        var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "codex" }, CancellationToken.None);
        Assert.True(status.Installed);
        Assert.Equal("1.0.0", status.InstalledVersion);
    }
}
