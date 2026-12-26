using System.Security.AccessControl;
using System.Security.Principal;
using Aiflow.Core;
using Aiflow.Server.Nodes;
using Aiflow.Service.Node;

namespace Aiflow.Service.Tests.Node;

/// <summary>The key of the node and its file.</summary>
public sealed class NodeKeyTests : ServiceCase
{
    /// <summary>A new key written as the key of the node.</summary>
    private static void WriteNewKey()
    {
        using var key = NodeIdentity.NewKey();
        NodeIdentity.WriteKey(NodeIdentity.PrivatePem(key));
    }

    [Fact]
    public void New_key_is_written_only_on_demand_and_read_back()
    {
        using var key = NodeIdentity.NewKey();
        Assert.Null(NodeIdentity.KeyId());

        NodeIdentity.WriteKey(NodeIdentity.PrivatePem(key));

        Assert.Equal(NodeIdentity.IdOf(key), NodeIdentity.KeyId());
        using var loaded = NodeIdentity.Load();
        Assert.True(NodeKey.Verify(key, NodeKey.Sign(loaded, [1, 2]), [1, 2]));
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----\n", File.ReadAllText(NodeFiles.KeyPath()), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(NodeFiles.Dir(), ".key.pem.tmp")));
    }

    [Fact]
    public void Public_pem_and_node_id_belong_together()
    {
        using var key = NodeIdentity.NewKey();

        var pem = NodeIdentity.PublicPem(key);

        Assert.StartsWith("-----BEGIN PUBLIC KEY-----\n", pem, StringComparison.Ordinal);
        Assert.EndsWith("-----END PUBLIC KEY-----\n", pem, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', pem);
        Assert.True(NodeKey.TryParsePublicKey(pem, out var parsed, out var nodeId));
        parsed.Dispose();
        Assert.Equal(NodeIdentity.IdOf(key), nodeId);
    }

    [Fact]
    public void Fingerprint_is_the_start_of_the_node_id_in_groups_of_four()
    {
        Assert.Equal("abcd efgh ijkl mnop qrst", NodeIdentity.Fingerprint("abcdefghijklmnopqrstuvwxyz"));
        Assert.Equal("abcd ef", NodeIdentity.Fingerprint("abcdef"));
    }

    [Fact]
    public void Only_the_owner_can_read_the_key()
    {
        WriteNewKey();
        var path = NodeFiles.KeyPath();

        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            var rule = Assert.Single(rules);
            Assert.Equal(WindowsIdentity.GetCurrent().User, rule.IdentityReference);
            Assert.False(rule.IsInherited);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void Broken_key_is_an_aiflow_error()
    {
        Directory.CreateDirectory(NodeFiles.Dir());
        File.WriteAllText(NodeFiles.KeyPath(), "not a key\n");

        var e = Assert.Throws<AiflowError>(NodeIdentity.Load);
        Assert.StartsWith("key.pem: ", e.Message, StringComparison.Ordinal);
    }
}
