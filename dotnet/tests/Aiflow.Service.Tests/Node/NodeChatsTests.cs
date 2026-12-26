using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Service.Node;
using Aiflow.Testing;
using Aiflow.Tools.Sessions;
using Microsoft.AspNetCore.Http;

namespace Aiflow.Service.Tests.Node;

/// <summary>The chats of this machine through the real hub: the node client, the hub and a page in one process.</summary>
public sealed class NodeChatsTests : NodeClientCase
{
    private const string Sid = "opencode-0000abcd";

    private readonly List<JsonObject> _channel = [];
    private readonly string? _retry = Environment.GetEnvironmentVariable("AIFLOW_NODE_CHAT_RETRY");

    public NodeChatsTests()
    {
        SetEnv("AIFLOW_NODE_CHAT_RETRY", "0.2");
        Seams = Seams with
        {
            Hosted = new HostedSeams
            {
                Alive = _ => true,
                Aiflow = () => ["aiflow"],
                Holder = _ => ("holder", null),
                Channel = (_, command) =>
                {
                    lock (_channel)
                    {
                        _channel.Add(command);
                    }

                    return new JsonObject { ["ok"] = true };
                },
            },
        };
    }

    public override void Dispose()
    {
        Environment.SetEnvironmentVariable("AIFLOW_NODE_CHAT_RETRY", _retry);
        base.Dispose();
    }

    private static void Session(string sid, string? root) => HostedSessions.Write(new JsonObject
    {
        ["sid"] = sid,
        ["tool"] = "opencode",
        ["runner"] = HolderCli.Runner,
        ["format"] = HolderEvents.Format,
        ["root"] = root,
        ["cwd"] = root,
        ["status"] = "idle",
        ["holder"] = new JsonObject { ["pid"] = 4242, ["channel"] = "x", ["token"] = "t" },
    });

    private static void Log(string sid, params (long Seq, string Text, string? Output)[] events) => File.AppendAllText(
        HostedSessions.EventLog(sid),
        string.Concat(events.Select(e => new JsonObject
        {
            ["v"] = 1,
            ["seq"] = e.Seq,
            ["at"] = "2026-12-01T10:00:00Z",
            ["turn"] = 1,
            ["kind"] = e.Output is null ? "text" : "tool",
            ["id"] = "p" + e.Seq,
            ["text"] = e.Text,
            ["output"] = e.Output,
        }.ToJsonString() + "\n")));

    // the node joined, approved and connected
    private async Task<(RealHub Hub, NodeClient Client, string Project)> ConnectedAsync()
    {
        var hub = await RealHub.StartAsync();
        var node = NodeCli.Enroll(hub.Origin, "box", false, Clock).NodeId;
        Assert.Equal(HttpStatusCode.OK, (await hub.PostAsync($"/api/nodes/{node}/approve")).Status);
        var client = Client();
        await LiveAsync(hub, true);
        return (hub, client, $"{node}/{Key}");
    }

    private static async Task<JsonObject> LiveAsync(RealHub hub, bool live) =>
        await StateAsync(hub, p => (bool)p["node"]!["live"]! == live);

