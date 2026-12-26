using System.Net;
using System.Text.Json;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Tests.Nodes;

/// <summary>The one-time code and <c>POST /node/v2/pair</c>.</summary>
public sealed class PairingTests : IDisposable
{
    private readonly NodeTestHost _host = new();
    private readonly TestNode _node = new("box");

    public void Dispose()
    {
        _node.Dispose();
        _host.Dispose();
    }

    private string? StatusOf(TestNode node) => _host.WithDb(db => db.Nodes.Where(n => n.Id == node.NodeId).Select(n => n.Status).FirstOrDefault());

    private string PanelStatus(string code) => _host.Codes.StatusOf(PairingCode.Derive(code).Id).Status;

    /// <summary>A refusal of a known code: its MAC must be right, as the node checks it.</summary>
    private static void AssertRefused(string code, NodeDtos.PairRequest request, Reply reply, string error)
    {
        Assert.Equal((HttpStatusCode.Forbidden, error), (reply.Status, reply.Error));
        ProtocolSchemas.AssertValid("pair-refusal", reply.Body);
        var refusal = JsonSerializer.Deserialize<NodeDtos.PairRefusal>(reply.Body, NodeProtocol.Json)!;
        Assert.True(PairingCode.Derive(code).Verify(NodeHandshake.PairRefusal(request, 403, refusal.Error, refusal.Message), refusal.Mac));
    }

    private static void AssertUnknown(Reply reply)
    {
        Assert.Equal((HttpStatusCode.Forbidden, "invalid_code"), (reply.Status, reply.Error));
        ProtocolSchemas.AssertValid("error", reply.Body);
    }

