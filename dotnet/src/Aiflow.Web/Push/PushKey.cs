using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Push;

/// <summary>
/// The key by which the push services know this server (VAPID, RFC 8292). A browser subscribes for one key, so another key
/// ends every subscription.
/// </summary>
public sealed class PushKey : IDisposable
{
    public const string FileName = "push-vapid-key.pem";

    /// <summary>RFC 8292 allows at most 24 hours.</summary>
    private static readonly TimeSpan TokenTime = TimeSpan.FromHours(12);

    private readonly ECDsa _key;
    private readonly Lock _lock = new();

    private PushKey(ECDsa key)
    {
        _key = key;
        Public = Base64Url.EncodeToString(PushEncryption.PublicOf(key.ExportParameters(false)));
    }

    /// <summary>The public key as a browser takes it: base64url of the uncompressed point.</summary>
    public string Public { get; }

    public static PushKey LoadOrCreate(string folder, ILogger logger) => new(KeyFile.LoadOrCreate(
        Path.Combine(folder, FileName), "push key", "Without it notifications must be turned on again on every device", logger));

    /// <summary>
    /// The <c>Authorization</c> header of a request to the push service at <paramref name="audience"/> (an origin);
    /// <paramref name="subject"/>: where its operator finds who sends.
    /// </summary>
    public string Authorization(string audience, string subject, DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new { aud = audience, exp = (now + TokenTime).ToUnixTimeSeconds(), sub = subject }));
        var signed = $"{header}.{claims}";
        lock (_lock)
        {
            return $"vapid t={signed}.{Base64Url.EncodeToString(_key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256))},k={Public}";
        }
    }

    public void Dispose() => _key.Dispose();
}
