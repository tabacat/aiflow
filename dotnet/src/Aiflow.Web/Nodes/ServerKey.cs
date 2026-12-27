using System.Security.Cryptography;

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
    public static ServerKey LoadOrCreate(string folder, ILogger logger) => new(KeyFile.LoadOrCreate(
        Path.Combine(folder, FileName), "server key", "Without it every computer must be connected again", logger));

    public string Sign(byte[] message)
    {
        lock (_lock)
        {
            return NodeKey.Sign(_key, message);
        }
    }

    public void Dispose() => _key.Dispose();
}
