using System.Security.Cryptography;
using System.Text;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Tests.Nodes;

public sealed class NodeKeyTests
{
    [Fact]
    public void Signature_verifies_only_for_its_key_and_message()
    {
        using var node = new TestNode();
        using var other = new TestNode();
        var message = Encoding.UTF8.GetBytes("message");
        var signature = NodeKey.Sign(node.Key, message);

        Assert.True(NodeKey.Verify(node.Key, signature, message));
        Assert.False(NodeKey.Verify(node.Key, signature, Encoding.UTF8.GetBytes("another")));
        Assert.False(NodeKey.Verify(other.Key, signature, message));
        Assert.False(NodeKey.Verify(node.Key, "not base64url!", message));
        Assert.False(NodeKey.Verify(node.Key, null, message));
    }

    [Fact]
    public void Node_id_is_43_base64url_chars_of_sha256_over_spki()
    {
        using var node = new TestNode();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", node.NodeId);
        Assert.True(NodeKey.TryParsePublicKey(node.Pem, out var key, out var nodeId));
        key.Dispose();
        Assert.Equal(node.NodeId, nodeId);
    }

    public static TheoryData<string> BadKeys()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        var p256Public = p256.ExportSubjectPublicKeyInfoPem();
        return
        [
            p384.ExportSubjectPublicKeyInfoPem(),
            p256.ExportPkcs8PrivateKeyPem(),
            p256.ExportECPrivateKeyPem(),
            rsa.ExportSubjectPublicKeyInfoPem(),
            p256Public.Replace("PUBLIC KEY", "CERTIFICATE"),
            p256Public + "\n" + p256Public,
            "garbage text",
            "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n",
            string.Empty,
        ];
    }

    [Theory]
    [MemberData(nameof(BadKeys))]
    public void Other_curves_private_keys_and_garbage_are_refused(string pem)
    {
        Assert.False(NodeKey.TryParsePublicKey(pem, out _, out _));
    }
}
