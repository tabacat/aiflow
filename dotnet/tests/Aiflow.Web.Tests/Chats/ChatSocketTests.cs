using System.Net;
using System.Text.Json;
using Aiflow.Core;
using Aiflow.Server.Tests.Nodes;

namespace Aiflow.Server.Tests.Chats;

/// <summary>The sockets of the pages and of the nodes: who may open them, and what goes from one to the other.</summary>
public sealed class ChatSocketTests : ChatCase
{
    [Fact]
    public async Task Events_go_from_the_node_to_the_page_that_asked()
    {
        using var node = await NodeAsync();
        using var page = await PageAsync();
        using var other = await PageAsync();

        await FollowAsync(page, sub: 7, after: 3);
        var asked = await node.NextAsync("chat");
        Assert.Equal((Key, Sid, 3L), (JsonRead.Str(asked["project"]), JsonRead.Str(asked["sid"]), JsonRead.Int(asked["after"])));
        ProtocolSchemas.AssertValid("live.server", asked.ToJsonString());
        await FollowAsync(other, sub: 7);
        var second = await node.NextAsync("chat");

        await node.SendAsync(Events(asked["sub"]?.DeepClone(), 4, 5));
        await node.SendAsync(new { type = "session", sub = second["sub"], status = new { status = "running" } });

        var events = await page.NextAsync("events");
        Assert.Equal(7, JsonRead.Int(events["sub"])); // the number of the page, not the one between the hub and the node
        Assert.Equal("4, 5", Seqs(events));
        Assert.Equal("running", JsonRead.Str((await other.NextAsync("session"))["status"]!["status"]));

        await page.SendAsync(new { type = "chat_end", sub = 7 });
        Assert.Equal(JsonRead.Int(asked["sub"]), JsonRead.Int((await node.NextAsync("chat_end"))["sub"]));
    }

    [Fact]
    public async Task A_closed_page_ends_its_chats_on_the_node()
    {
        using var node = await NodeAsync();
        using var page = await PageAsync();
        await FollowAsync(page);
        var sub = JsonRead.Int((await node.NextAsync("chat"))["sub"]);

        await page.CloseAsync();

        Assert.Equal(sub, JsonRead.Int((await node.NextAsync("chat_end"))["sub"]));
    }

    [Fact]
    public async Task An_open_chat_goes_on_after_the_last_event_when_the_node_comes_back()
    {
        using var page = await PageAsync();
        await FollowAsync(page, after: 2);
        await page.NextAsync("offline"); // the node has no socket yet
        Assert.False((await NodeOfStateAsync()).GetProperty("live").GetBoolean());

        using (var first = await NodeAsync())
        {
            var asked = await first.NextAsync("chat");
            Assert.Equal(2, JsonRead.Int(asked["after"]));
            Assert.True((await NodeOfStateAsync()).GetProperty("live").GetBoolean());
            await first.SendAsync(Events(asked["sub"]?.DeepClone(), 3, 4));
            Assert.Equal("3, 4", Seqs(await page.NextAsync("events")));
            await first.CloseAsync();
            await page.NextAsync("offline");
        }

        using var again = await NodeAsync();
        var resumed = await again.NextAsync("chat");
        Assert.Equal(4, JsonRead.Int(resumed["after"]));
        await again.SendAsync(Events(resumed["sub"]?.DeepClone(), 5));
        Assert.Equal("5", Seqs(await page.NextAsync("events")));
    }

    [Fact]
    public async Task A_new_socket_of_a_node_replaces_the_old_one()
    {
        using var page = await PageAsync();
        using var old = await NodeAsync();
        await FollowAsync(page);
        await old.NextAsync("chat");

        using var fresh = await NodeAsync();
        var asked = await fresh.NextAsync("chat");
        Assert.Null(await old.NextAsync());

        await fresh.SendAsync(Events(asked["sub"]?.DeepClone(), 1));
        Assert.Equal("1", Seqs(await page.NextAsync("events"))); // no `offline` between them
    }

    [Fact]
    public async Task Revoking_a_node_closes_its_socket_and_its_chats()
    {
        using var node = await NodeAsync();
        using var page = await PageAsync();
        await FollowAsync(page);
        await node.NextAsync("chat");

        Assert.Equal(HttpStatusCode.OK, (await User.PostAsync($"/api/nodes/{Node.NodeId}/revoke", null)).StatusCode);

        Assert.Null(await node.NextAsync());
        Assert.Equal("revoked", JsonRead.Str((await page.NextAsync("closed"))["reason"]));
        await FollowAsync(page, sub: 2);
        await page.NextAsync("gone");
        await Assert.ThrowsAnyAsync<Exception>(() => NodeAsync());
    }

