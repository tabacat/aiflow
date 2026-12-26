using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aiflow.Server.Api;
using Aiflow.Server.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Nodes;

public sealed class NodeAdminTests : IDisposable
{
    private readonly NodeTestHost _host = new(configure: b => b.ConfigureTestServices(
        s => s.AddTransient<IStartupFilter, FixedIp>()));

    public void Dispose() => _host.Dispose();

    private static async Task<Reply> PostAsync(HttpClient user, string path, object? body = null)
    {
        var response = await user.PostAsJsonAsync(path, body ?? new { });
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    [Fact]
    public async Task List_shows_fingerprint_online_and_orders_by_status()
    {
        using var outdated = new TestNode("zeta");
        using var approved = new TestNode("alpha");
        using var revoked = new TestNode("beta");
        await _host.ConnectAsync(outdated);
        _host.WithDb(db => db.Nodes.Where(n => n.Id == outdated.NodeId).ExecuteUpdate(s => s.SetProperty(n => n.Status, NodeRegistry.Outdated)));
        await _host.PingAsync(await _host.ApprovedTokenAsync(approved));
        await _host.ConnectAsync(revoked);
        Assert.True(await _host.WithRegistryAsync(r => r.RevokeAsync(revoked.NodeId, "user:test")));
        using var user = await _host.UserAsync();

        var reply = await NodeTestHost.UserGetAsync(user, "/api/nodes");

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        var nodes = reply.Json.GetProperty("nodes").EnumerateArray().ToList();
        Assert.Equal(
            [outdated.NodeId, approved.NodeId, revoked.NodeId],
            nodes.Select(n => n.GetProperty("id").GetString()));
        Assert.Equal(["outdated", "approved", "revoked"], nodes.Select(n => n.GetProperty("status").GetString()));
        Assert.Equal(NodeAdminEndpoints.Fingerprint(approved.NodeId), nodes[1].GetProperty("fingerprint").GetString());
        Assert.Equal(24, nodes[1].GetProperty("fingerprint").GetString()!.Length);
        Assert.True(nodes[1].GetProperty("online").GetBoolean());
        Assert.False(nodes[0].GetProperty("online").GetBoolean());
        Assert.Equal("0.2.196", nodes[1].GetProperty("plugin_version").GetString());

        _host.Time.Advance(TimeSpan.FromMinutes(2));
        var later = await NodeTestHost.UserGetAsync(user, "/api/nodes");
        Assert.False(later.Json.GetProperty("nodes")[1].GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task Code_of_the_user_connects_a_computer_and_the_panel_sees_it()
    {
        using var node = new TestNode("box");
        using var user = await _host.UserAsync("alice");

        var created = await PostAsync(user, "/api/nodes/pairings");

        Assert.Equal(HttpStatusCode.OK, created.Status);
        Assert.Equal(["id", "code", "origin", "expires_at"], created.Json.EnumerateObject().Select(p => p.Name));
        var code = created.Json.GetProperty("code").GetString()!;
        Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){3}[0-9A-HJKMNP-TV-Z]{4}$", code);
        Assert.Equal(NodeTestHost.Origin, created.Json.GetProperty("origin").GetString());
        Assert.Equal("2026-12-07T12:10:00Z", created.Json.GetProperty("expires_at").GetString());
        var path = "/api/nodes/pairings/" + created.Json.GetProperty("id").GetString();
        Assert.Equal("""{"status":"waiting"}""", (await NodeTestHost.UserGetAsync(user, path)).Body);

        Assert.Equal(HttpStatusCode.OK, (await _host.PairAsync(node, code)).Status);

        var used = (await NodeTestHost.UserGetAsync(user, path)).Json;
        Assert.Equal("used", used.GetProperty("status").GetString());
        var dto = used.GetProperty("node");
        Assert.Equal((node.NodeId, "box", "approved", "alice"), (
            dto.GetProperty("id").GetString(), dto.GetProperty("name").GetString(), dto.GetProperty("status").GetString(),
            dto.GetProperty("approved_by").GetString()));
        Assert.Equal("alice", Assert.Single(_host.Audit("node.pairing_created")).Actor);
        var pair = Assert.Single(_host.Audit("node.pair"));
        Assert.Equal(("alice", "203.0.113.7"), (pair.Actor, pair.Ip));
        Assert.Equal(node.NodeId, JsonDocument.Parse(pair.Details!).RootElement.GetProperty("node_id").GetString());
        foreach (var form in new[] { code, code.Replace("-", string.Empty, StringComparison.Ordinal) })
        {
            Assert.All(
                _host.WithDb(db => db.Audit.ToList()),
                a => Assert.DoesNotContain(form, a.Actor + a.Action + a.Details, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Code_expires_and_an_unknown_one_counts_as_expired()
    {
        using var user = await _host.UserAsync();
        var id = (await PostAsync(user, "/api/nodes/pairings")).Json.GetProperty("id").GetString();

        _host.Time.Advance(PairingCodes.Lifetime);

        Assert.Equal("""{"status":"expired"}""", (await NodeTestHost.UserGetAsync(user, "/api/nodes/pairings/" + id)).Body);
        Assert.Equal("""{"status":"expired"}""", (await NodeTestHost.UserGetAsync(user, "/api/nodes/pairings/nope")).Body);
    }

    [Fact]
    public async Task At_most_ten_codes_wait_at_a_time()
    {
        using var user = await _host.UserAsync();
        for (var i = 0; i < PairingCodes.MaxLive; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(user, "/api/nodes/pairings")).Status);
        }

        var refused = await PostAsync(user, "/api/nodes/pairings");

        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_codes"), (refused.Status, refused.Error));
        _host.Time.Advance(PairingCodes.Lifetime);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(user, "/api/nodes/pairings")).Status);
    }

    [Fact]
    public async Task Nobody_approves_a_node_any_more()
    {
        using var node = new TestNode();
        await _host.ConnectAsync(node);
        using var user = await _host.UserAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(user, $"/api/nodes/{node.NodeId}/approve")).Status);
    }

