using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Auth;
using Aiflow.Server.Commands;
using Aiflow.Server.Data;
using Aiflow.Server.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Nodes;

/// <summary>A clock the tests move by hand.</summary>
public sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>A node with a fresh P-256 key, signing like aiflow does.</summary>
public sealed class TestNode : IDisposable
{
    public TestNode(string name = "test-node")
    {
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Pem = Key.ExportSubjectPublicKeyInfoPem() + "\n";
        NodeId = NodeKey.ComputeNodeId(Key.ExportSubjectPublicKeyInfo());
        Name = name;
    }

    public ECDsa Key { get; }

    public string Pem { get; }

    public string NodeId { get; }

    public string Name { get; }

    /// <summary>A signed <c>pair</c> request with its MAC; <paramref name="change"/> runs before the signature.</summary>
    public NodeDtos.PairRequest PairRequest(
        string code, string origin = NodeTestHost.Origin, Func<NodeDtos.PairRequest, NodeDtos.PairRequest>? change = null)
    {
        var secret = PairingCode.Derive(PairingCode.Normalize(code)!);
        var r = new NodeDtos.PairRequest
        {
            PairingId = secret.Id,
            Origin = origin,
            PublicKey = Pem,
            Name = Name,
            PluginVersion = "0.2.196",
            Nonce = NodeKey.NewSecret(),
        };
        r = change?.Invoke(r) ?? r;
        r = r with { Signature = NodeKey.Sign(Key, NodeHandshake.PairSigned(r)) };
        return r with { Mac = secret.Mac(NodeHandshake.PairRequest(r)) };
    }

    /// <summary>A signed <c>session</c> request to the server with the key id <paramref name="serverId"/>.</summary>
    public NodeDtos.SessionRequest SessionRequest(ECDiffieHellman ephemeral, string serverId, string origin = NodeTestHost.Origin)
    {
        var r = new NodeDtos.SessionRequest { NodeId = NodeId, EphemeralKey = NodeHandshake.PublicOf(ephemeral) };
        return r with { Signature = NodeKey.Sign(Key, NodeHandshake.SessionRequest(origin, serverId, r)) };
    }

    public void Dispose() => Key.Dispose();
}

public sealed record Reply(HttpStatusCode Status, string Body, HttpResponseMessage Response)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public string? Error => Json.TryGetProperty("error", out var e) ? e.GetString() : null;

    /// <summary>The opened plaintext of a sealed answer.</summary>
    public byte[] Bytes { get; init; } = [];
}

/// <summary>
/// The cookies of a client by name. A <see cref="CookieContainer"/> drops a cookie whose end date is in the past of the
/// real clock, and the hub writes the end date by the clock of the test.
/// </summary>
public sealed class CookiesByName : DelegatingHandler
{
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

    /// <summary>The value of the <c>Cookie</c> header.</summary>
    public string Header => string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", Header);
        }

        var response = await base.SendAsync(request, cancellationToken);
        foreach (var line in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
        {
            var pair = line.Split(';')[0].Split('=', 2);
            if (pair[1].Length > 0)
            {
                _cookies[pair[0]] = pair[1];
            }
            else
            {
                _cookies.Remove(pair[0]);
            }
        }

        return response;
    }
}

/// <summary>The app with <c>PublicOrigin</c> set and a manual clock; helpers for the node protocol.</summary>
public sealed class NodeTestHost : IDisposable
{
    public const string Origin = "https://aiflow.example.com";

    private readonly AiflowFactory _factory = new();
    private readonly Dictionary<string, SessionKeys> _keys = new(StringComparer.Ordinal);