    [Fact]
    public async Task The_socket_of_a_node_opens_only_with_the_seal_of_its_session_and_once()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => NodeAsync(path: "/node/v2/state")); // sealed for another request
        var id = Server.Nodes.NodeKey.NewSecret();
        using var node = await NodeAsync(id);
        await Assert.ThrowsAnyAsync<Exception>(() => NodeAsync(id)); // somebody repeats it: the first one stays

        using var page = await PageAsync();
        await FollowAsync(page);
        await node.NextAsync("chat");
    }

    [Fact]
    public async Task A_message_that_is_not_the_next_sealed_one_ends_the_socket()
    {
        using var page = await PageAsync();
        await FollowAsync(page);
        await page.NextAsync("offline");
        var id = Server.Nodes.NodeKey.NewSecret();
        using var node = await NodeAsync(id);
        var sub = JsonRead.Int((await node.NextAsync("chat"))["sub"]);
        var first = Host.KeysOf(Token).Socket(Token, id, server: false).Seal(JsonSerializer.SerializeToUtf8Bytes(Events(sub, 1)));

        await node.SendRawAsync(first);
        Assert.Equal("1", Seqs(await page.NextAsync("events")));
        await node.SendRawAsync(first);

        Assert.Null(await node.NextAsync());
        await page.NextAsync("offline");
    }

    [Fact]
    public async Task Chats_switched_off_on_the_node_end_the_open_ones_and_refuse_new_ones()
    {
        using var node = await NodeAsync();
        using var page = await PageAsync();
        await FollowAsync(page);
        await node.NextAsync("chat");
        var history = HistoryAsync();
        await node.NextAsync("history");

        await node.SendAsync(new { type = "off" });

        Assert.Equal("off", JsonRead.Str((await page.NextAsync("closed"))["reason"]));
        Assert.Equal("chats_off", (await history).Error);

        await StateAsync(2, chats: false);
        await FollowAsync(page);
        Assert.Equal("off", JsonRead.Str((await page.NextAsync("closed"))["reason"]));
        var reply = await HistoryAsync();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "chats_off"), (reply.Status, reply.Error));
    }

    [Fact]
    public async Task A_session_that_the_node_does_not_give_and_an_unknown_project_are_gone()
    {
        using var node = await NodeAsync();
        using var page = await PageAsync();

        await FollowAsync(page, sub: 1);
        await node.SendAsync(new { type = "gone", sub = (await node.NextAsync("chat"))["sub"] });
        Assert.Equal(1, JsonRead.Int((await page.NextAsync("gone"))["sub"]));

        foreach (var project in new[] { Node.NodeId + "/other", "nobody/" + Key, "~home", "" })
        {
            await page.SendAsync(new { type = "chat", sub = 2, project, sid = Sid, after = 0 });
            Assert.Equal(2, JsonRead.Int((await page.NextAsync("gone"))["sub"]));
        }
    }

    [Fact]
    public async Task A_page_follows_a_limited_number_of_chats()
    {
        Limits.MaxChats = 2;
        using var node = await NodeAsync();
        using var page = await PageAsync();
        for (var sub = 1; sub <= 3; sub++)
        {
            await FollowAsync(page, sub);
        }

        var refused = await page.NextAsync("closed");
        Assert.Equal((3L, "limit"), (JsonRead.Int(refused["sub"]), JsonRead.Str(refused["reason"])));

        // the same number again replaces its chat and is not one more
        await FollowAsync(page, sub: 2);
        var types = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            types.Add(JsonRead.Str((await node.NextAsync())!["type"]));
        }

        Assert.Equal(["chat", "chat", "chat_end", "chat"], types);
    }

    [Fact]
    public async Task A_page_that_does_not_read_loses_its_socket()
    {
        Limits.MaxQueued = 100;
        using var node = await NodeAsync();
        using var page = await PageAsync();
        await FollowAsync(page);
        var sub = (await node.NextAsync("chat"))["sub"];

        await node.SendAsync(Events(sub?.DeepClone(), 1, 2, 3, 4));

        Assert.Null(await page.NextAsync());
        Assert.Equal(JsonRead.Int(sub), JsonRead.Int((await node.NextAsync("chat_end"))["sub"]));
    }

    [Fact]
    public async Task The_page_socket_takes_only_a_signed_in_page_of_this_server()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => PageAsync(cookie: "x=y"));
        await Assert.ThrowsAnyAsync<Exception>(() => PageAsync(origin: "https://evil.example.com"));
        await Assert.ThrowsAnyAsync<Exception>(() => PageAsync(origin: null));
        // behind a proxy that passes the host without the port: the public address
        using var page = await PageAsync(origin: NodeTestHost.Origin);

        await FollowAsync(page);
        await page.NextAsync("offline");
    }

    [Fact]
    public async Task Signing_out_closes_the_sockets_of_this_sign_in_only()
    {
        using var page = await PageAsync();
        var cookies = new CookiesByName();
        using var bob = await Host.UserAsync("bob", cookies: cookies);
        using var other = await PageAsync(cookies.Header);

        (await User.PostAsync("/api/logout", null)).EnsureSuccessStatusCode();

        Assert.Null(await page.NextAsync());
        await FollowAsync(other);
        await other.NextAsync("offline");
    }

    [Fact]
    public async Task The_end_of_the_sign_in_closes_the_socket()
    {
        Host.Time.Advance(TimeSpan.FromDays(30) - TimeSpan.FromSeconds(2));
        using var page = await PageAsync();

        Assert.Null(await page.NextAsync());
    }

    [Fact]
    public async Task Without_an_upgrade_both_addresses_say_what_is_missing()
    {
        var node = await Host.NodeSendAsync(HttpMethod.Get, "/live", Token, []);
        Assert.Equal((HttpStatusCode.BadRequest, "upgrade_required"), (node.Status, node.Error));
        ProtocolSchemas.AssertValid("error", node.Body);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/live");
        request.Headers.Add("Origin", "https://localhost");
        using var page = await User.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
        Assert.Equal("upgrade_required", JsonDocument.Parse(await page.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }
}
