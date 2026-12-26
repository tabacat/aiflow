using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Tests.Nodes;

/// <summary>
/// The code against <c>examples/crypto/vectors.json</c>, which another implementation made (<c>make-vectors.py</c>). The
/// node and the server share this code, so the vectors keep both of them to the written protocol.
/// </summary>
public sealed class CryptoVectorTests
{
    private readonly JsonElement _vectors =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(ProtocolSchemas.ExamplesDir, "crypto", "vectors.json"))).RootElement;

    private static string Text(JsonElement parent, string name) => parent.GetProperty(name).GetString()!;

    private static byte[] Bytes(JsonElement parent, string name) => Base64Url.DecodeFromChars(Text(parent, name));

    private static T Read<T>(JsonElement parent, string name) => parent.GetProperty(name).Deserialize<T>(NodeProtocol.Json)!;

    private static ECDsa Key(string pem)
    {
        Assert.True(NodeKey.TryParsePublicKey(pem, out var key, out _));
        return key;
    }

    [Fact]
    public void Code_gives_the_id_and_the_macs_of_the_pairing()
    {
        var code = _vectors.GetProperty("pairing_code");
        var normalized = PairingCode.Normalize(Text(code, "typed"));
        Assert.Equal(Text(code, "normalized"), normalized);
        var secret = PairingCode.Derive(normalized!);
        Assert.Equal(Text(code, "pairing_id"), secret.Id);
        Assert.Equal(new PairingSecret(secret.Id, Bytes(code, "mac_key")).Mac([1, 2]), secret.Mac([1, 2]));

        var pair = _vectors.GetProperty("pair");
        var request = Read<NodeDtos.PairRequest>(pair, "request");
        using var node = Key(request.PublicKey!);
        Assert.True(NodeKey.Verify(node, request.Signature, NodeHandshake.PairSigned(request)));
        Assert.True(secret.Verify(NodeHandshake.PairRequest(request), request.Mac));
        var answer = Read<NodeDtos.PairResponse>(pair, "response");
        Assert.True(secret.Verify(NodeHandshake.PairAnswer(request, answer.ServerKey, answer.NodeId), answer.Mac));
        Assert.False(secret.Verify(NodeHandshake.PairAnswer(request, request.PublicKey!, answer.NodeId), answer.Mac));
        var refusal = Read<NodeDtos.PairRefusal>(pair, "refusal");
        var status = pair.GetProperty("refusal_status").GetInt32();
        Assert.True(secret.Verify(NodeHandshake.PairRefusal(request, status, refusal.Error, refusal.Message), refusal.Mac));
    }

    [Theory]
    [InlineData("node_ephemeral_private", "response")]
    [InlineData("server_ephemeral_private", "request")]
    public void Both_sides_of_a_session_get_the_same_keys(string own, string other)
    {
        var session = _vectors.GetProperty("session");
        var (origin, serverId) = (Text(session, "origin"), Text(session, "server_id"));
        var request = Read<NodeDtos.SessionRequest>(session, "request");
        var answer = Read<NodeDtos.SessionResponse>(session, "response");
        using var node = Key(Text(session, "node_key"));
        using var server = Key(Text(session, "server_key"));
        Assert.True(NodeKey.Verify(node, request.Signature, NodeHandshake.SessionRequest(origin, serverId, request)));
        var transcript = NodeHandshake.SessionAnswer(origin, serverId, request, answer);
        Assert.True(NodeKey.Verify(server, answer.Signature, transcript));
        var refusal = Read<NodeDtos.SessionRefusal>(session, "refusal");
        Assert.True(NodeKey.Verify(server, refusal.Signature, NodeHandshake.SessionRefusal(
            origin, serverId, request, session.GetProperty("refusal_status").GetInt32(), refusal.Error, refusal.Message)));

        using var ephemeral = ECDiffieHellman.Create();
        ephemeral.ImportPkcs8PrivateKey(Bytes(session, own), out _);
        var secret = NodeHandshake.SharedSecret(ephemeral, Text(session.GetProperty(other), "ephemeral_key"))!;
        AssertOpens(NodeHandshake.DeriveKeys(secret, transcript));
        AssertOpens(new SessionKeys(Bytes(session, "node_to_server_key"), Bytes(session, "server_to_node_key")));
    }

    private void AssertOpens(SessionKeys keys)
    {
        var s = _vectors.GetProperty("sealed");
        var (method, path, session, request) = (Text(s, "method"), Text(s, "path"), Text(s, "session_id"), Text(s, "request_id"));
        var status = s.GetProperty("status").GetInt32();
        var sent = Bytes(s, "request");
        var answer = Bytes(s, "answer");

        Assert.Equal(Text(s, "request_body"), Encoding.UTF8.GetString(keys.OpenRequest(method, path, session, request, sent)!));
        Assert.Equal(Text(s, "answer_body"), Encoding.UTF8.GetString(keys.OpenAnswer(method, path, session, request, status, answer)!));

        Assert.Null(keys.OpenRequest("PUT", path, session, request, sent));
        Assert.Null(keys.OpenRequest(method, path + "x", session, request, sent));
        Assert.Null(keys.OpenRequest(method, path, request, request, sent));
        Assert.Null(keys.OpenRequest(method, path, session, session, sent));
        Assert.Null(keys.OpenAnswer(method, path, session, request, 401, answer));
        Assert.Null(keys.OpenAnswer(method, path, session, session, status, answer));
        // an answer is no request: each direction has its key
        Assert.Null(keys.OpenRequest(method, path, session, request, answer));
        Assert.Null(keys.OpenRequest(method, path, session, request, []));
        foreach (var (own, other, name) in new[] { (false, true, "node_messages"), (true, false, "server_messages") })
        {
            var messages = s.GetProperty(name).EnumerateArray().Select(m => Base64Url.DecodeFromChars(m.GetString()!)).ToList();
            var reader = keys.Socket(session, request, server: other);
            Assert.Equal(["{\"type\":\"a\"}", "{\"type\":\"b\"}"], messages.Select(m => Encoding.UTF8.GetString(reader.Open(m)!)));
            Assert.Null(keys.Socket(session, request, server: other).Open(messages[1])); // not its place
            Assert.Null(keys.Socket(session, request, server: own).Open(messages[0])); // not its direction
            Assert.Null(keys.Socket(session, session, server: other).Open(messages[0])); // not its socket
        }

        sent[SessionKeys.NonceBytes] ^= 1;
        Assert.Null(keys.OpenRequest(method, path, session, request, sent));
    }

    [Fact]
    public void Ephemeral_key_of_another_curve_or_garbage_gives_no_secret()
    {
        using var own = NodeHandshake.NewEphemeral();
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);

        Assert.Null(NodeHandshake.SharedSecret(own, NodeHandshake.PublicOf(p384)));
        Assert.Null(NodeHandshake.SharedSecret(own, new string('A', 122)));
        Assert.Null(NodeHandshake.SharedSecret(own, null));
    }
}