    private static async Task<JsonObject> StateAsync(RealHub hub, Func<JsonObject, bool> done)
    {
        for (var i = 0; i < 200; i++)
        {
            if ((await hub.GetAsync("/api/state")).Body?["projects"] is JsonArray { Count: > 0 } projects && done((JsonObject)projects[0]!))
            {
                return (JsonObject)projects[0]!;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("the hub did not reach the state");
    }

    [Fact]
    public async Task A_history_comes_in_parts_cleaned_and_cut_and_the_new_events_follow_it()
    {
        Session(Sid, Root);
        var wide = new string('ж', 400_000); // 800 KB: one part each
        Log(Sid, (1, wide, null), (2, wide, null), (3, $"see {Root}", $"{Path.Combine(Root, "a.cs")}\n" + new string('x', ChatParts.MaxOutput)));
        var (hub, _, project) = await ConnectedAsync();
        await using var _ = hub;

        var (status, body) = await hub.HistoryAsync(project, Sid);

        Assert.Equal(HttpStatusCode.OK, status);
        var events = body!["events"]!.AsArray();
        Assert.Equal([1, 2, 3], events.Select(e => (int)e!["seq"]!));
        Assert.Equal(wide, JsonRead.Str(events[1]!["text"]));
        Assert.Equal("see <project>", JsonRead.Str(events[2]!["text"]));
        var output = JsonRead.Str(events[2]!["output"]);
        Assert.StartsWith("<project>", output, StringComparison.Ordinal);
        Assert.EndsWith("(обрезано: целиком — в локальной панели)", output, StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(output), ChatParts.MaxOutput, ChatParts.MaxOutput + 200);
        Assert.Equal("idle", JsonRead.Str(body["status"]!["status"]));

        await using var page = await hub.PageAsync();
        page.Follow(1, project, Sid, after: 3);
        Assert.Equal("idle", JsonRead.Str(page.Next("session")["status"]!["status"]));
        Log(Sid, (4, $"in {Root}", null));
        Assert.Equal("in <project>", JsonRead.Str(page.Next("events")["events"]![0]!["text"]));
        HostedSessions.Update(Sid, r => r["status"] = "running");
        Assert.Equal("running", JsonRead.Str(page.Next("session")["status"]!["status"]));
    }

    [Fact]
    public async Task An_open_chat_goes_on_without_loss_or_repeats_after_a_restart_of_the_node_and_of_the_hub()
    {
        Session(Sid, Root);
        Log(Sid, (1, "a", null));
        var (hub, client, project) = await ConnectedAsync();
        await using var _ = hub;
        await using (var page = await hub.PageAsync())
        {
            page.Follow(1, project, Sid, after: 0);
            Assert.Equal("1", page.SeqsTo(1));

            client.Close(TimeSpan.FromSeconds(5));
            page.Next("offline");
            Log(Sid, (2, "b", null), (3, "c", null));
            Client();
            Assert.Equal("2, 3", page.SeqsTo(3));

            await hub.DownAsync();
            await page.Ended;
        }

        Log(Sid, (4, "d", null));
        await hub.UpAsync();
        await using var again = await hub.PageAsync();
        again.Follow(1, project, Sid, after: 3);
        Assert.Equal("4", again.SeqsTo(4));
    }

    [Fact]
    public async Task Switched_off_the_node_ends_the_open_chats_and_sends_a_snapshot_at_once()
    {
        SetEnv("AIFLOW_NODE_CHAT_RETRY", "60");
        Session(Sid, Root);
        Log(Sid, (1, "a", null));
        var (hub, client, project) = await ConnectedAsync();
        await using var _ = hub;
        Assert.True((bool)(await StateAsync(hub, _ => true))["chats"]!);
        await using var page = await hub.PageAsync();
        page.Follow(1, project, Sid, after: 0);
        page.Next("events");

        Assert.Null(GlobalSettings.Set(GlobalSettings.RemoteChatsKey, false));
        client.ChatsChanged();

        Assert.Equal("off", JsonRead.Str(page.Next("closed")["reason"]));
        await StateAsync(hub, p => p["chats"] is null);
        Assert.Equal("chats_off", JsonRead.Str((await hub.HistoryAsync(project, Sid)).Body!["error"]));
        Assert.Equal("off", JsonRead.Str(NodeCli.Status()["chats"]!["state"]));

        // on again: no wait for the pause of a lost socket
        Assert.Null(GlobalSettings.Set(GlobalSettings.RemoteChatsKey, true));
        client.ChatsChanged();
        await StateAsync(hub, p => p["chats"] is not null && (bool)p["node"]!["live"]!);
        Assert.Equal(HttpStatusCode.OK, (await hub.HistoryAsync(project, Sid)).Status);
        Assert.Equal("live", JsonRead.Str(NodeCli.Status()["chats"]!["state"]));
    }

    [Fact]
    public async Task A_revoked_node_loses_its_chats_and_does_not_come_back()
    {
        Session(Sid, Root);
        Log(Sid, (1, "a", null));
        var (hub, _, project) = await ConnectedAsync();
        await using var _ = hub;
        await using var page = await hub.PageAsync();
        page.Follow(1, project, Sid, after: 0);
        page.Next("events");

        Assert.Equal(HttpStatusCode.OK, (await hub.PostAsync($"/api/nodes/{project.Split('/')[0]}/revoke")).Status);

        Assert.Equal("revoked", JsonRead.Str(page.Next("closed")["reason"]));
        Assert.True(NodeServerStub.WaitFor(() => JsonRead.AsString(NodeCli.Status()["status"]) == "revoked", Timeout));
    }

    [Fact]
    public async Task A_session_outside_the_project_is_never_given()
    {
        var closed = Path.Combine(Project.Tmp, "private");
        Directory.CreateDirectory(Path.Combine(closed, ".aiflow"));
        AiflowJson.Write(Path.Combine(closed, ".aiflow", "config.json"), new JsonObject { ["remote"] = false });
        Roots.Add(closed);
        var foreign = new (string Sid, string? Root)[]
        {
            ("opencode-00000001", closed), ("opencode-00000002", Home), ("opencode-00000003", Path.Combine(Root, "packages", "lib")), ("opencode-00000004", null),
        };
        foreach (var (sid, root) in foreign)
        {
            Session(sid, root);
            Log(sid, (1, "secret", null));
        }

        Session(Sid, Root);
        Log(Sid, (1, "a", null));
        var (hub, _, project) = await ConnectedAsync();
        await using var _ = hub;
        await using var page = await hub.PageAsync();
        var closedProject = $"{project.Split('/')[0]}/{PanelLinks.ProjectKey(closed)}";
        foreach (var (sid, _) in foreign)
        {
            foreach (var key in new[] { project, closedProject })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await hub.HistoryAsync(key, sid)).Status);
                page.Follow(1, key, sid, after: 0);
                page.Next("gone");
            }
        }

