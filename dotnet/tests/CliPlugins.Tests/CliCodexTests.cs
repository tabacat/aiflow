using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using CliCodex;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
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
        using var stdout = new SyncStringWriter();
        using var stderr = new SyncStringWriter();

        var loopTask = CliAdapterHost.RunLoopAsync(adapter, hostInRead, stdout, stderr);
        await using (var hostWriter = new StreamWriter(hostInWrite, new UTF8Encoding(false)) { AutoFlush = true })
        {
            await hostWriter.WriteLineAsync("""{"type":"open","id":"1","cwd":"/repo","config":{"codex":{"thread":{"cwd":"/repo"},"turn":{}}}}""");
            await hostWriter.WriteLineAsync("""{"type":"send","id":"2","text":"go","busy":false,"source":"user"}""");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (!stdout.Snapshot().Contains("\"turn_ended\"", StringComparison.Ordinal) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Contains("\"turn_ended\"", stdout.Snapshot(), StringComparison.Ordinal);
            await hostWriter.WriteLineAsync("""{"type":"compact","id":"3"}""");
            await hostWriter.WriteLineAsync("""{"type":"close","id":"4"}""");
        }

        hostInWrite.Dispose();
        var exit = await loopTask.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, exit);
        toServer.Dispose();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(20));

        var msgs = stdout.Snapshot()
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
                ? (0, """{"installed":[{"name":"takt","marketplaceName":"takt-local","version":"1.0.0"}]}""", "")
                : (0, "0.1.0", "")),
            which: name => name == "codex" ? "/usr/bin/codex" : null,
            pluginFolder: "/plugins/cli-codex");

        var review = await plugin.PrepareReviewAsync(new CliReviewRequest
        {
            WorkFolder = "/repo",
            Model = "o3",
            Effort = "high",
            AiflowArgv = ["/bin/takt"],
        }, CancellationToken.None);
        Assert.Null(review.Error);
        Assert.Equal("read-only", review.AdapterConfig?["codex"]?["thread"]?["sandbox"]?.GetValue<string>());
        Assert.True(review.AdapterConfig?["codex"]?["thread"]?["ephemeral"]?.GetValue<bool>());

        var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "codex" }, CancellationToken.None);
        Assert.True(status.Installed);
        Assert.Equal("1.0.0", status.InstalledVersion);

        var dir = Path.Combine(Path.GetTempPath(), "takt-cxharness-" + Guid.NewGuid().ToString("N")[..8]);
        var shared = Path.Combine(dir, "shared");
        Directory.CreateDirectory(Path.Combine(shared, "skills"));
        File.WriteAllText(Path.Combine(shared, "TAKT.md"), "# rules");
        var prevTaktHome = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        Environment.SetEnvironmentVariable("TAKT_HOME", dir);
        Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
        try
        {
            var commands = new List<string>();
            var installPlugin = new CliCodexPlugin(
                run: (_, args, _, _, _) =>
                {
                    commands.Add(string.Join(' ', args));
                    return Task.FromResult((0, "{}", ""));
                },
                which: name => name == "codex" ? "/usr/bin/codex" : null);

            var inst = await installPlugin.HarnessInstallAsync(new CliHarnessActionRequest
            {
                HarnessId = "codex",
                AiflowArgv = ["/bin/takt"],
                SharedAssetsDir = shared,
            }, CancellationToken.None);
            Assert.True(inst.Ok);
            Assert.True(inst.Changed);
            Assert.Contains(commands, c => c.StartsWith("plugin marketplace add ", StringComparison.Ordinal));
            Assert.Contains(commands, c => c == "plugin add takt@takt-local --json");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTaktHome);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HarnessPackagingInstallAndStatus_IncludesDotFilesCleansStaleAndTracksVersion()
    {
        var expectedDir = Path.GetDirectoryName(typeof(CliCodexPlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

        Assert.True(File.Exists(Path.Combine(expectedDir, "harness", ".agents", "plugins", "marketplace.json")));
        Assert.True(File.Exists(Path.Combine(expectedDir, "harness", "takt", ".codex-plugin", "plugin.json")));

        var dir = Path.Combine(Path.GetTempPath(), "takt-cxpkg-" + Guid.NewGuid().ToString("N")[..8]);
        var shared = Path.Combine(dir, "shared");
        Directory.CreateDirectory(Path.Combine(shared, "skills", "demo"));
        File.WriteAllText(Path.Combine(shared, "skills", "demo", "SKILL.md"), "# demo");
        File.WriteAllText(Path.Combine(shared, "TAKT.md"), "# rules");

        var staleRoot = Path.Combine(dir, "plugins", "codex");
        Directory.CreateDirectory(Path.Combine(staleRoot, "aiflow"));
        File.WriteAllText(Path.Combine(staleRoot, "aiflow", "stale.txt"), "old");

        var prevTaktHome = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        Environment.SetEnvironmentVariable("TAKT_HOME", dir);
        Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
        try
        {
            var reportedVersion = "1.0.0";
            var commands = new List<string>();
            var plugin = new CliCodexPlugin(
                run: (_, args, _, _, _) =>
                {
                    commands.Add(string.Join(' ', args));
                    if (args.Count >= 2 && args[0] == "plugin" && args[1] == "list")
                    {
                        var json = new JsonObject
                        {
                            ["installed"] = new JsonArray(new JsonObject
                            {
                                ["name"] = "takt",
                                ["marketplaceName"] = "takt-local",
                                ["version"] = reportedVersion,
                            }),
                        }.ToJsonString();
                        return Task.FromResult((0, json, ""));
                    }

                    return Task.FromResult((0, "{}", ""));
                },
                which: name => name == "codex" ? "/usr/bin/codex" : null);

            var outdated = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "codex" }, CancellationToken.None);
            Assert.True(outdated.Installed);
            Assert.False(outdated.UpToDate);
            Assert.Equal("1.0.0", outdated.InstalledVersion);
            Assert.Equal(expectedVersion, outdated.AvailableVersion);

            var inst = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
            {
                HarnessId = "codex",
                AiflowArgv = ["/bin/takt"],
                SharedAssetsDir = shared,
            }, CancellationToken.None);
            Assert.True(inst.Ok, inst.Error);
            Assert.False(Directory.Exists(Path.Combine(staleRoot, "aiflow")));
            Assert.True(File.Exists(Path.Combine(staleRoot, ".agents", "plugins", "marketplace.json")));

            var stagedManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(staleRoot, "takt", ".codex-plugin", "plugin.json")))!.AsObject();
            Assert.Equal(expectedVersion, stagedManifest["version"]?.GetValue<string>());
            Assert.Equal(expectedVersion, File.ReadAllText(Path.Combine(staleRoot, "takt", "takt-version")).Trim());

            reportedVersion = expectedVersion;
            var current = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "codex" }, CancellationToken.None);
            Assert.True(current.Installed);
            Assert.True(current.UpToDate);
            Assert.Equal(expectedVersion, current.InstalledVersion);
            Assert.Equal(expectedVersion, current.AvailableVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTaktHome);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CodexSessionAdapter_HandlesApprovalUserInputAndPendingAskOnEof()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var serverReads = new AnonymousPipeClientStream(PipeDirection.In, toServer.GetClientHandleAsString());
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var adapterReads = new AnonymousPipeClientStream(PipeDirection.In, fromServer.GetClientHandleAsString());

        string? approvalDecision = null;
        JsonObject? userInputAnswers = null;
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
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["thread"] = new JsonObject { ["id"] = "thr-ask" } } }.ToJsonString());
                }
                else if (method == "turn/start")
                {
                    await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["turn"] = new JsonObject { ["id"] = "turn-ask" } } }.ToJsonString());
                    await writer.WriteLineAsync("""{"method":"turn/started","params":{"turn":{"id":"turn-ask"}}}""");
                    await writer.WriteLineAsync("""{"id":99,"method":"item/commandExecution/requestApproval","params":{"command":"rm -rf tmp","reason":"clean"}}""");
                }
                else if (method is null && id?.GetValue<int>() == 99)
                {
                    approvalDecision = req["result"]?["decision"]?.GetValue<string>();
                    await writer.WriteLineAsync("""{"id":100,"method":"item/tool/requestUserInput","params":{"questions":[{"id":"q1","header":"Env","question":"Which env?","options":[{"label":"dev"}]}]}}""");
                }
                else if (method is null && id?.GetValue<int>() == 100)
                {
                    userInputAnswers = req["result"]?["answers"] as JsonObject;
                    // Raise a second approval and immediately close pipe (EOF while ask pending)
                    await writer.WriteLineAsync("""{"id":101,"method":"item/commandExecution/requestApproval","params":{"command":"echo hi"}}""");
                    break;
                }
            }
        });

        var adapter = new CodexSessionAdapter(toServer, adapterReads);
        using var hostInWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        using var hostInRead = new AnonymousPipeClientStream(PipeDirection.In, hostInWrite.GetClientHandleAsString());
        using var stdout = new SyncStringWriter();
        using var stderr = new SyncStringWriter();

        var loopTask = CliAdapterHost.RunLoopAsync(adapter, hostInRead, stdout, stderr);
        await using (var hostWriter = new StreamWriter(hostInWrite, new UTF8Encoding(false)) { AutoFlush = true })
        {
            await hostWriter.WriteLineAsync("""{"type":"open","id":"1","cwd":"/repo","config":{"codex":{"thread":{"cwd":"/repo","sandbox":"read-only","ephemeral":true},"turn":{}}}}""");
            await hostWriter.WriteLineAsync("""{"type":"send","id":"2","text":"review","busy":false,"source":"user"}""");

            async Task<JsonObject> WaitForAskAsync(int index)
            {
                var dl = DateTimeOffset.UtcNow.AddSeconds(20);
                while (DateTimeOffset.UtcNow < dl)
                {
                    var found = stdout.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => JsonNode.Parse(l)!.AsObject())
                        .Where(m => m["type"]?.GetValue<string>() == "asked")
                        .ToList();
                    if (found.Count > index)
                    {
                        return found[index]["ask"]!.AsObject();
                    }

                    await Task.Delay(10);
                }

                throw new TimeoutException($"Timed out waiting for ask #{index}");
            }

            var ask0 = await WaitForAskAsync(0);
            Assert.Equal("permission", ask0["kind"]?.GetValue<string>());
            await hostWriter.WriteLineAsync(new JsonObject { ["type"] = "reply", ["id"] = "r1", ["ask_id"] = ask0["id"]!.GetValue<string>(), ["ask_kind"] = "permission", ["reply"] = "once" }.ToJsonString());

            var ask1 = await WaitForAskAsync(1);
            Assert.Equal("question", ask1["kind"]?.GetValue<string>());
            await hostWriter.WriteLineAsync(new JsonObject { ["type"] = "reply", ["id"] = "r2", ["ask_id"] = ask1["id"]!.GetValue<string>(), ["ask_kind"] = "question", ["reply"] = new JsonArray("dev") }.ToJsonString());

            var dl2 = DateTimeOffset.UtcNow.AddSeconds(20);
            while (!stdout.Snapshot().Contains("\"turn_ended\"", StringComparison.Ordinal) && DateTimeOffset.UtcNow < dl2)
            {
                await Task.Delay(10);
            }

            await hostWriter.WriteLineAsync("""{"type":"close","id":"3"}""");
        }

        hostInWrite.Dispose();
        await loopTask.WaitAsync(TimeSpan.FromSeconds(20));
        toServer.Dispose();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("accept", approvalDecision);
        Assert.Equal("dev", (userInputAnswers?["q1"]?["answers"] as JsonArray)?[0]?.GetValue<string>());
        var msgs = stdout.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "turn_ended" && m["reason"]?.GetValue<string>() == "error");
    }

    private sealed class SyncStringWriter : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _sb = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _sb.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                _sb.Append(value);
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _sb.ToString();
            }
        }
    }
}
