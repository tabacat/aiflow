using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Push;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiflow.Server.Tests.Push;

public sealed class PushCryptoTests
{
    private static byte[] B(string text) => Base64Url.DecodeFromChars(text);

    /// <summary>RFC 8291, appendix A.</summary>
    [Fact]
    public void Encrypts_the_example_of_the_standard()
    {
        var own = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var key = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new ECPoint { X = own[1..33], Y = own[33..] },
        });

        var body = PushEncryption.Encrypt(
            "When I grow up, I want to be a watermelon"u8,
            B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            B("BTBZMqHH6r4Tts7J_aSIgg"), key, B("DGv6ra1nlYgDCS1FRnbzlw"));

        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_"
            + "yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64Url.EncodeToString(body));
    }

    [Fact]
    public void A_body_is_never_longer_than_a_push_service_takes()
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = PushEncryption.PublicOf(browser.ExportParameters(false));

        Assert.Equal(4096, PushEncryption.Encrypt(new byte[PushEncryption.MaxPlaintext], key, new byte[16]).Length);
        Assert.Throws<CryptographicException>(() => PushEncryption.Encrypt(new byte[PushEncryption.MaxPlaintext + 1], key, new byte[16]));
    }

    [Fact]
    public void Only_a_point_of_the_curve_is_a_public_key()
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = PushEncryption.PublicOf(browser.ExportParameters(false));

        Assert.True(PushEncryption.IsPublicKey(key));
        Assert.False(PushEncryption.IsPublicKey(key[..64]));
        Assert.False(PushEncryption.IsPublicKey([]));
        Assert.False(PushEncryption.IsPublicKey([0x04, .. Enumerable.Repeat((byte)1, 64)]));
    }

    [Fact]
    public void Token_verifies_with_the_public_key_and_the_key_is_kept()
    {
        var folder = Directory.CreateTempSubdirectory("aiflow-push-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            using var key = PushKey.LoadOrCreate(folder, NullLogger.Instance);
            var header = key.Authorization("https://push.example.com", "https://aiflow.example.com", now);

            Assert.StartsWith("vapid t=", header, StringComparison.Ordinal);
            var parts = header["vapid t=".Length..].Split(",k=");
            Assert.Equal(key.Public, parts[1]);
            var token = parts[0].Split('.');
            var point = B(parts[1]);
            using var verify = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..] },
            });
            Assert.True(verify.VerifyData(Encoding.ASCII.GetBytes($"{token[0]}.{token[1]}"), B(token[2]), HashAlgorithmName.SHA256));
            var claims = JsonDocument.Parse(B(token[1])).RootElement;
            Assert.Equal("https://push.example.com", claims.GetProperty("aud").GetString());
            Assert.Equal("https://aiflow.example.com", claims.GetProperty("sub").GetString());
            Assert.InRange(claims.GetProperty("exp").GetInt64(), now.ToUnixTimeSeconds() + 1, now.AddHours(24).ToUnixTimeSeconds());

            using var again = PushKey.LoadOrCreate(folder, NullLogger.Instance);
            Assert.Equal(key.Public, again.Public);

            File.WriteAllText(Path.Combine(folder, PushKey.FileName), "not a key\n");
            Assert.Throws<InvalidOperationException>(() => PushKey.LoadOrCreate(folder, NullLogger.Instance));
            Assert.Equal("not a key\n", File.ReadAllText(Path.Combine(folder, PushKey.FileName)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/x", true)]
    [InlineData("https://FCM.googleapis.com:443/x", true)]
    [InlineData("https://updates.push.services.mozilla.com/x", true)]
    [InlineData("http://fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://user@fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com.example.com/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("fcm.googleapis.com", false)]
    public void Only_the_listed_hosts_are_allowed(string endpoint, bool allowed) =>
        Assert.Equal(allowed, PushHosts.AddressOf(endpoint) is { } address && PushHosts.Parse(null).Allows(address));

    [Theory]
    [InlineData("https://push.example.com")]
    [InlineData("*.example.com")]
    [InlineData("push.example.com:443")]
    [InlineData("127.0.0.1")]
    public void A_setting_that_is_not_a_host_name_stops_the_start(string value) =>
        Assert.Contains("Aiflow:PushHosts", Assert.Throws<InvalidOperationException>(() => PushHosts.Parse(value)).Message, StringComparison.Ordinal);
}
