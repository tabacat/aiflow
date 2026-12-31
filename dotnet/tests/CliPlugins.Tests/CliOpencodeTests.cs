using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using CliOpencode;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
public sealed class CliOpencodeTests
{
    [Fact]
    public async Task ModelsAsync_StripsAnsiFiltersProviderSlashModelAndCaches()
    {
        var calls = 0;
        var plugin = new CliOpencodePlugin(
            run: (_, args, _, _, _) =>
            {
                calls++;
                return Task.FromResult((0, "\x1b[32mopencode-go/deepseek-v4\x1b[0m\nnot-a-model\nopenai/gpt-5\n", ""));
            },
            which: name => name == "opencode" ? "/usr/bin/opencode" : null);

        var r1 = await plugin.ModelsAsync(new CliModelsRequest { WorkFolder = "/repo" }, CancellationToken.None);
        Assert.Null(r1.Error);
        Assert.Equal(["openai/gpt-5", "opencode-go/deepseek-v4"], r1.Models.Select(m => m.Id).ToArray());
        Assert.Equal(1, calls);

        var r2 = await plugin.ModelsAsync(new CliModelsRequest { WorkFolder = "/repo" }, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal(2, r2.Models.Count);
    }

    [Fact]
    public async Task PrepareSessionAndReview_WritesOpencodeJsonForV1AndV2()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-clioc-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var plugin = new CliOpencodePlugin(
                run: (_, args, _, _, _) => Task.FromResult(args[0] == "--version" ? (0, "2.1.0", "") : (0, "--variant", "")),
                which: name => name == "opencode" ? "/usr/bin/opencode" : null,
                pluginFolder: "/plugins/cli-opencode");

            var session = await plugin.PrepareSessionAsync(new CliSessionRequest
            {
                SessionId = "s-oc",
                WorkFolder = dir,
                JobDir = Path.Combine(dir, "job"),
                AiflowArgv = ["/bin/takt"],
                Model = "opencode-go/deepseek-v4",
                Effort = "high",
                McpServers = [new CliMcpServer { Name = "takt_run", Command = "/bin/takt", Args = ["agent-run"], TimeoutSeconds = 90 }],
            }, CancellationToken.None);

            Assert.Null(session.Error);
            Assert.Equal("adapter", session.Harness);
            Assert.Equal("takt_run", session.AdapterConfig?["wait_mcp"]?.GetValue<string>());
            var sessionCfgPath = session.Env?["OPENCODE_CONFIG"];
            Assert.True(File.Exists(sessionCfgPath));
            var sessionPerms = JsonNode.Parse(File.ReadAllText(sessionCfgPath!))?["permissions"] as JsonArray;
            Assert.NotNull(sessionPerms);
            Assert.All(sessionPerms!.OfType<JsonObject>(), r =>
            {
                Assert.NotNull(r["action"]);
                Assert.NotNull(r["resource"]);
                Assert.NotNull(r["effect"]);
                Assert.Null(r["tool"]);
                Assert.Null(r["pattern"]);
            });

            var review = await plugin.PrepareReviewAsync(new CliReviewRequest
            {
                SessionId = "r-oc",
                WorkFolder = dir,
                JobDir = Path.Combine(dir, "rev"),
                AiflowArgv = ["/bin/takt"],
                Agent = "takt-reviewer",
                SystemPrompt = "Review carefully.",
            }, CancellationToken.None);

            Assert.Null(review.Error);
            Assert.Equal("1", review.Env?["OPENCODE_DISABLE_PROJECT_CONFIG"]);
            var cfgPath = review.Env?["OPENCODE_CONFIG"];
            Assert.True(File.Exists(cfgPath));
            var cfgJson = File.ReadAllText(cfgPath!);
            Assert.Contains("\"git diff\"", cfgJson, StringComparison.Ordinal);
            var revPerms = JsonNode.Parse(cfgJson)?["agents"]?["takt-reviewer"]?["permissions"] as JsonArray;
            Assert.NotNull(revPerms);
            Assert.All(revPerms!.OfType<JsonObject>(), r =>
            {
                Assert.NotNull(r["action"]);
                Assert.NotNull(r["resource"]);
                Assert.NotNull(r["effect"]);
                Assert.Null(r["tool"]);
                Assert.Null(r["pattern"]);
            });
            Assert.Contains("\"git diff *\"", cfgJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpencodeSessionAdapter_V2OpenWaitMcpEventsFormReplyContextAndResync()
    {
        JsonObject? postedFormAnswer = null;
        JsonObject? postedModel = null;
        var adapter = new OpencodeSessionAdapter("http://127.0.0.1:19998", "secret", () => new FakeOpencodeHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/model", StringComparison.Ordinal))
            {
                return JsonResp("""{"data":[{"providerID":"opencode-go","id":"deepseek-v4","limit":{"context":200000}}]}""");
            }

            if (path.StartsWith("/api/mcp", StringComparison.Ordinal))
            {
                return JsonResp("""{"data":[{"name":"takt_run","status":{"status":"connected"}}]}""");
            }

            if (req.Method == HttpMethod.Post && path == "/api/session")
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                postedModel = JsonNode.Parse(body)?["model"] as JsonObject;
                return JsonResp("""{"data":{"id":"v2-sess-1"}}""");
            }

            if (path == "/api/event")
            {
                var sse = string.Join('\n',
                    "data: {\"type\":\"session.execution.started\",\"data\":{\"sessionID\":\"v2-sess-1\"}}",
                    "",
                    "data: {\"type\":\"session.tool.input.started\",\"data\":{\"sessionID\":\"v2-sess-1\",\"id\":\"call-1\",\"name\":\"edit\"}}",
                    "",
                    "data: {\"type\":\"session.tool.called\",\"data\":{\"sessionID\":\"v2-sess-1\",\"id\":\"call-1\",\"input\":{\"file_path\":\"a.cs\"}}}",
                    "",
                    "data: {\"type\":\"session.tool.success\",\"data\":{\"sessionID\":\"v2-sess-1\",\"id\":\"call-1\",\"content\":\"ok\",\"metadata\":{\"filediff\":{\"file\":\"a.cs\",\"additions\":2,\"deletions\":1}}}}",
                    "",
                    "data: {\"type\":\"session.text.ended\",\"data\":{\"sessionID\":\"v2-sess-1\",\"assistantMessageID\":\"msg-1\",\"ordinal\":0,\"text\":\"All done\"}}",
                    "",
                    "data: {\"type\":\"form.created\",\"data\":{\"sessionID\":\"v2-sess-1\",\"form\":{\"id\":\"form-1\",\"title\":\"Choose\",\"fields\":[{\"key\":\"env\",\"title\":\"Env\",\"description\":\"Pick env\",\"options\":[{\"label\":\"prod\",\"description\":\"Production\"}]}]}}}",
                    "",
                    "data: {\"type\":\"session.execution.succeeded\",\"data\":{\"sessionID\":\"v2-sess-1\"}}",
                    "",
                    "");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            if (path == "/api/session/v2-sess-1/form/form-1/reply")
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                postedFormAnswer = JsonNode.Parse(body)?["answer"] as JsonObject;
                return JsonResp("""{}""");
            }

            if (path.StartsWith("/api/experimental/session/v2-sess-1/context/usage", StringComparison.Ordinal))
            {
                return JsonResp("""{"data":{"estimatedTotal":42000,"window":{"limit":200000,"compactionTrigger":180000,"reserve":10000},"buckets":[{"id":"system","tokens":5000},{"id":"skills","tokens":2000,"items":[{"label":"deploy","tokens":2000}]}]}}""");
            }

            if (path == "/api/session/v2-sess-1/message")
            {
                return JsonResp("""{"data":[{"type":"idle","outcome":"completed","time":{"created":1000}},{"type":"assistant","id":"msg-missed","content":[{"type":"text","text":"Recovered text"}],"tokens":{"input":100,"output":20,"cache":{"read":0,"write":0}},"cost":0.01,"time":{"completed":999}}]}""");
            }

            return JsonResp("""{}""");
        }));

