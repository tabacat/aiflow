using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using CliOpencode;

namespace CliPlugins.Tests;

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
        var dir = Path.Combine(Path.GetTempPath(), "aiflow-clioc-test-" + Guid.NewGuid().ToString("N")[..8]);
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
                AiflowArgv = ["/bin/aiflow"],
                Model = "opencode-go/deepseek-v4",
                Effort = "high",
                McpServers = [new CliMcpServer { Name = "aiflow_run", Command = "/bin/aiflow", Args = ["agent-run"], TimeoutSeconds = 90 }],
            }, CancellationToken.None);

            Assert.Null(session.Error);
            Assert.Equal("adapter", session.Harness);
            Assert.Equal("aiflow_run", session.AdapterConfig?["wait_mcp"]?.GetValue<string>());
            Assert.True(File.Exists(session.Env?["OPENCODE_CONFIG"]));

            var review = await plugin.PrepareReviewAsync(new CliReviewRequest
            {
                SessionId = "r-oc",
                WorkFolder = dir,
                JobDir = Path.Combine(dir, "rev"),
                AiflowArgv = ["/bin/aiflow"],
                Agent = "aiflow-reviewer",
                SystemPrompt = "Review carefully.",
            }, CancellationToken.None);

            Assert.Null(review.Error);
            Assert.Equal("1", review.Env?["OPENCODE_DISABLE_PROJECT_CONFIG"]);
            Assert.True(File.Exists(review.Env?["OPENCODE_CONFIG"]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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

            if (path.StartsWith("/session/sess-1/summarize", StringComparison.Ordinal))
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
        var dir = Path.Combine(Path.GetTempPath(), "aiflow-oclim-test-" + Guid.NewGuid().ToString("N")[..8]);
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