    [Fact]
    public async Task Revoke_ends_the_session_at_once_and_writes_audit()
    {
        using var node = new TestNode();
        var token = await _host.ApprovedTokenAsync(node);
        Assert.Equal(HttpStatusCode.OK, (await _host.PingAsync(token)).Status);
        using var user = await _host.UserAsync("alice");

        var reply = await PostAsync(user, $"/api/nodes/{node.NodeId}/revoke");

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal("revoked", reply.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.PingAsync(token)).Status);
        var entry = Assert.Single(_host.Audit("node.revoke"));
        Assert.Equal("alice", entry.Actor);
        Assert.Equal("203.0.113.7", entry.Ip);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(user, $"/api/nodes/{node.NodeId}/revoke")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(user, "/api/nodes/nope/revoke")).Status);
    }

    [Fact]
    public async Task Rename_trims_validates_and_audits()
    {
        using var node = new TestNode("old");
        await _host.ConnectAsync(node);
        using var user = await _host.UserAsync("alice");

        var ok = await PostAsync(user, $"/api/nodes/{node.NodeId}/rename", new { name = "  new name  " });

        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("new name", ok.Json.GetProperty("name").GetString());
        var entry = Assert.Single(_host.Audit("node.rename"));
        var details = JsonDocument.Parse(entry.Details!).RootElement;
        Assert.Equal("old", details.GetProperty("from").GetString());
        Assert.Equal("new name", details.GetProperty("to").GetString());
        Assert.Equal("203.0.113.7", entry.Ip);

        foreach (var bad in new object[] { new { name = "" }, new { name = "   " }, new { name = new string('x', 65) }, new { name = "a\nb" }, new { name = 5 }, new { } })
        {
            var reply = await PostAsync(user, $"/api/nodes/{node.NodeId}/rename", bad);
            Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
            Assert.Equal("bad_request", reply.Error);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(user, "/api/nodes/nope/rename", new { name = "x" })).Status);
        Assert.Single(_host.Audit("node.rename"));
    }

    [Fact]
    public async Task Post_without_antiforgery_header_is_rejected()
    {
        using var user = await _host.UserAsync(antiforgery: false);

        var reply = await PostAsync(user, "/api/nodes/pairings");

        Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
        Assert.Empty(_host.Audit("node.pairing_created"));
    }

    [Fact]
    public async Task User_without_group_gets_403()
    {
        using var client = _host.HttpsClient();
        (await client.GetAsync("/test/signin?user=eve&groups=other")).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/nodes/pairings", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/nodes/pairings/x")).StatusCode);
    }

    private sealed class FixedIp : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, n) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
                return n(context);
            });
            next(app);
        };
    }
}
