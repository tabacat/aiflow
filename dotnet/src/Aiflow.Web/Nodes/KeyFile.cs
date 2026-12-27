using System.Security.Cryptography;
using System.Text;
using Aiflow.Core;

namespace Aiflow.Server.Nodes;

/// <summary>A private P-256 key of the server in a file of the data folder.</summary>
public static class KeyFile
{
    /// <summary>
    /// Reads the key, or makes one when there is no file yet. A file that cannot be read stops the start and is never
    /// replaced: <paramref name="loss"/> says what a new key means.
    /// </summary>
    public static ECDsa LoadOrCreate(string path, string name, string loss, ILogger logger)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var tmp = path + ".tmp";
            OwnerFiles.Write(tmp, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem() + "\n"),
                e => logger.LogWarning(e, "The rights of the {Name} {Path} were not restricted to its owner", name, path));
            // never over a file that appeared meanwhile
            File.Move(tmp, path, overwrite: false);
            logger.LogInformation("Made the {Name} {Path}", name, path);
        }

        var loaded = ECDsa.Create();
        try
        {
            loaded.ImportFromPem(File.ReadAllText(path));
            if (loaded.ExportParameters(true).Curve.Oid.Value != NodeKey.P256Oid)
            {
                throw new CryptographicException("not a P-256 key");
            }

            return loaded;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            loaded.Dispose();
            throw new InvalidOperationException(
                $"The {name} {path} cannot be read: {e.Message}. Restore the file from a backup. {loss}: only then delete the file.", e);
        }
    }
}
