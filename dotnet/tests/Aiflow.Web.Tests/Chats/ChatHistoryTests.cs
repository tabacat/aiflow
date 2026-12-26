using System.Net;
using System.Text.Json;
using Aiflow.Core;
using Aiflow.Server.Tests.Nodes;

namespace Aiflow.Server.Tests.Chats;

/// <summary><c>GET /api/session/{sid}/history</c> of the hub: the parts of the node in one answer, and each refusal.</summary>
public sealed class ChatHistoryTests : ChatCase
{
    [Fact]
    public async Task The_parts_of_the_node_are_one_answer_and_the_opening_is_audited()
    {
        using var node = await NodeAsync();
        var answer = HistoryAsync();
        var asked = await node.NextAsync("history");
        Assert.Equal((Key, Sid), (JsonRead.Str(asked["project"]), JsonRead.Str(asked["sid"])));
        ProtocolSchemas.AssertValid("live.server", asked.ToJsonString());
        var id = JsonRead.Int(asked["id"]);

        await node.SendAsync(new { type = "history", id, status = new { status = "idle" }, events = new[] { new { seq = 1 }, new { seq = 2 } }, last = false });
        await node.SendAsync(new { type = "history", id, events = new[] { new { seq = 3 } }, last = true });

        var reply = await answer;
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal(Sid, reply.Json.GetProperty("sid").GetString());
        Assert.Equal("idle", reply.Json.GetProperty("status").GetProperty("status").GetString());
        Assert.Equal([1, 2, 3], reply.Json.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("seq").GetInt32()));
        var entry = Assert.Single(Host.Audit("chat.open"));
        var details = JsonDocument.Parse(entry.Details!).RootElement;
        Assert.Equal(("alice", Project, Sid), (entry.Actor, details.GetProperty("project").GetString(), details.GetProperty("sid").GetString()));
    }

    [Fact]
    public async Task Unknown_projects_and_sessions_are_404()
    {
        using var node = await NodeAsync();
        foreach (var project in new[] { Node.NodeId + "/other", "nobody/" + Key, "~home", "" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await HistoryAsync(project)).Status);
        }

        var answer = HistoryAsync();
        await node.SendAsync(new { type = "gone", id = JsonRead.Int((await node.NextAsync("history"))["id"]) });
        Assert.Equal(HttpStatusCode.NotFound, (await answer).Status);
        Assert.Empty(Host.Audit("chat.open")); // nothing was opened
    }

    [Fact]
    public async Task A_node_without_a_socket_or_one_that_loses_it_is_503()
    {
        var offline = await HistoryAsync();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "node_offline"), (offline.Status, offline.Error));

        using var node = await NodeAsync();
        var answer = HistoryAsync();
        await node.NextAsync("history");
        await node.CloseAsync();
        Assert.Equal("node_offline", (await answer).Error);
    }

    [Fact]
    public async Task A_node_that_does_not_answer_is_504()
    {
        Limits.HistoryWait = TimeSpan.FromMilliseconds(200);
        using var node = await NodeAsync();

        Assert.Equal(HttpStatusCode.GatewayTimeout, (await HistoryAsync()).Status);
    }

    [Fact]
    public async Task The_history_needs_a_sign_in()
    {
        using var anonymous = Host.HttpsClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await HistoryAsync(user: anonymous)).Status);
    }
}