        // the user closes the project to the server while its chat is open
        page.Follow(2, project, Sid, after: 0);
        page.Next("events");
        Store.SetConfig("remote", false);
        Log(Sid, (2, "secret", null));
        page.Next("gone");
        Assert.NotEqual(HttpStatusCode.OK, (await hub.HistoryAsync(project, Sid)).Status);
    }

    [Fact]
    public async Task A_message_from_the_hub_reaches_the_agent_once()
    {
        Session(Sid, Root);
        Log(Sid, (1, "a", null));
        var (hub, _, project) = await ConnectedAsync();
        await using var _ = hub;

        var (status, body) = await hub.PostAsync("/api/action", new JsonObject
        {
            ["project"] = project, ["action"] = "session_send", ["value"] = new JsonObject { ["sid"] = Sid, ["text"] = "go on" },
        });

        Assert.Equal((HttpStatusCode.OK, Sid), (status, JsonRead.Str(body!["sid"])));
        var sent = Assert.Single(_channel);
        Assert.Equal(("send", "go on"), (JsonRead.Str(sent["cmd"]), JsonRead.Str(sent["text"])));
    }

    [Fact]
    public async Task A_redelivered_message_is_not_sent_twice()
    {
        Session(Sid, Root);
        await using var stub = await NodeServerStub.StartAsync();
        stub.EnrollStatus = "approved";
        Join(stub);
        Client();
        var command = new JsonObject
        {
            ["id"] = "c1", ["project"] = Key, ["action"] = "session_send", ["issued_by"] = "alice",
            ["value"] = new JsonObject { ["sid"] = Sid, ["text"] = "go on" },
        };

        stub.Commands.Enqueue((JsonObject)command.DeepClone());
        Wait(() => stub.Results.FirstOrDefault());
        stub.Commands.Enqueue(command);
        Wait(() => stub.Results.Count == 2 ? stub.Results : null);

        Assert.All(stub.Results, r => Assert.True((bool)r!["ok"]!, r.ToJsonString()));
        Assert.Single(_channel);
    }

    /// <summary>A server that answers the chat address with one status.</summary>
    private sealed class ChatStub(int status) : NodeServerStub
    {
        protected override (int Status, JsonNode? Body) Answer(string method, string path, JsonObject body, HttpRequest request) =>
            path == "/node/v1/live" ? (status, new JsonObject { ["error"] = "x" }) : base.Answer(method, path, body, request);
    }

    [Theory]
    [InlineData(400, "proxy")] // a proxy dropped the upgrade
    [InlineData(404, "old_server")]
    [InlineData(502, "error")]
    public async Task The_state_of_the_channel_says_why_there_is_none(int answer, string state)
    {
        SetEnv("AIFLOW_NODE_CHAT_RETRY", "60");
        await using var stub = await NodeServerStub.StartAsync(stub: new ChatStub(answer));
        stub.EnrollStatus = "approved";
        Join(stub);
        Client();

        Assert.True(NodeServerStub.WaitFor(() => JsonRead.AsString(NodeCli.Status()["chats"]!["state"]) == state, Timeout),
            NodeCli.Status()["chats"]!.ToJsonString());
        Wait(() => stub.States.FirstOrDefault()); // the board works without the channel
        Assert.Single(stub.RequestsTo("/node/v1/live"));
    }

    [Fact]
    public void An_output_is_cut_between_characters_and_a_huge_event_shrinks()
    {
        var parts = new ChatParts([Root]);
        JsonObject One(JsonObject e) => (JsonObject)Assert.Single(parts.Split([e])).Events[0]!;

        var cut = JsonRead.Str(One(new JsonObject { ["seq"] = 1, ["output"] = "x" + new string('ж', ChatParts.MaxOutput) })["output"]);
        Assert.DoesNotContain('\uFFFD', cut);

        var huge = One(new JsonObject { ["seq"] = 2, ["input"] = new JsonObject { ["content"] = new string('y', 6 * 1024 * 1024) } });
        Assert.Equal(2, (int)huge["seq"]!);
        Assert.InRange(JsonRead.Str(huge["input"]!["content"]).Length, 1, ChatParts.MaxOutput + 200);

        var (none, last) = Assert.Single(parts.Split([]));
        Assert.Empty(none);
        Assert.True(last);
    }
}
