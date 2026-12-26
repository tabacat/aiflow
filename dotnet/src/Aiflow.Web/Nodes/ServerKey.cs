using System.Security.Cryptography;
using System.Text;
using Aiflow.Core;

namespace Aiflow.Server.Nodes;

/// <summary>
/// The identity of the server for its nodes: a P-256 key in the data folder. Every node keeps its public part, so another
/// key means that every computer must be connected again: a file that cannot be read stops the start and is never replaced.
/// </summary>
public sealed class ServerKey : IDisposable
{
    public const string FileName = "node-server-key.pem";

    private readonly ECDsa _key;
    private readonly Lock _lock = new();

    private ServerKey(ECDsa key)
    {
        _key = key;
        var der = key.ExportSubjectPublicKeyInfo();
        PublicPem = PemEncoding.WriteString("PUBLIC KEY", der) + "\n";
        Id = NodeKey.ComputeNodeId(der);
    }

    /// <summary>The <c>PUBLIC KEY</c> PEM that a node gets when it is paired.</summary>
    public string PublicPem { get; }

    /// <summary>The id of the key, by the rule of <c>node_id</c>.</summary>
    public string Id { get; }

    /// <summary>Reads the key of the folder, or makes one when there is no file yet.</summary>
    public static ServerKey LoadOrCreate(string folder, ILogger logger)
    {
        var path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(folder);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var tmp = path + ".tmp";
            OwnerFiles.Write(tmp, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem() + "\n"),
                e => logger.LogWarning(e, "The rights of the server key {Path} were not restricted to its owner", path));
            // never over a file that appeared meanwhile
            File.Move(tmp, path, overwrite: false);
            logger.LogInformation("Made the server key {Path}", path);
        }

        var loaded = ECDsa.Create();
        try
        {
            loaded.ImportFromPem(File.ReadAllText(path));
            if (loaded.ExportParameters(true).Curve.Oid.Value != NodeKey.P256Oid)
            {
                throw new CryptographicException("not a P-256 key");
            }

            return new ServerKey(loaded);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            loaded.Dispose();
            throw new InvalidOperationException(
                $"The server key {path} cannot be read: {e.Message}. Restore the file from a backup. Without it every computer must be "
                + "connected again: only then delete the file.", e);
        }
    }

    public string Sign(byte[] message)
    {
        lock (_lock)
        {
            return NodeKey.Sign(_key, message);
        }
    }

    public void Dispose() => _key.Dispose();
}