    [Theory]
    [InlineData("0123456789ABCDEF", "0123456789ABCDEF")]
    [InlineData(" 0123-4567-89ab-cdef\n", "0123456789ABCDEF")]
    [InlineData("oO1i IlL2 3456 789a", "001111123456789A")]
    [InlineData("0123456789ABCDE", null)]
    [InlineData("0123456789ABCDEF0", null)]
    [InlineData("0123456789ABCDEU", null)]
    [InlineData("0123456789ABCDEЖ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Typed_code_is_normalized(string? typed, string? expected) =>
        Assert.Equal(expected, PairingCode.Normalize(typed));

    [Fact]
    public void New_code_survives_its_format()
    {
        var code = PairingCode.New();

        Assert.Equal(16, code.Length);
        Assert.Equal(19, PairingCode.Format(code).Length);
        Assert.Equal(code, PairingCode.Normalize(PairingCode.Format(code).ToLowerInvariant()));
        Assert.NotEqual(code, PairingCode.New());
    }

    [Fact]
    public async Task Code_connects_one_computer()
    {
        using var other = new TestNode();
        var code = _host.NewCode();
        var request = _node.PairRequest(code);

        Assert.Equal(HttpStatusCode.OK, (await _host.PostAsync("/pair", request)).Status);
        Assert.Equal(NodeRegistry.Approved, StatusOf(_node));

        var second = other.PairRequest(code);
        AssertRefused(code, second, await _host.PostAsync("/pair", second), "code_used");
        Assert.Null(StatusOf(other));
    }

    [Fact]
    public async Task Same_computer_gets_the_same_result_again_until_the_code_expires()
    {
        var code = _host.NewCode();
        Assert.Equal(HttpStatusCode.OK, (await _host.PairAsync(_node, code)).Status);
        _host.Time.Advance(TimeSpan.FromMinutes(9));

        var again = await _host.PairAsync(_node, code);

        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(_host.Server.PublicPem, again.Json.GetProperty("server_key").GetString());
        Assert.Single(_host.Audit("node.pair"));
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        AssertUnknown(await _host.PairAsync(_node, code));
    }

    [Fact]
    public async Task Expired_and_unknown_codes_are_refused()
    {
        var code = _host.NewCode();
        _host.Time.Advance(PairingCodes.Lifetime);

        AssertUnknown(await _host.PairAsync(_node, code));
        AssertUnknown(await _host.PairAsync(_node, PairingCode.New()));
        Assert.Null(StatusOf(_node));
        Assert.Equal(["invalid_code", "invalid_code"], _host.Audit("node.auth_failed")
            .Select(a => JsonDocument.Parse(a.Details!).RootElement.GetProperty("error").GetString()));
    }

    /// <summary>A relay between the node and the server knows the id of the code, not the code.</summary>
    [Fact]
    public async Task Relay_cannot_put_its_own_key_in_and_the_code_is_burnt()
    {
        using var relay = new TestNode("relay");
        var code = _host.NewCode();
        var real = _node.PairRequest(code);
        var forged = real with { PublicKey = relay.Pem };
        forged = forged with { Signature = NodeKey.Sign(relay.Key, NodeHandshake.PairSigned(forged)) };

        AssertRefused(code, forged, await _host.PostAsync("/pair", forged), "invalid_proof");

        Assert.Null(StatusOf(relay));
        Assert.Equal("expired", PanelStatus(code));
        AssertUnknown(await _host.PostAsync("/pair", real));
    }

    [Fact]
    public async Task Wrong_signature_with_a_right_mac_burns_the_code()
    {
        using var other = new TestNode();
        var code = _host.NewCode();
        var secret = PairingCode.Derive(code);
        var request = _node.PairRequest(code) with { PublicKey = other.Pem };
        request = request with { Mac = secret.Mac(NodeHandshake.PairRequest(request)) };

        AssertRefused(code, request, await _host.PostAsync("/pair", request), "invalid_proof");
        AssertUnknown(await _host.PairAsync(_node, code));
    }

    [Fact]
    public async Task Changed_field_of_the_request_is_refused()
    {
        foreach (var change in new Func<NodeDtos.PairRequest, NodeDtos.PairRequest>[]
                 {
                     r => r with { Name = "another" },
                     r => r with { Origin = "https://other.example.com" },
                     r => r with { Nonce = NodeKey.NewSecret() },
                 })
        {
            using var node = new TestNode();
            var code = _host.NewCode();
            var request = change(node.PairRequest(code));
            AssertRefused(code, request, await _host.PostAsync("/pair", request), "invalid_proof");
        }
    }

    [Fact]
    public async Task Wrong_address_is_refused_with_the_right_one_and_the_code_stays()
    {
        var code = _host.NewCode();
        var request = _node.PairRequest(code, "https://old.example.com");

        var reply = await _host.PostAsync("/pair", request);

        AssertRefused(code, request, reply, "wrong_origin");
        Assert.Contains(NodeTestHost.Origin, reply.Json.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal("waiting", PanelStatus(code));
        Assert.Equal(HttpStatusCode.OK, (await _host.PairAsync(_node, code)).Status);
    }

    [Fact]
    public async Task Revoked_key_is_refused_and_the_code_works_for_a_new_key()
    {
        using var fresh = new TestNode();
        await _host.ConnectAsync(_node);
        await _host.WithRegistryAsync(r => r.RevokeAsync(_node.NodeId, "user:test"));
        var code = _host.NewCode();
        var request = _node.PairRequest(code);

        AssertRefused(code, request, await _host.PostAsync("/pair", request), "revoked");

        Assert.Equal(NodeRegistry.Revoked, StatusOf(_node));
        Assert.Equal(HttpStatusCode.OK, (await _host.PairAsync(fresh, code)).Status);
    }

    [Fact]
    public async Task Known_computer_keeps_its_name_on_the_server_and_its_projects()
    {
        var token = await _host.NodeWithProjectsAsync(_node, "proj");
        await _host.WithRegistryAsync(r => r.RenameAsync(_node.NodeId, "renamed", "alice"));

        await _host.ConnectAsync(_node);

        Assert.Equal("renamed", _host.WithDb(db => db.Nodes.Single().Name));
        Assert.Contains("proj", _host.WithDb(db => db.Snapshots.Single().Json), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _host.PingAsync(token)).Status);
    }

    [Fact]
    public async Task Bad_bodies_and_keys_are_refused_without_a_look_at_the_code()
    {
        var code = _host.NewCode();
        var good = _node.PairRequest(code);

        foreach (var bad in new[] { good with { PairingId = "x" }, good with { Name = "a\nb" }, good with { Mac = null }, good with { Nonce = "x" } })
        {
            var reply = await _host.PostAsync("/pair", bad);
            Assert.Equal((HttpStatusCode.BadRequest, "bad_request"), (reply.Status, reply.Error));
        }

        var key = await _host.PostAsync("/pair", good with { PublicKey = "garbage" });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_public_key"), (key.Status, key.Error));
        Assert.Equal("waiting", PanelStatus(code));
    }

    [Fact]
    public async Task Server_without_its_public_address_connects_nobody()
    {
        using var host = new NodeTestHost(publicOrigin: null);
        using var user = await host.UserAsync();

        var pair = await host.PairAsync(_node, PairingCode.New());
        var session = await host.SessionAsync(_node);
        var code = await user.PostAsync("/api/nodes/pairings", null);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "not_configured"), (pair.Status, pair.Error));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "not_configured"), (session.Status, session.Error));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, code.StatusCode);
    }
}
