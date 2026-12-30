using System.Net;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Nodes;

/// <summary><c>POST /node/v2/session</c> and the sealed requests of a session.</summary>
public sealed class NodeSessionTests : IDisposable
{
    private static readonly byte[] Poll = Encoding.UTF8.GetBytes("""{"wait":0}""");

    private readonly NodeTestHost _host = new();
    private readonly TestNode _node = new("box");

    public void Dispose()
    {
        _node.Dispose();
        _host.Dispose();
    }

    private async Task AssertRefusedAsync(NodeDtos.SessionRequest request, HttpStatusCode status, string error)
    {
        var reply = await _host.PostAsync("/session", request);
        Assert.Equal((status, error), (reply.Status, reply.Error));
        ProtocolSchemas.AssertValid("session-refusal", reply.Body);
        var refusal = JsonSerializer.Deserialize<NodeDtos.SessionRefusal>(reply.Body, NodeProtocol.Json)!;
        var signed = NodeHandshake.SessionRefusal(NodeTestHost.Origin, _host.Server.Id, request, (int)status, refusal.Error, refusal.Message);
        Assert.True(NodeKey.TryParsePublicKey(_host.Server.PublicPem, out var key, out _));
        using (key)
        {
            Assert.True(NodeKey.Verify(key, refusal.Signature, signed));
        }
    }

    private NodeDtos.SessionRequest Request(string? serverId = null, string origin = NodeTestHost.Origin)
    {
        using var ephemeral = NodeHandshake.NewEphemeral();
        return _node.SessionRequest(ephemeral, serverId ?? _host.Server.Id, origin);
    }

    [Fact]
    public async Task Unknown_revoked_and_outdated_nodes_get_a_signed_refusal()
    {
        await AssertRefusedAsync(Request(), HttpStatusCode.NotFound, "unknown_node");

        await _host.ConnectAsync(_node);
        await _host.WithRegistryAsync(r => r.RevokeAsync(_node.NodeId, "user:test"));
        await AssertRefusedAsync(Request(), HttpStatusCode.Forbidden, "revoked");

        _host.WithDb(db =>
        {
            db.Nodes.Single().Status = NodeRegistry.Outdated;
            return db.SaveChanges();
        });
        await AssertRefusedAsync(Request(), HttpStatusCode.NotFound, "unknown_node");
    }

    [Fact]
    public async Task Signature_for_another_server_address_or_key_is_refused()
    {
        await _host.ConnectAsync(_node);
        using var other = new TestNode();

        await AssertRefusedAsync(Request(serverId: other.NodeId), HttpStatusCode.Forbidden, "invalid_signature");
        await AssertRefusedAsync(Request(origin: "https://other.example.com"), HttpStatusCode.Forbidden, "invalid_signature");
        await AssertRefusedAsync(
            Request() with { Signature = NodeKey.Sign(other.Key, [1]) }, HttpStatusCode.Forbidden, "invalid_signature");
    }

    [Fact]
    public async Task Session_ends_after_an_hour_and_a_restart_forgets_it()
    {
        var token = await _host.ApprovedTokenAsync(_node);
        _host.Time.Advance(NodeSessions.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await _host.PingAsync(token)).Status);

        _host.Time.Advance(TimeSpan.FromSeconds(1));
        var over = await _host.PingAsync(token);