        var events = new List<JsonObject>();
        var asks = new List<JsonObject>();
        var sink = new RecordingSink(events, asks);
        var opened = await adapter.OpenAsync(new AdapterOpenRequest
        {
            Cwd = "/repo",
            Config = new JsonObject { ["major"] = 2, ["model"] = "opencode-go/deepseek-v4", ["variant"] = "high", ["wait_mcp"] = "takt_run" },
        }, sink, CancellationToken.None);

        Assert.Equal("v2-sess-1", opened.ThreadId);
        Assert.Equal("deepseek-v4", postedModel?["id"]?.GetValue<string>());
        Assert.Equal("opencode-go", postedModel?["providerID"]?.GetValue<string>());
        Assert.Equal("high", postedModel?["variant"]?.GetValue<string>());

        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (asks.Count == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        var ask = Assert.Single(asks);
        Assert.Equal("form-1", ask["id"]?.GetValue<string>());
        Assert.Equal("question", ask["kind"]?.GetValue<string>());
        var q = Assert.Single((ask["questions"] as JsonArray)!.OfType<JsonObject>());
        Assert.Equal("env", q["key"]?.GetValue<string>());

        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = "form-1",
            AskKind = "question",
            Reply = JsonValue.Create("prod"),
            Ask = ask,
        }, CancellationToken.None);
        Assert.Equal("prod", postedFormAnswer?["env"]?.GetValue<string>());

        Assert.Contains(events, e => e["kind"]?.GetValue<string>() == "tool" && e["name"]?.GetValue<string>() == "edit" && e["status"]?.GetValue<string>() == "done" && e["diff"] is JsonArray);
        Assert.Contains(events, e => e["kind"]?.GetValue<string>() == "text" && e["id"]?.GetValue<string>() == "msg-1:t0" && e["text"]?.GetValue<string>() == "All done");

        var ctx = await adapter.ContextUsageAsync(CancellationToken.None);
        Assert.NotNull(ctx);
        Assert.Equal(42000, ctx["used"]?.GetValue<int>());
        Assert.Equal(200000, ctx["window"]?.GetValue<int>());
        Assert.Equal(180000, ctx["threshold"]?.GetValue<int>());
        var cats = ctx["categories"] as JsonArray;
        Assert.NotNull(cats);
        Assert.Contains(cats.OfType<JsonObject>(), c => c["key"]?.GetValue<string>() == "opencode:system" && c["tokens"]?.GetValue<int>() == 5000);
        Assert.Contains(cats.OfType<JsonObject>(), c => c["key"]?.GetValue<string>() == "autocompact_buffer" && c["tokens"]?.GetValue<int>() == 10000);

        await adapter.ResyncAsync(CancellationToken.None);
        Assert.Contains(events, e => e["kind"]?.GetValue<string>() == "text" && e["id"]?.GetValue<string>() == "msg-missed:t0" && e["text"]?.GetValue<string>() == "Recovered text");

        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public void V1QuestionAskAndEstimatedContext_UseCanonicalSchema()
    {
        var ask = OpencodeSessionAdapter.BuildV1QuestionAsk(new JsonObject
        {
            ["id"] = "q-req-1",
            ["questions"] = new JsonArray(new JsonObject
            {
                ["header"] = "Mode",
                ["question"] = "Pick mode?",
                ["options"] = new JsonArray(new JsonObject { ["label"] = "fast", ["description"] = "Quick" }),
            }),
        });
        Assert.Equal("q-req-1", ask["id"]?.GetValue<string>());
        var q = Assert.Single((ask["questions"] as JsonArray)!.OfType<JsonObject>());
        Assert.Equal("q0", q["key"]?.GetValue<string>());
        Assert.Equal("Pick mode?", q["text"]?.GetValue<string>());
        Assert.Equal("fast", (q["options"] as JsonArray)?[0]?.GetValue<string>());

        var ctx = OpencodeSessionAdapter.EstimateContext(new JsonArray(new JsonObject
        {
            ["info"] = new JsonObject { ["tokens"] = new JsonObject { ["input"] = 1000, ["cache"] = new JsonObject { ["read"] = 500, ["write"] = 0 } } },
            ["parts"] = new JsonArray(new JsonObject { ["text"] = "hello world" }),
        }), 200_000);
        Assert.NotNull(ctx);
        var cats = (ctx["categories"] as JsonArray)!.OfType<JsonObject>().ToList();
        Assert.All(cats, c => Assert.NotNull(c["key"]?.GetValue<string>()));
    }

    [Fact]
    public async Task OpencodeSessionAdapter_V1PermissionReplyQuestionPaddingAndMidTurnSteer()
    {
        JsonObject? postedPerm = null;
        JsonArray? postedAnswers = null;
        using var sseWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        using var sseRead = new AnonymousPipeClientStream(PipeDirection.In, sseWrite.GetClientHandleAsString());
        var sseConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var adapter = new OpencodeSessionAdapter("http://127.0.0.1:19997", "secret", () => new FakeOpencodeHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/config/providers", StringComparison.Ordinal))
            {
                return JsonResp("""{"providers":[]}""");
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/session?", StringComparison.Ordinal))
            {
                return JsonResp("""{"id":"v1-s1"}""");
            }

            if (path.StartsWith("/event", StringComparison.Ordinal))
            {
                sseConnected.TrySetResult();
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(sseRead),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return resp;
            }

            if (path.StartsWith("/permission/perm-1/reply", StringComparison.Ordinal))
            {
                postedPerm = JsonNode.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult()) as JsonObject;
                return JsonResp("""{}""");
            }

            if (path.StartsWith("/question/q-multi/reply", StringComparison.Ordinal))
            {
                postedAnswers = JsonNode.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult())?["answers"] as JsonArray;
                return JsonResp("""{}""");
            }

            return JsonResp("""{}""");
        }));

        var events = new List<JsonObject>();
        var asks = new List<JsonObject>();
        var sink = new RecordingSink(events, asks);
        await adapter.OpenAsync(new AdapterOpenRequest { Cwd = "/repo", Config = new JsonObject { ["major"] = 1 } }, sink, CancellationToken.None);
        await sseConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await adapter.SendAsync(new AdapterSendRequest { Text = "first", Busy = false, Source = "user" }, CancellationToken.None);

        var sseWriter = new StreamWriter(sseWrite, new UTF8Encoding(false)) { AutoFlush = true };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
        await sseWriter.WriteLineAsync($"data: {{\"type\":\"message.updated\",\"properties\":{{\"sessionID\":\"v1-s1\",\"info\":{{\"id\":\"u-first\",\"role\":\"user\",\"time\":{{\"created\":{now}}}}}}}}}");
        await sseWriter.WriteLineAsync();
        await sseWriter.WriteLineAsync("data: {\"type\":\"permission.asked\",\"properties\":{\"sessionID\":\"v1-s1\",\"id\":\"perm-1\",\"title\":\"Run bash\"}}");
        await sseWriter.WriteLineAsync();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (asks.Count == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        // Mid-turn steer (Busy = true) must preserve the active turnRef
        await adapter.SendAsync(new AdapterSendRequest { Text = "steer", Busy = true, Source = "user" }, CancellationToken.None);
        await sseWriter.WriteLineAsync("data: {\"type\":\"session.status\",\"properties\":{\"sessionID\":\"v1-s1\",\"status\":{\"type\":\"busy\"}}}");
        await sseWriter.WriteLineAsync();

        var refDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (sink.TurnStartedRefs.Count == 0 && DateTimeOffset.UtcNow < refDeadline)
        {
            await Task.Delay(10);
        }

        Assert.Contains("u-first", sink.TurnStartedRefs);

        var permAsk = Assert.Single(asks);
        Assert.Equal("permission", permAsk["kind"]?.GetValue<string>());
        await adapter.ReplyAsync(new AdapterReplyRequest { AskId = "perm-1", AskKind = "permission", Reply = JsonValue.Create("once") }, CancellationToken.None);
        Assert.Equal("once", postedPerm?["reply"]?.GetValue<string>());

        // V1 multi-question reply splits multi-select choices and preserves custom comma text as one entry
        var multiAsk = OpencodeSessionAdapter.BuildV1QuestionAsk(new JsonObject
        {
            ["id"] = "q-multi",
            ["questions"] = new JsonArray(
                new JsonObject { ["header"] = "Q1", ["question"] = "First?", ["multiple"] = true, ["options"] = new JsonArray(new JsonObject { ["label"] = "A" }, new JsonObject { ["label"] = "B" }) },
                new JsonObject { ["header"] = "Q2", ["question"] = "Second?", ["multiple"] = true, ["options"] = new JsonArray(new JsonObject { ["label"] = "A" }) },
                new JsonObject { ["header"] = "Q3", ["question"] = "Third?", ["options"] = new JsonArray(new JsonObject { ["label"] = "C" }) }),
        });
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = "q-multi",
            AskKind = "question",
            Reply = new JsonArray("A, B", "custom A, text", string.Empty),
            Ask = multiAsk,
        }, CancellationToken.None);
        Assert.NotNull(postedAnswers);
        Assert.Equal(3, postedAnswers.Count);
        Assert.Equal(["A", "B"], (postedAnswers[0] as JsonArray)!.Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(["custom A, text"], (postedAnswers[1] as JsonArray)!.Select(n => n!.GetValue<string>()).ToArray());
        Assert.Empty((postedAnswers[2] as JsonArray)!);

        // Single-answer reply to a multi-question ask pads missing answers with empty arrays
        postedAnswers = null;
        await adapter.ReplyAsync(new AdapterReplyRequest
        {
            AskId = "q-multi",
            AskKind = "question",
            Reply = JsonValue.Create("A"),
            Ask = multiAsk,
        }, CancellationToken.None);
        Assert.NotNull(postedAnswers);
        Assert.Equal(3, postedAnswers.Count);
        Assert.Equal(["A"], (postedAnswers[0] as JsonArray)!.Select(n => n!.GetValue<string>()).ToArray());
        Assert.Empty((postedAnswers[1] as JsonArray)!);
        Assert.Empty((postedAnswers[2] as JsonArray)!);

        await sseWriter.DisposeAsync();
        await adapter.CloseAsync(CancellationToken.None);
    }

    [Fact]
    public async Task HarnessInstallStatusAndMcpInstall_RespectTaktHomeAndOpencodeConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-ocharness-" + Guid.NewGuid().ToString("N")[..8]);
        var shared = Path.Combine(dir, "shared");
        var cfgFile = Path.Combine(dir, "opencode.json");
        Directory.CreateDirectory(Path.Combine(shared, "skills", "demo"));
        File.WriteAllText(Path.Combine(shared, "skills", "demo", "SKILL.md"), "# demo");
        File.WriteAllText(Path.Combine(shared, "TAKT.md"), "# takt");

        var prevTaktHome = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        var prevCfg = Environment.GetEnvironmentVariable("OPENCODE_CONFIG");
        Environment.SetEnvironmentVariable("TAKT_HOME", dir);
        Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
        Environment.SetEnvironmentVariable("OPENCODE_CONFIG", cfgFile);
        try
        {
            var plugin = new CliOpencodePlugin(
                run: (_, _, _, _, _) => Task.FromResult((0, "2.0.0", "")),
                which: name => name == "opencode" ? "/usr/bin/opencode" : null);

            var install = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
            {
                HarnessId = "opencode",
                AiflowArgv = ["/bin/takt"],
                SharedAssetsDir = shared,
            }, CancellationToken.None);
            Assert.True(install.Ok);
            Assert.True(install.Changed);
            Assert.True(File.Exists(cfgFile));

            var expectedDir = Path.GetDirectoryName(typeof(CliOpencodePlugin).Assembly.Location)!;
            var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

            var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "opencode" }, CancellationToken.None);
            Assert.True(status.Installed);
            Assert.True(status.UpToDate);
            Assert.Equal(expectedVersion, status.InstalledVersion);
            Assert.Equal(expectedVersion, status.AvailableVersion);

            var mcp = await plugin.McpInstallAsync(new CliMcpInstallRequest { AiflowArgv = ["/bin/takt"] }, CancellationToken.None);
            Assert.True(mcp.Ok);
            Assert.False(mcp.Changed);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTaktHome);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
            Environment.SetEnvironmentVariable("OPENCODE_CONFIG", prevCfg);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HarnessUpdate_CleansStaleFilesTracksVersionAndNormalizesTrailingSlash()
    {
        var expectedDir = Path.GetDirectoryName(typeof(CliOpencodePlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

        var dir = Path.Combine(Path.GetTempPath(), "takt-ocver-" + Guid.NewGuid().ToString("N")[..8]);
        var shared = Path.Combine(dir, "shared");
        var cfgFile = Path.Combine(dir, "opencode.json");
        var stagedDir = Path.Combine(dir, "plugins", "opencode");
        Directory.CreateDirectory(Path.Combine(shared, "skills", "demo"));
        File.WriteAllText(Path.Combine(shared, "skills", "demo", "SKILL.md"), "# demo");
        File.WriteAllText(Path.Combine(shared, "TAKT.md"), "# takt");

        Directory.CreateDirectory(stagedDir);
        File.WriteAllText(Path.Combine(stagedDir, "AIFLOW.md"), "# stale");
        File.WriteAllText(Path.Combine(stagedDir, "takt-version"), "1.0.0\n");

        var skillsWithSlash = Path.Combine(stagedDir, "skills").Replace('\\', '/') + "/";
        File.WriteAllText(cfgFile, new JsonObject
        {
            ["skills"] = new JsonObject
            {
                ["paths"] = new JsonArray(skillsWithSlash),
            },
        }.ToJsonString());

        var prevTaktHome = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        var prevCfg = Environment.GetEnvironmentVariable("OPENCODE_CONFIG");
        Environment.SetEnvironmentVariable("TAKT_HOME", dir);
        Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
        Environment.SetEnvironmentVariable("OPENCODE_CONFIG", cfgFile);
        try
        {
            var plugin = new CliOpencodePlugin(
                run: (_, _, _, _, _) => Task.FromResult((0, "2.0.0", "")),
                which: name => name == "opencode" ? "/usr/bin/opencode" : null);

            var before = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "opencode" }, CancellationToken.None);
            Assert.True(before.Installed);
            Assert.False(before.UpToDate);
            Assert.Equal("1.0.0", before.InstalledVersion);
            Assert.Equal(expectedVersion, before.AvailableVersion);

            var update = await plugin.HarnessUpdateAsync(new CliHarnessActionRequest
            {
                HarnessId = "opencode",
                AiflowArgv = ["/bin/takt"],
                SharedAssetsDir = shared,
            }, CancellationToken.None);
            Assert.True(update.Ok, update.Error);
            Assert.False(File.Exists(Path.Combine(stagedDir, "AIFLOW.md")));
            Assert.Equal(expectedVersion, File.ReadAllText(Path.Combine(stagedDir, "takt-version")).Trim());

            var root = JsonNode.Parse(File.ReadAllText(cfgFile))!.AsObject();
            var paths = root["skills"]!["paths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Single(paths);

            var after = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "opencode" }, CancellationToken.None);
            Assert.True(after.Installed);
            Assert.True(after.UpToDate);
            Assert.Equal(expectedVersion, after.InstalledVersion);
            Assert.Equal(expectedVersion, after.AvailableVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTaktHome);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
            Environment.SetEnvironmentVariable("OPENCODE_CONFIG", prevCfg);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HarnessInstall_RemovesLegacyAiflowEntries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-oclegacy-" + Guid.NewGuid().ToString("N")[..8]);
        var shared = Path.Combine(dir, "shared");
        var cfgFile = Path.Combine(dir, "opencode.json");
        Directory.CreateDirectory(Path.Combine(shared, "skills", "demo"));
        File.WriteAllText(Path.Combine(shared, "skills", "demo", "SKILL.md"), "# demo");
        File.WriteAllText(Path.Combine(shared, "TAKT.md"), "# takt");
        File.WriteAllText(cfgFile, """
            {
              "mcp": {
                "other": { "type": "local", "command": ["other"] },
                "aiflow": { "type": "local", "command": ["aiflow", "mcp"] }
              },
              "agent": {
                "aiflow": { "description": "old", "mode": "primary", "prompt": "{file:C:/Users/me/.aiflow/plugins/opencode/AIFLOW.md}" }
              },
              "skills": {
                "paths": [
                  "C:/Users/me/.aiflow/plugins/opencode/skills",
                  "C:/custom/skills"
                ]
              }
            }
            """);

        var prevTaktHome = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        var prevCfg = Environment.GetEnvironmentVariable("OPENCODE_CONFIG");
        Environment.SetEnvironmentVariable("TAKT_HOME", dir);
        Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
        Environment.SetEnvironmentVariable("OPENCODE_CONFIG", cfgFile);
        try
        {
            var plugin = new CliOpencodePlugin(
                run: (_, _, _, _, _) => Task.FromResult((0, "2.0.0", "")),
                which: name => name == "opencode" ? "/usr/bin/opencode" : null);

            var install = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
            {
                HarnessId = "opencode",
                AiflowArgv = ["/bin/takt"],
                SharedAssetsDir = shared,
            }, CancellationToken.None);
            Assert.True(install.Ok);
            Assert.True(install.Changed);

            var root = JsonNode.Parse(File.ReadAllText(cfgFile))!.AsObject();
            Assert.Null(root["mcp"]?["aiflow"]);
            Assert.NotNull(root["mcp"]?["takt"]);
            Assert.NotNull(root["mcp"]?["other"]);
            Assert.Null(root["agent"]?["aiflow"]);
            Assert.NotNull(root["agent"]?["takt"]);
            var paths = root["skills"]!["paths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.DoesNotContain(paths, p => p.Contains(".aiflow", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("C:/custom/skills", paths);
            Assert.Contains(paths, p => p.EndsWith("/plugins/opencode/skills", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTaktHome);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
            Environment.SetEnvironmentVariable("OPENCODE_CONFIG", prevCfg);
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class RecordingSink(List<JsonObject> parts, List<JsonObject> asks) : IAdapterSink
    {
        public List<string?> TurnStartedRefs { get; } = [];
        public void TurnStarted(string? turnRef = null) => TurnStartedRefs.Add(turnRef);
        public void Part(JsonObject partEvent) => parts.Add(partEvent);
        public void Asked(JsonObject ask) => asks.Add(ask);
        public void Answered(string askId, string reply) { }
        public void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null) { }
        public void State(JsonObject patch) { }
        public void Delivered(string text, string source) { }
        public Task<bool> FreeAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public void Reconnecting(string error) { }
        public Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [Fact]
    public async Task OpencodeSessionAdapter_V1OpenSendForkAndSummarizeOverCliAdapterHost()
    {
        var requests = new List<(string Method, string Path)>();
        var adapter = new OpencodeSessionAdapter("http://127.0.0.1:19999", "secret", () => new FakeOpencodeHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add((req.Method.Method, path));
            if (path.StartsWith("/event", StringComparison.Ordinal))
            {
                var sse = "data: {\"type\":\"session.idle\",\"properties\":{\"sessionID\":\"sess-1\"}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            if (path.StartsWith("/config/providers", StringComparison.Ordinal))
            {
                return JsonResp("""{"providers":[{"id":"opencode-go","models":{"deepseek-v4":{"limit":{"context":200000}}}}]}""");
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/session?", StringComparison.Ordinal))
            {
                return JsonResp("""{"id":"sess-1"}""");
            }

            if (path.StartsWith("/session/sess-1/fork", StringComparison.Ordinal))
            {
                return JsonResp("""{"id":"sess-2"}""");
            }

            if (path.StartsWith("/session/sess-2/message", StringComparison.Ordinal))
            {
                return JsonResp("""[{"info":{"id":"m1"}}]""");
            }

            if (path.Contains("/summarize?", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return JsonResp("""{}""");
        }));

        var inputLines = string.Join('\n',
            """{"type":"open","id":"1","cwd":"/repo","config":{"major":1,"model":"opencode-go/deepseek-v4"}}""",
            """{"type":"send","id":"2","text":"hello","busy":false,"source":"user"}""",
            """{"type":"compact","id":"3"}""",
            """{"type":"rewind","id":"4","thread_id":"sess-1","ref":"m2"}""",
            """{"type":"close","id":"5"}""") + "\n";

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(inputLines));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAdapterHost.RunLoopAsync(adapter, stdin, stdout, stderr);
        Assert.Equal(0, exit);

        var replies = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();

        Assert.Contains(replies, r => r["type"]?.GetValue<string>() == "opened" && r["thread_id"]?.GetValue<string>() == "sess-1");
        Assert.Contains(replies, r => r["type"]?.GetValue<string>() == "compacted" && r["unsupported"]?.GetValue<bool>() == true);
        Assert.Contains(replies, r => r["type"]?.GetValue<string>() == "rewound" && r["thread_id"]?.GetValue<string>() == "sess-2" && r["rewound"]?.GetValue<bool>() == true);
    }

    [Fact]
    public async Task LimitsAsync_MapsOpencodeGoUsageAndErrors()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-oclim-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var plugin = new CliOpencodePlugin(
                run: (_, _, _, _, _) => Task.FromResult((0, "", "")),
                which: _ => null,
                httpFactory: () => new FakeOpencodeHandler(_ => JsonResp(
                    """{"usage":{"rolling":{"percent":25,"resetsAt":"2026-12-30T05:00:00Z"},"weekly":{"percent":10,"resetsAt":"2027-01-05T00:00:00Z"}}}""")));

            var noKey = await plugin.LimitsAsync(new CliLimitsRequest { Home = dir }, CancellationToken.None);
            Assert.Equal("no_key", noKey?.State);

            File.WriteAllText(Path.Combine(dir, "opencode-go.key"), "go-secret-key");
            var ok = await plugin.LimitsAsync(new CliLimitsRequest { Home = dir }, CancellationToken.None);
            Assert.Equal("ok", ok?.State);
            Assert.Equal("go-secret-key", ok?.AccountId);
            Assert.Equal(2, ok?.Windows.Count);

            File.WriteAllText(Path.Combine(dir, "opencode-go.key"), "bad key\nwith newline");
            var invalidKey = await plugin.LimitsAsync(new CliLimitsRequest { Home = dir }, CancellationToken.None);
            Assert.Equal("unauthorized", invalidKey?.State);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeOpencodeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
