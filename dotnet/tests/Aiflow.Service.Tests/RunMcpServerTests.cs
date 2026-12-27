using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Service.Mcp;
using Aiflow.Service.Plugins;
using Aiflow.Tools.Sessions;

namespace Aiflow.Service.Tests;

/// <summary>The MCP server of a run against the pipe of the runs, whose answers the test gives.</summary>
public sealed class RunMcpServerTests : ServiceCase
{
    private const string Schema = """{"$ref":"#/$defs/report","$defs":{"report":{"type":"object"}}}""";

    private readonly ConcurrentQueue<JsonObject> _requests = new();
    private readonly List<IDisposable> _open = [];

    public override void Dispose()
    {
        Assert.All(_open, o => o.Dispose());
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static AgentRun Run(string format = AgentRun.Json) => new()
    {
        Plugin = "acme",
        Agent = "analyst",
        Access = AgentAccess.Read,
        Tools =
        [
            new AgentRunTool("idea", "acme", "idea", "Finds an idea", JsonNode.Parse("""{"type":"object","properties":{"number":{"type":"integer"}}}""") as JsonObject, 20),
            new AgentRunTool("slow", "acme", "slow", "Takes long", null, 60),
        ],
        Format = format,
        SecretSha256 = AgentRun.HashOf("s"),
    };

    // the service: `started` is agreed, a call gets the answer of the test
    private AgentRunChannel Service(Func<JsonObject, CancellationToken, Task<ToolResult>> answer)
    {
        var channel = new AgentRunChannel(ServiceInstance.RunPipeName(Home), (request, stop) =>
        {
            _requests.Enqueue(request);
            return JsonRead.Str(request["cmd"]) == AgentRunCalls.Started ? Task.FromResult(ToolResult.Ok(string.Empty)) : answer(request, stop);
        });
        channel.Start();
        _open.Add(channel);
        return channel;
    }

    private Client Connect(TimeSpan? wait = null)
    {
        var client = new Client(new RunMcpServer(Home, Root, "paint", "s", Run(), JsonNode.Parse(Schema), wait ?? TimeSpan.FromSeconds(20)));
        _open.Add(client);
        return client;
    }

    private static string Text(JsonObject answer) => JsonRead.Str(answer["result"]!["content"]![0]!["text"]);

    private static bool IsError(JsonObject answer) => JsonRead.Truthy(answer["result"]!["isError"]);

    [Fact]
    public void The_handshake_and_the_list_need_no_service()
    {
        var client = Connect(TimeSpan.FromMilliseconds(100));

        client.Send(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
        var hello = client.Next()["result"]!;
        Assert.Equal(("2025-06-18", "aiflow_run"), (JsonRead.Str(hello["protocolVersion"]), JsonRead.Str(hello["serverInfo"]!["name"])));

        client.Send(2, "tools/list");
        var tools = (JsonArray)client.Next()["result"]!["tools"]!;
        Assert.Equal(["idea", "slow", "submit_result"], tools.Select(t => JsonRead.Str(t!["name"])));
        Assert.Equal("integer", JsonRead.Str(tools[0]!["inputSchema"]!["properties"]!["number"]!["type"]));
        Assert.Equal("object", JsonRead.Str(tools[1]!["inputSchema"]!["type"])); // a tool without arguments has a schema too

        // the schema of the plugin is a part of that of the tool; its references still find their target
        Assert.Equal("""{"type":"object","properties":{"result":{"$ref":"#/$defs/report"}},"required":["result"],"additionalProperties":false,"$defs":{"report":{"type":"object"}}}""",
            tools[2]!["inputSchema"]!.ToJsonString());

        client.Send(3, "resources/list");
        Assert.Equal(-32601, JsonRead.Int(client.Next()["error"]!["code"]));
    }

    [Theory]
    [InlineData(AgentRun.Markdown)]
    [InlineData(AgentRun.PlainText)]
    public void The_result_of_another_format_is_a_text(string format)
    {
        var tool = new RunMcpServer(Home, Root, "paint", "s", Run(format), null).ToolList()[^1]!;

        Assert.Equal("string", JsonRead.Str(tool["inputSchema"]!["properties"]!["result"]!["type"]));
    }

    [Fact]
    public void Calls_run_side_by_side_and_a_ping_is_answered_meanwhile()
    {
        var first = new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Service(async (request, _) => JsonRead.Str(request["tool"]) == "slow" ? await first.Task : ToolResult.Fail("no such idea"));
        var client = Connect();

        client.Call("a", "slow", []);
        client.Send(2, "ping");
        Assert.Equal("2", client.Next()["id"]!.ToJsonString());
        client.Call("b", "idea", new JsonObject { ["number"] = 7 });
        var second = client.Next();
        Assert.Equal(("b", "no such idea", true), (JsonRead.Str(second["id"]), Text(second), IsError(second)));
        first.SetResult(ToolResult.Ok("done"));
        var slow = client.Next();
        Assert.Equal(("a", "done", false), (JsonRead.Str(slow["id"]), Text(slow), IsError(slow)));

        var request = _requests.Single(r => JsonRead.Str(r["tool"]) == "idea");
        Assert.Equal(AgentRunCalls.Request(AgentRunCalls.Call, Root, "paint", "s", "idea", new JsonObject { ["number"] = 7 }).ToJsonString(), request.ToJsonString());
    }

    [Fact]
    public void A_long_call_with_a_long_answer_comes_whole()
    {
        var text = string.Concat(Enumerable.Repeat("строка\n", 100_000 / 7));
        Service(async (_, stop) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(6), stop);
            return ToolResult.Ok(text);
        });
        var client = Connect();

        client.Call(1, "slow", []);

        Assert.Equal(text, Text(client.Next()));
    }