        Assert.Equal((HttpStatusCode.Unauthorized, "unknown_session"), (over.Status, over.Error));
        ProtocolSchemas.AssertValid("error", over.Body);
        var next = await _host.OpenSessionAsync(_node);
        _host.App.Services.GetRequiredService<NodeSessions>().EndNode(_node.NodeId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.PingAsync(next)).Status);
    }

    [Fact]
    public async Task Request_moved_to_another_place_or_changed_is_refused()
    {
        var token = await _host.ApprovedTokenAsync(_node);

        foreach (var reply in new[]
                 {
                     await _host.NodeSendAsync(HttpMethod.Post, "/commands/a/result", token, Poll, sendPath: "/commands/poll"),
                     await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, sendId: NodeKey.NewSecret()),
                     await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, change: b => [.. b[..^1], (byte)(b[^1] ^ 1)]),
                     await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, change: _ => Poll),
                 })
        {
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_seal"), (reply.Status, reply.Error));
            ProtocolSchemas.AssertValid("error", reply.Body);
        }
    }

    [Fact]
    public async Task Keys_of_another_node_do_not_open_the_session()
    {
        using var other = new TestNode();
        var mine = await _host.ApprovedTokenAsync(_node);
        var theirs = await _host.ApprovedTokenAsync(other);
        var id = NodeKey.NewSecret();
        byte[]? stolen = null;
        await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", theirs, Poll, id, change: b => stolen = b);

        var reply = await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", mine, Poll, id, change: _ => stolen!);

        Assert.Equal("invalid_seal", reply.Error);
    }

    [Fact]
    public async Task Request_id_works_once_and_a_forged_request_does_not_use_it_up()
    {
        var token = await _host.ApprovedTokenAsync(_node);
        var id = NodeKey.NewSecret();

        Assert.Equal("invalid_seal", (await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, id, change: _ => new byte[40])).Error);
        Assert.Equal(HttpStatusCode.OK, (await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, id)).Status);
        var again = await _host.NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Poll, id);

        Assert.Equal((HttpStatusCode.Conflict, "repeated_request"), (again.Status, again.Error));
    }

    [Fact]
    public async Task Revoke_ends_an_open_poll_without_the_commands()
    {
        var token = await _host.ApprovedTokenAsync(_node);
        using var user = await _host.UserAsync();
        var poll = _host.PollAsync(token, "20");
        await Task.Delay(300);

        (await user.PostAsync($"/api/nodes/{_node.NodeId}/revoke", null)).EnsureSuccessStatusCode();

        var reply = await poll.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((HttpStatusCode.Unauthorized, "unknown_session"), (reply.Status, reply.Error));
    }

    [Fact]
    public async Task Requests_without_a_session_do_nothing()
    {
        var reply = await _host.PutStateAsync(NodeKey.NewSecret(), new { seq = 1, projects = Array.Empty<object>() });

        Assert.Equal((HttpStatusCode.Unauthorized, "unknown_session"), (reply.Status, reply.Error));
        Assert.Empty(_host.WithDb(db => db.Snapshots.ToList()));
    }

    [Fact]
    public async Task Sealed_request_and_socket_accept_legacy_X_Aiflow_headers()
    {
        var token = await _host.ApprovedTokenAsync(_node);
        var keys = _host.KeysOf(token);

        var pollPath = NodeProtocol.PathPrefix + "/commands/poll";
        var requestId = NodeKey.NewSecret();
        var sealedBody = keys.SealRequest("POST", pollPath, token, requestId, Poll);
        using var client = _host.App.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, pollPath)
        {
            Content = new ByteArrayContent(sealedBody),
        };
        request.Content.Headers.ContentType = new(SealedRequests.ContentType);
        request.Headers.Add(NodeProtocol.LegacyVersionHeader, NodeProtocol.Version.ToString());
        request.Headers.Add(SealedRequests.LegacySessionHeader, token);
        request.Headers.Add(SealedRequests.LegacyRequestHeader, requestId);

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var opened = keys.OpenAnswer("POST", pollPath, token, requestId, 200, await response.Content.ReadAsByteArrayAsync());
        Assert.NotNull(opened);

        var wsPath = NodeProtocol.PathPrefix + "/live";
        var wsId = NodeKey.NewSecret();
        var seal = System.Buffers.Text.Base64Url.EncodeToString(keys.SealRequest("GET", wsPath, token, wsId, []));
        var wsClient = _host.App.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r =>
        {
            r.Headers[NodeProtocol.LegacyVersionHeader] = NodeProtocol.Version.ToString();
            r.Headers[SealedRequests.LegacySessionHeader] = token;
            r.Headers[SealedRequests.LegacyRequestHeader] = wsId;
            r.Headers[SealedRequests.LegacySealHeader] = seal;
        };
        using var socket = await wsClient.ConnectAsync(new Uri(_host.App.Server.BaseAddress, wsPath), CancellationToken.None);
        Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket.State);
    }
}
