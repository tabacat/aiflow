using System.Net;
using System.Text.Json;
using Aiflow.Server.Tests.Nodes;

namespace Aiflow.Server.Tests.State;

/// <summary>The limits and the project groups of the computers: in the state of the hub and in its commands.</summary>
public sealed class ComputerStateTests : IDisposable
{
    private const string One = "aaaaaaaaa1";
    private const string Two = "aaaaaaaaa2";

    private readonly NodeTestHost _host = new(timings: t => t.ActionWait = TimeSpan.FromSeconds(3));
    private readonly TestNode _a = new("a-box");
    private readonly TestNode _b = new("b-box");

    public void Dispose()
    {
        _a.Dispose();
        _b.Dispose();
        _host.Dispose();
    }

    private static object Groups(string name) => new[] { new { id = "g00000001", name, keys = new[] { One, Two }, collapsed = false } };

    private async Task<string> ComputerAsync(TestNode node, string account = "x", string[]? projects = null)
    {
        var token = await _host.ApprovedTokenAsync(node);
        var reply = await _host.PutStateAsync(token, new
        {
            seq = 1,
            projects = (projects ?? [One, Two]).Select(k => new { key = k }),
            project_groups = Groups(node.Name),
            limits = new { providers = new[] { new { id = "claude", account } }, holds = Array.Empty<object>() },
        });
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        return token;
    }

    private static async Task<JsonElement> StateAsync(HttpClient user) => (await NodeTestHost.UserGetAsync(user, "/api/state")).Json;

    private static string[] Strings(JsonElement list) => [.. list.EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public async Task Each_computer_gives_its_limits_and_its_groups_with_its_own_names()
    {
        await ComputerAsync(_a, "same");
        await ComputerAsync(_b, "same", projects: []);
        var user = await _host.UserAsync();

        var state = await StateAsync(user);

        var limits = state.GetProperty("node_limits").EnumerateArray().ToList();
        Assert.Equal(["a-box", "b-box"], limits.Select(l => l.GetProperty("node").GetProperty("name").GetString()));
        Assert.Equal(_a.NodeId, limits[0].GetProperty("node").GetProperty("id").GetString());
        Assert.True(limits[0].GetProperty("node").GetProperty("online").GetBoolean());
        Assert.Equal($"{_a.NodeId}/{One}", limits[0].GetProperty("project").GetString());
        Assert.Equal(JsonValueKind.Null, limits[1].GetProperty("project").ValueKind);
        Assert.Equal("2026-12-07T12:00:00Z", limits[0].GetProperty("received_at").GetString());
        Assert.Equal("same", limits[0].GetProperty("limits").GetProperty("providers")[0].GetProperty("account").GetString());

        var groups = state.GetProperty("project_groups").EnumerateArray().ToList();
        Assert.Equal([$"{_a.NodeId}/g00000001", $"{_b.NodeId}/g00000001"], groups.Select(g => g.GetProperty("id").GetString()));
        Assert.Equal([$"{_a.NodeId}/{One}", $"{_a.NodeId}/{Two}"], Strings(groups[0].GetProperty("keys")));
        Assert.True(state.GetProperty("projects")[0].GetProperty("node").GetProperty("groups").GetBoolean());
    }

    [Fact]
    public async Task Older_computer_has_neither_and_a_revoked_one_takes_its_own_away()
    {
        await ComputerAsync(_a);
        await _host.NodeWithProjectsAsync(_b, One);
        var user = await _host.UserAsync();
        Assert.True(await _host.WithRegistryAsync(r => r.RevokeAsync(_a.NodeId, "user:test")));

        var state = await StateAsync(user);

        Assert.Empty(state.GetProperty("node_limits").EnumerateArray());
        Assert.Empty(state.GetProperty("project_groups").EnumerateArray());
        Assert.False(Assert.Single(state.GetProperty("projects").EnumerateArray()).GetProperty("node").TryGetProperty("groups", out _));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("target")]
    [InlineData("id")]
    public async Task Name_of_another_computer_is_refused_and_audited(string field)
    {
        await ComputerAsync(_a);
        await ComputerAsync(_b);
        var user = await _host.UserAsync();
        foreach (var foreign in new object[] { $"{_b.NodeId}/{One}", One, 5 })
        {
            var reply = await NodeTestHost.ActionAsync(user, new Dictionary<string, object>
            {
                ["action"] = "project_groups",
                ["project"] = $"{_a.NodeId}/{One}",
                ["op"] = "join",
                [field] = foreign,
            });

            Assert.Equal((HttpStatusCode.BadRequest, "bad_request"), (reply.Status, reply.Error));
        }

        Assert.Equal(3, _host.Audit("command.rejected").Count);
        Assert.Equal(0, _host.WithDb(db => db.Commands.Count()));
    }

    [Fact]
    public async Task Commands_arrive_with_local_names_and_no_task_and_both_answers_have_the_prefix()
    {
        var token = await ComputerAsync(_a);
        var user = await _host.UserAsync();
        var project = $"{_a.NodeId}/{Two}";

        var poll = _host.PollAsync(token, "10");
        var action = NodeTestHost.ActionAsync(user, new { action = "project_groups", project, op = "rename", id = $"{_a.NodeId}/g00000001", value = "Shop" });
        var polled = await poll;
        ProtocolSchemas.AssertValid("commands.response", polled.Body);
        var command = polled.Json.GetProperty("commands")[0];
        Assert.Equal((Two, JsonValueKind.Null), (command.GetProperty("project").GetString(), command.GetProperty("task").ValueKind));
        Assert.True(JsonElement.DeepEquals(
            JsonDocument.Parse("""{"op":"rename","value":"Shop","id":"g00000001"}""").RootElement, command.GetProperty("value")));
        var id = command.GetProperty("id").GetString()!;
        await _host.PostResultAsync(token, id, new { ok = true, data = new { ok = true, project_groups = Groups("Shop") } });

        var stored = await NodeTestHost.UserGetAsync(user, "/api/commands/" + id);
        foreach (var data in new[] { (await action).Json, stored.Json.GetProperty("result").GetProperty("data") })
        {
            var group = Assert.Single(data.GetProperty("project_groups").EnumerateArray());
            Assert.Equal(($"{_a.NodeId}/g00000001", "Shop"), (group.GetProperty("id").GetString(), group.GetProperty("name").GetString()));
            Assert.Equal([$"{_a.NodeId}/{One}", $"{_a.NodeId}/{Two}"], Strings(group.GetProperty("keys")));
        }

        poll = _host.PollAsync(token, "10");
        action = NodeTestHost.ActionAsync(user, new { action = "allow_limit", project, provider = "claude", windows = new[] { "week" } });
        command = (await poll).Json.GetProperty("commands")[0];
        Assert.True(JsonElement.DeepEquals(
            JsonDocument.Parse("""{"provider":"claude","windows":["week"]}""").RootElement, command.GetProperty("value")));
        await _host.PostResultAsync(token, command.GetProperty("id").GetString()!, new { ok = true, data = new { ok = true, limits = new { holds = Array.Empty<object>() } } });
        Assert.Empty((await action).Json.GetProperty("limits").GetProperty("holds").EnumerateArray());
        Assert.Equal(2, _host.Audit("command.issue").Count);
    }
}