    [Fact]
    public void A_service_that_comes_later_gets_the_call_and_the_start()
    {
        var client = Connect();
        client.Send(1, "initialize");
        client.Next();
        client.Call(2, "idea", []);
        Thread.Sleep(1500);

        Service((_, _) => Task.FromResult(ToolResult.Ok("late")));

        Assert.Equal("late", Text(client.Next()));
        Assert.True(SpinWait.SpinUntil(() => _requests.Any(r => JsonRead.Str(r["cmd"]) == AgentRunCalls.Started), TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void Without_a_service_the_agent_hears_it()
    {
        var client = Connect(TimeSpan.FromMilliseconds(300));
        client.Call(1, "idea", []);

        var answer = client.Next();
        Assert.True(IsError(answer));
        Assert.Contains("служба aiflow не отвечает", Text(answer), StringComparison.Ordinal);
    }

    [Fact]
    public void A_connection_that_breaks_during_a_call_is_an_error_and_not_a_second_call()
    {
        AgentRunChannel? service = null;
        service = Service(async (request, stop) =>
        {
            _ = Task.Run(service!.Dispose, CancellationToken.None); // the service ends in the middle of the call
            await Task.Delay(Timeout.Infinite, stop);
            return ToolResult.Ok("never");
        });
        var client = Connect();

        client.Call(1, "idea", []);

        var answer = client.Next();
        Assert.True(IsError(answer));
        Assert.Contains("прервалась", Text(answer), StringComparison.Ordinal);
        Service((_, _) => Task.FromResult(ToolResult.Ok("again")));
        Thread.Sleep(500);
        Assert.Single(_requests, r => JsonRead.Str(r["cmd"]) == AgentRunCalls.Call);
    }

    [Fact]
    public void A_cancelled_call_gets_no_answer()
    {
        var called = new ManualResetEventSlim();
        Service(async (request, stop) =>
        {
            if (JsonRead.Str(request["tool"]) == "slow")
            {
                called.Set();
                await Task.Delay(Timeout.Infinite, stop);
            }

            return ToolResult.Ok("next");
        });
        var client = Connect();

        client.Call(1, "slow", []);
        Assert.True(called.Wait(TimeSpan.FromSeconds(20)));
        client.Send(null, "notifications/cancelled", new JsonObject { ["requestId"] = 1 });
        client.Call(2, "idea", []);

        Assert.Equal("2", client.Next()["id"]!.ToJsonString());
        Assert.False(client.Any(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void The_environment_names_the_run()
    {
        var env = new Dictionary<string, string?>
        {
            [SessionRun.RootVariable] = Root,
            [SessionRun.TaskVariable] = "paint",
            [SessionRun.SecretVariable] = "s",
        };
        Assert.Contains("paint", Assert.Throws<AiflowError>(() => RunMcpServer.FromEnvironment(env.GetValueOrDefault)).Message, StringComparison.Ordinal);

        AgentRunFiles.Of(Store, "paint").Create(Run(), "Work.", JsonNode.Parse(Schema));
        Assert.Equal(3, RunMcpServer.FromEnvironment(env.GetValueOrDefault).ToolList().Count);

        foreach (var name in env.Keys.ToList())
        {
            var less = new Dictionary<string, string?>(env) { [name] = null };
            Assert.Contains(name, Assert.Throws<AiflowError>(() => RunMcpServer.FromEnvironment(less.GetValueOrDefault)).Message, StringComparison.Ordinal);
        }
    }

    /// <summary>An agent CLI at the other end of the stdio of the server.</summary>
    private sealed class Client : IDisposable
    {
        private readonly AnonymousPipeServerStream _stdin = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _read;
        private readonly Lines _stdout = new();
        private readonly Thread _server;

        public Client(RunMcpServer server)
        {
            _read = new AnonymousPipeClientStream(PipeDirection.In, _stdin.ClientSafePipeHandle);
            _server = new Thread(() => server.Serve(_read, _stdout)) { IsBackground = true };
            _server.Start();
        }

        public void Call(JsonNode id, string tool, JsonObject arguments) =>
            Send(id, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });

        public void Send(JsonNode? id, string method, JsonObject? args = null)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = args ?? [] };
            if (id is not null)
            {
                message["id"] = id;
            }

            _stdin.Write(Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"));
            _stdin.Flush();
        }

        public JsonObject Next()
        {
            Assert.True(_stdout.Written.TryTake(out var line, TimeSpan.FromSeconds(30)), "no answer");
            return (JsonObject)JsonNode.Parse(line!)!;
        }

        public bool Any(TimeSpan wait) => _stdout.Written.TryTake(out _, wait);

        public void Dispose()
        {
            _stdin.Dispose(); // the CLI closes stdin: the server ends
            Assert.True(_server.Join(TimeSpan.FromSeconds(10)));
            _read.Dispose();
            _stdout.Dispose();
        }
    }

    private sealed class Lines : StringWriter
    {
        public BlockingCollection<string> Written { get; } = [];

        public override void Write(string? value) => Written.Add(value!);
    }
}