    public NodeTestHost(
        string? publicOrigin = Origin, Action<CommandTimings>? timings = null, Action<IWebHostBuilder>? configure = null)
    {
        timings?.Invoke(Timings);
        App = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Aiflow:PublicOrigin", publicOrigin ?? string.Empty);
            configure?.Invoke(b);
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<TimeProvider>(Time);
                s.AddSingleton(Timings);
            });
        });
        Client = App.CreateClient();
        Client.DefaultRequestHeaders.Add(NodeProtocol.VersionHeader, "2");
    }

    public ManualTime Time { get; } = new();

    public CommandTimings Timings { get; } = new();

    public WebApplicationFactory<HubEntry> App { get; }

    public HttpClient Client { get; }

    public string DataDir => _factory.DataDir;

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
    }

    public async Task<Reply> PostAsync(string path, object body, HttpClient? client = null)
    {
        var response = await (client ?? Client).PostAsJsonAsync(NodeProtocol.PathPrefix + path, body, NodeProtocol.Json);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    public async Task<Reply> SendAsync(HttpRequestMessage request)
    {
        var response = await Client.SendAsync(request);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    public ServerKey Server => App.Services.GetRequiredService<ServerKey>();

    public PairingCodes Codes => App.Services.GetRequiredService<PairingCodes>();

    /// <summary>A new one-time code of the user.</summary>
    public string NewCode(string user = "user:test")
    {
        Assert.True(Codes.TryCreate(user, out var code, out _));
        return code;
    }

    public Task<Reply> PairAsync(TestNode node, string? code = null) => PostAsync("/pair", node.PairRequest(code ?? NewCode()));

    /// <summary>Pairs the node; the answer must have the right MAC and the key of the server.</summary>
    public async Task ConnectAsync(TestNode node)
    {
        var code = NewCode();
        var request = node.PairRequest(code);
        var reply = await PostAsync("/pair", request);
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        ProtocolSchemas.AssertValid("pair.response", reply.Body);
        var answer = JsonSerializer.Deserialize<NodeDtos.PairResponse>(reply.Body, NodeProtocol.Json)!;
        Assert.Equal((Server.PublicPem, node.NodeId), (answer.ServerKey, answer.NodeId));
        Assert.True(PairingCode.Derive(code).Verify(NodeHandshake.PairAnswer(request, answer.ServerKey, answer.NodeId), answer.Mac));
    }

    /// <summary>The <c>session</c> request of the node, without a look at the answer.</summary>
    public async Task<Reply> SessionAsync(TestNode node)
    {
        using var ephemeral = NodeHandshake.NewEphemeral();
        return await PostAsync("/session", node.SessionRequest(ephemeral, Server.Id));
    }

    /// <summary>A new session of a paired node → its id; the host keeps its keys for the sealed requests.</summary>
    public async Task<string> OpenSessionAsync(TestNode node)
    {
        using var ephemeral = NodeHandshake.NewEphemeral();
        var request = node.SessionRequest(ephemeral, Server.Id);
        var reply = await PostAsync("/session", request);
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        ProtocolSchemas.AssertValid("session.response", reply.Body);
        var answer = JsonSerializer.Deserialize<NodeDtos.SessionResponse>(reply.Body, NodeProtocol.Json)!;
        var transcript = NodeHandshake.SessionAnswer(Origin, Server.Id, request, answer);
        Assert.True(NodeKey.TryParsePublicKey(Server.PublicPem, out var key, out _));
        using (key)
        {
            Assert.True(NodeKey.Verify(key, answer.Signature, transcript));
        }

        _keys[answer.SessionId] = NodeHandshake.DeriveKeys(NodeHandshake.SharedSecret(ephemeral, answer.EphemeralKey)!, transcript);
        return answer.SessionId;
    }

    /// <summary>Pairs the node and opens a session: the id of the session is the "token" of the helpers below.</summary>
    public async Task<string> ApprovedTokenAsync(TestNode node)
    {
        await ConnectAsync(node);
        return await OpenSessionAsync(node);
    }

    /// <summary>The keys of a session that this host opened.</summary>
    public SessionKeys KeysOf(string token) => _keys[token];

    public async Task<T> WithRegistryAsync<T>(Func<NodeRegistry, Task<T>> action)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<NodeRegistry>());
    }

    public T WithDb<T>(Func<AiflowDbContext, T> action)
    {
        using var scope = App.Services.CreateScope();
        return action(scope.ServiceProvider.GetRequiredService<AiflowDbContext>());
    }

    /// <summary>The smallest request of a session: a poll that does not wait.</summary>
    public Task<Reply> PingAsync(string token) => PollAsync(token);

    /// <summary>
    /// A sealed request of the session. The body of a 200 is the opened answer. The named arguments change what is sent
    /// after the body was sealed for the real values.
    /// </summary>
    public async Task<Reply> NodeSendAsync(
        HttpMethod method, string path, string token, byte[] body, string? requestId = null, string? sendPath = null,
        string? sendId = null, Func<byte[], byte[]>? change = null)
    {
        requestId ??= NodeKey.NewSecret();
        path = NodeProtocol.PathPrefix + path;
        var keys = _keys.GetValueOrDefault(token) ?? new SessionKeys(new byte[32], new byte[32]);
        var bytes = keys.SealRequest(method.Method, path, token, requestId, body);
        using var request = new HttpRequestMessage(method, sendPath is null ? path : NodeProtocol.PathPrefix + sendPath)
        {
            Content = new ByteArrayContent(change?.Invoke(bytes) ?? bytes),
        };
        request.Content.Headers.ContentType = new(SealedRequests.ContentType);
        request.Headers.Add(SealedRequests.SessionHeader, token);
        request.Headers.Add(SealedRequests.RequestHeader, sendId ?? requestId);
        var response = await Client.SendAsync(request);
        var answer = await response.Content.ReadAsByteArrayAsync();
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return new Reply(response.StatusCode, Encoding.UTF8.GetString(answer), response);
        }

        Assert.Equal(SealedRequests.ContentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Null(keys.OpenAnswer(method.Method, path, token, requestId, 201, answer));
        Assert.Null(keys.OpenAnswer(method.Method, path, token, NodeKey.NewSecret(), 200, answer));
        var opened = keys.OpenAnswer(method.Method, path, token, requestId, 200, answer);
        Assert.NotNull(opened);
        return new Reply(response.StatusCode, Encoding.UTF8.GetString(opened), response) { Bytes = opened };
    }

    public Task<Reply> PutStateAsync(string token, object snapshot) =>
        NodeSendAsync(HttpMethod.Put, "/state", token, JsonSerializer.SerializeToUtf8Bytes(snapshot));

    /// <summary><c>PUT /state</c> with raw bytes, optionally gzip-compressed inside the seal.</summary>
    public Task<Reply> PutStateRawAsync(string token, byte[] body, bool gzip = false)
    {
        if (gzip)
        {
            using var output = new MemoryStream();
            using (var zip = new GZipStream(output, CompressionLevel.Fastest))
            {
                zip.Write(body);
            }

            body = output.ToArray();
        }

        return NodeSendAsync(HttpMethod.Put, "/state", token, body);
    }

    /// <summary>A poll; <paramref name="wait"/> is written into the JSON as it is, null leaves it out.</summary>
    public Task<Reply> PollAsync(string token, string? wait = "0") =>
        NodeSendAsync(HttpMethod.Post, "/commands/poll", token, Encoding.UTF8.GetBytes(wait is null ? "{}" : $"{{\"wait\":{wait}}}"));

    public Task<Reply> PostResultAsync(string token, string commandId, object result) =>
        NodeSendAsync(HttpMethod.Post, $"/commands/{commandId}/result", token, JsonSerializer.SerializeToUtf8Bytes(result));

    /// <summary>A paired node with a session and a snapshot (<c>seq</c> 1) of the given projects.</summary>
    public async Task<string> NodeWithProjectsAsync(TestNode node, params string[] keys)
    {
        var token = await ApprovedTokenAsync(node);
        var reply = await PutStateAsync(token, new { seq = 1, projects = keys.Select(k => new { key = k, title = k }) });
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        return token;
    }

    /// <summary>A client on <c>https://localhost</c> (the cookies are Secure) that does not follow redirects.</summary>
    public HttpClient HttpsClient(CookiesByName? cookies = null) =>
        App.CreateDefaultClient(new Uri("https://localhost"), cookies ?? new CookiesByName());

    /// <summary>
    /// A signed-in user of the allowed group, with the antiforgery header set on every request. The cookies go to
    /// <paramref name="cookies"/>, for a request that does not go through the client (a WebSocket).
    /// </summary>
    public async Task<HttpClient> UserAsync(string user = "alice", bool antiforgery = true, CookiesByName? cookies = null)
    {
        var client = HttpsClient(cookies);
        (await client.GetAsync($"/test/signin?user={Uri.EscapeDataString(user)}&groups=aiflow")).EnsureSuccessStatusCode();
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        if (antiforgery)
        {
            client.DefaultRequestHeaders.Add(AuthSetup.AntiforgeryHeader, session.GetProperty("token").GetString());
        }

        return client;
    }

    public static async Task<Reply> UserGetAsync(HttpClient user, string path)
    {
        var response = await user.GetAsync(path);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    public static async Task<Reply> ActionAsync(HttpClient user, object body)
    {
        var response = await user.PostAsJsonAsync("/api/action", body);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    public List<AuditEntry> Audit(string action) =>
        WithDb(db => db.Audit.Where(a => a.Action == action).OrderBy(a => a.Id).ToList());
}
