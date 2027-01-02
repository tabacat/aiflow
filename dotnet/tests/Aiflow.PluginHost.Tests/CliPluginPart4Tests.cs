using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginPart4Tests
{
    [Fact]
    public void PluginApiCurrent_Is19_AndAllows16To18()
    {
        Assert.Equal(new PluginApi(1, 9), PluginApi.Current);
        Assert.Null(new PluginApi(1, 6).Problem(PluginApi.Current));
        Assert.Null(new PluginApi(1, 7).Problem(PluginApi.Current));
        Assert.Null(new PluginApi(1, 8).Problem(PluginApi.Current));
        Assert.Null(new PluginApi(1, 9).Problem(PluginApi.Current));
        Assert.NotNull(new PluginApi(1, 10).Problem(PluginApi.Current));
    }

    [Fact]
    public async Task CliHostHandler_DispatchesCheckLaunch()
    {
        var handler = new CliHostHandler();
        handler.Register(new StubCli());
        handler.Started();

        var res = await handler.DispatchAsync("cli.check_launch", new JsonObject
        {
            ["work_folder"] = "/repo/untrusted",
            ["fixed_launch"] = false,
        }, CancellationToken.None) as JsonObject;

        Assert.NotNull(res);
        Assert.False(res["ok"]?.GetValue<bool>());
        Assert.False(res["trusted"]?.GetValue<bool>());
        Assert.Equal("untrusted", res["code"]?.GetValue<string>());
    }

    [Fact]
    public async Task CliAdapterHost_ForwardsApi18Fields()
    {
        var input = string.Join('\n',
            """{"type":"open","id":"1","cwd":"/repo","turn":3}""",
            """{"type":"compact","id":"2"}""",
            """{"type":"rewind","id":"3","thread_id":"t1","ref":"r1"}""",
            """{"type":"close","id":"4"}""") + "\n";

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAdapterHost.RunLoopAsync(new StubAdapter(), stdin, stdout, stderr);
        Assert.Equal(0, exit);

        var msgs = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();

        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "waiting" && m["value"]?.GetValue<bool>() == true);
        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "compacted" && m["unsupported"]?.GetValue<bool>() == true);
        Assert.Contains(msgs, m => m["type"]?.GetValue<string>() == "rewound"
            && m["error"]?.GetValue<string>() == "cannot rewind"
            && m["state"]?["k"]?.GetValue<int>() == 1);
        var ended = msgs.FirstOrDefault(m => m["type"]?.GetValue<string>() == "turn_ended");
        Assert.NotNull(ended);
        Assert.True(ended.ContainsKey("limit"));
        Assert.Null(ended["limit"]);
    }

    private sealed class StubCli : ICliIntegration
    {
        public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CliDetectResult { Installed = true });

        public Task<CliLaunchCheckResult> CheckLaunchAsync(CliLaunchCheckRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CliLaunchCheckResult { Ok = false, Trusted = false, Code = "untrusted", Error = "not trusted" });
    }

    private sealed class StubAdapter : ISessionAdapter
    {
        public Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
        {
            Assert.Equal(3, request.Turn);
            sink.SetWaiting(true);
            sink.TurnEnded("error", "boom", null, limit: null, limitKnown: true);
            return Task.FromResult(new AdapterOpened { ThreadId = "t1", SupportsCompact = true, SupportsRewind = true });
        }

        public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken) => Task.FromResult("sent");
        public Task InterruptAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken) => Task.FromResult<AdapterCompacted?>(new AdapterCompacted { Unsupported = true });
        public Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<AdapterRewound?>(new AdapterRewound { ThreadId = request.ThreadId, Rewound = false, Error = "cannot rewind", State = new JsonObject { ["k"] = 1 } });
        public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
