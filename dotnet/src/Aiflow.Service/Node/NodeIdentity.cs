using System.Security.Cryptography;
using System.Text;
using Aiflow.Core;
using Aiflow.Server.Nodes;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Node;

/// <summary>
/// The key of the node: <see cref="ECDsa"/> on P-256, without an <c>openssl</c> process. The key
/// file is PKCS#8 PEM, as <c>openssl genpkey</c> writes it; a key of an earlier version (PKCS#8 or SEC1
/// <c>EC PRIVATE KEY</c>) is read as is.
/// </summary>
public static class NodeIdentity
{
    /// <summary>A new P-256 key, only in memory: it is written when the server accepted it (<see cref="WriteKey"/>).</summary>
    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The key as <c>key.pem</c> keeps it.</summary>
    public static string PrivatePem(ECDsa key) => key.ExportPkcs8PrivateKeyPem() + "\n";

    /// <summary>
    /// The key goes to <c>.key.pem.tmp</c>, readable by the owner only from its creation (0600 on POSIX; on Windows no
    /// inherited rights, only the current user), then replaces <c>key.pem</c>.
    /// </summary>
    public static void WriteKey(string pem)
    {
        var path = NodeFiles.KeyPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, ".key.pem.tmp");
        OwnerFiles.Write(tmp, Encoding.ASCII.GetBytes(pem), NotRestricted);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Only the owner reads the key. A failure is logged, the key stays.</summary>
    public static void Restrict(string path)
    {
        try
        {
            OwnerFiles.Restrict(path);
        }
        catch (Exception e) when (OwnerFiles.IsRefusal(e))
        {
            NotRestricted(e);
        }
    }

    private static void NotRestricted(Exception e) =>
        Console.Error.WriteLine("node: " + L("права на ключ не ограничены: ", "key permissions were not restricted: ")
            + NodeFiles.Cut(e.Message, 200));

    /// <summary>The node id of <c>key.pem</c>, or null when there is no key.</summary>
    public static string? KeyId()
    {
        if (!File.Exists(NodeFiles.KeyPath()))
        {
            return null;
        }

        using var key = Load();
        return IdOf(key);
    }

    /// <summary>The node id of a key.</summary>
    public static string IdOf(ECDsa key) => NodeKey.ComputeNodeId(key.ExportSubjectPublicKeyInfo());

    /// <summary>The <c>PUBLIC KEY</c> PEM with <c>\n</c> line ends and a final <c>\n</c>.</summary>
    public static string PublicPem(ECDsa key) => PemEncoding.WriteString("PUBLIC KEY", key.ExportSubjectPublicKeyInfo()) + "\n";

    /// <summary>The first 20 characters of the node id in groups of 4.</summary>
    public static string Fingerprint(string nodeId) =>
        string.Join(" ", Enumerable.Range(0, 5).Select(i => i * 4).Where(i => i < nodeId.Length)
            .Select(i => nodeId.Substring(i, Math.Min(4, nodeId.Length - i))));

    /// <summary>The key of <c>key.pem</c>; an unreadable one throws <see cref="AiflowError"/>.</summary>
    public static ECDsa Load()
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(NodeFiles.KeyPath()));
            return key;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new AiflowError($"key.pem: {e.Message}");
        }
    }
}
