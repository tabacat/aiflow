using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Data;
using Aiflow.Server.Push;
using Aiflow.Server.Tests.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Push;

/// <summary>The keys and the address that a browser gives for a subscription; it reads what comes to it.</summary>
public sealed class PushBrowser : IDisposable
{
    public const string Host = "fcm.googleapis.com";

    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    public string Endpoint { get; init; } = $"https://{Host}/fcm/send/{Guid.NewGuid():N}";

    private byte[] Public => PushEncryption.PublicOf(_key.ExportParameters(false));

    public object Subscription => new { endpoint = Endpoint, p256dh = Base64Url.EncodeToString(Public), auth = Base64Url.EncodeToString(_auth) };

    public JsonElement Read(byte[] body)
    {
        var salt = body[..16];
        var server = body[21..86];
        using var other = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = server[1..33], Y = server[33..] },
        });
        var secret = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, _key.DeriveRawSecretAgreement(other.PublicKey), 32, _auth, [.. "WebPush: info\0"u8, .. Public, .. server]);
        var plain = new byte[body.Length - 86 - 16];
        using var aes = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray()), 16);
        aes.Decrypt(
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray()), body.AsSpan(86, plain.Length), body.AsSpan(^16), plain);
        Assert.Equal(2, plain[^1]);
        return JsonDocument.Parse(plain.AsMemory(0, plain.Length - 1)).RootElement;
    }

    public void Dispose() => _key.Dispose();
}

public sealed record PushRequest(string Url, byte[] Body, Dictionary<string, string> Headers);

/// <summary>The push services: takes every request and answers as the test says, else <c>201</c>.</summary>
public sealed class FakePushService : HttpMessageHandler
{
    private readonly ConcurrentQueue<PushRequest> _requests = new();

    public Func<string, CancellationToken, Task<HttpResponseMessage>>? Answer { get; set; }

    public List<PushRequest> To(PushBrowser browser) => [.. _requests.Where(r => r.Url == browser.Endpoint)];

    public int Count => _requests.Count;

    public void Status(HttpStatusCode status) => Answer = (_, _) => Task.FromResult(new HttpResponseMessage(status));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        var headers = request.Headers.Concat(request.Content!.Headers).ToDictionary(h => h.Key, h => string.Join(',', h.Value), StringComparer.Ordinal);
        _requests.Enqueue(new PushRequest(url, await request.Content.ReadAsByteArrayAsync(cancellationToken), headers));
        return Answer is { } answer ? await answer(url, cancellationToken) : new HttpResponseMessage(HttpStatusCode.Created);
    }
}

/// <summary>The hub with fake push services, a node and its snapshots.</summary>
public sealed class PushCase : IDisposable
{
    private int _seq;

    public PushCase(string lang = "en", string? publicOrigin = NodeTestHost.Origin) => Host = new NodeTestHost(publicOrigin, configure: b =>
    {
        b.UseSetting("Aiflow:Lang", lang);
        b.ConfigureTestServices(s => s.AddSingleton(new PushHttp(Service)));
    });

    public NodeTestHost Host { get; }

    public FakePushService Service { get; } = new();

    public void Dispose()
    {
        Host.Dispose();
        Service.Dispose();
    }

    public object Event(string kind, string? task, string text, TimeSpan age = default) => new
    {
        at = (Host.Time.Now - age).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
        kind,
        task,
        text,
    };

    /// <summary>A project of a snapshot, its events the newest first; <paramref name="waiting"/>: the task with <c>needs</c>.</summary>
    public static object Project(string key, object[] events, string? waiting = null) =>
        WithTasks(key, events, waiting is null ? [] : [new { id = waiting, needs = "answer" }]);

    /// <summary>The same with the rows of the tasks as they are in the snapshot.</summary>
    public static object WithTasks(string key, object[] events, params object[] tasks) => new { key, name = key, tasks, events };

    /// <summary>What a node sends for a project that it could not read.</summary>
    public static object Failed(string key) => new { key, name = key, error = "cannot be read", tasks = Array.Empty<object>(), events = Array.Empty<object>() };

    public async Task PutAsync(string token, params object[] projects)
    {
        var reply = await Host.PutStateAsync(token, new { seq = ++_seq, now = Host.Time.Now, projects });
        Assert.Equal(HttpStatusCode.OK, reply.Status);
    }

    /// <summary>Turns the notifications on → the id of the device.</summary>
    public static async Task<Guid> SubscribeAsync(HttpClient user, PushBrowser browser)
    {
        var response = await user.PostAsJsonAsync("/api/push/devices", browser.Subscription);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    public List<PushMessage> Queue() => Host.WithDb(db => db.PushMessages.OrderBy(m => m.Id).ToList());

    public List<PushDevice> Devices() => Host.WithDb(db => db.PushDevices.ToList());

    /// <summary>Moves the clock and wakes the delivery, which waits by the real clock.</summary>
    public void Advance(TimeSpan by)
    {
        Host.Time.Advance(by);
        Host.App.Services.GetRequiredService<PushSignal>().Wake();
    }

    public static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("It did not happen in time.");
    }

    /// <summary>The messages of the browser, when the queue is empty again.</summary>
    public async Task<List<JsonElement>> ReceivedAsync(PushBrowser browser)
    {
        await Until(() => Queue().Count == 0);
        return [.. Service.To(browser).Select(r => browser.Read(r.Body))];
    }
}
