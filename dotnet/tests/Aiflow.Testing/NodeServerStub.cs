using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Server.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aiflow.Testing;

/// <summary>One request the stub got: the method, the path, the headers (names in lower case) and the opened body.</summary>
public sealed record StubRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// A node server of protocol v2 for the tests of the node client, on a real Kestrel at <c>127.0.0.1</c> and a free
/// port, plain HTTP or TLS with the given certificate: one-time codes, sessions, snapshots and commands (a long poll). It
/// uses the handshake and the sealing of the server; the vectors of the protocol check those on their own. The
/// properties let a test change an answer, sign with another key or lose an answer on the way.
/// </summary>
public class NodeServerStub : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, StubCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NodeSession> _sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _closing = new();
    private WebApplication? _app;

    /// <summary>The key of the server; another one stands for another server at the same address.</summary>
    public ECDsa ServerKey { get; set; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The life of a session.</summary>
    public TimeSpan SessionTtl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The nodes by id: their public key and status.</summary>
    public ConcurrentDictionary<string, StubNode> Nodes { get; } = new(StringComparer.Ordinal);

    /// <summary>The sessions made so far.</summary>
    public int SessionsIssued { get; private set; }

    /// <summary>A plain answer in place of the one of the stub, or null: (method, path) → (status, body).</summary>
    public Func<string, string, (int Status, JsonNode? Body)?>? Forge { get; set; }

    /// <summary>Changes a finished answer of <c>pair</c> on its way, as a relay does.</summary>
    public Action<JsonObject>? Rewrite { get; set; }

    /// <summary>So many next answers are lost: the request is handled, then the connection breaks.</summary>
    public int LoseAnswers { get; set; }

    /// <summary>The snapshots of <c>PUT state</c>, in order.</summary>
    public ConcurrentQueue<JsonNode?> States { get; } = new();

    /// <summary>The commands that a poll gives away (and removes).</summary>
    public ConcurrentQueue<JsonObject> Commands { get; } = new();

    /// <summary>The files that wait for the node, by id; <c>taken</c> removes one.</summary>
    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>The results of the commands.</summary>
    public ConcurrentQueue<JsonNode?> Results { get; } = new();

    /// <summary>Every request, in order.</summary>
    public ConcurrentQueue<StubRequest> Requests { get; } = new();

    /// <summary><c>scheme://127.0.0.1:port</c>: the origin the client signs.</summary>
    public string Origin { get; private set; } = string.Empty;

    /// <summary>A new one-time code, as the panel shows it.</summary>
    public string NewCode()
    {
        var code = PairingCode.New();
        var secret = PairingCode.Derive(code);
        _codes[secret.Id] = new StubCode(secret);
        return PairingCode.Format(code);
    }

    /// <summary>Starts the stub; with <paramref name="certificate"/> it speaks TLS.</summary>
    public static async Task<NodeServerStub> StartAsync(X509Certificate2? certificate = null, NodeServerStub? stub = null)
    {
        stub ??= new NodeServerStub();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l =>
        {
            if (certificate is not null)
            {
                l.UseHttps(certificate);
            }
        }));
        var app = builder.Build();
        app.Run(stub.HandleAsync);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        stub.Origin = $"{(certificate is null ? "http" : "https")}://127.0.0.1:{address.Port}";
        stub._app = app;
        return stub;
    }

    /// <summary>A self-signed server certificate for <c>127.0.0.1</c> and <c>localhost</c>.</summary>
    public static X509Certificate2 SelfSignedCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Windows SChannel needs a key it can use: export and import as PFX
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>The headers of the requests to <paramref name="path"/>.</summary>
    public IEnumerable<StubRequest> RequestsTo(string path) => Requests.Where(r => r.Path == path);

    /// <summary>Forgets every session: the next request gets 401 (a restart of the server).</summary>
    public void ClearSessions() => _sessions.Clear();

    /// <summary>Waits until <paramref name="condition"/> holds; false after <paramref name="timeout"/>.</summary>
    public static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= timeout)
            {
                return false;
            }

            Thread.Sleep(15);
        }

        return true;
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var (method, path) = (request.Method, request.Path.Value ?? string.Empty);
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        var requestId = request.Headers[SealedRequests.RequestHeader].ToString();
        NodeSession? session = null;
        var isSealed = request.ContentType == SealedRequests.ContentType;
        if (isSealed && _sessions.TryGetValue(request.Headers[SealedRequests.SessionHeader].ToString(), out session))
        {
            raw = session.Keys.OpenRequest(method, path, session.Id, requestId, raw) ?? throw new InvalidOperationException("a wrong seal");
        }

        var text = isSealed && session is null ? string.Empty : Text(raw);
        Requests.Enqueue(new StubRequest(
            method, path, request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), text));
        var body = text.Length == 0 ? [] : (JsonObject)JsonNode.Parse(text)!;

        int status;
        JsonNode? answer;
        var plain = true;
        byte[]? file = null;
        if (Forge?.Invoke(method, path) is { } forged)
        {
            (status, answer) = forged;
        }
        else if (isSealed && session is null)
        {
            (status, answer) = Error(401, "unknown_session");
        }
        else if (session is not null && path.Split('/') is ["", "node", "v2", "files", var id, .. var rest])
        {
            if (rest is ["taken"])
            {
                Files.TryRemove(id, out _);
                (status, answer, plain) = (200, new JsonObject { ["ok"] = true }, false);
            }
            else if (Files.TryGetValue(id, out file))
            {
                (status, answer, plain) = (200, null, false);
            }
            else
            {
                (status, answer) = Error(404, "not_found");
            }
        }
        else if (session is not null)
        {
            (status, answer) = (200, await SealedAsync(method, path, body));
            plain = false;
        }
        else
        {
            (status, answer) = (method, path) switch
            {
                ("POST", "/node/v2/pair") => Pair(body.Deserialize<NodeDtos.PairRequest>(NodeProtocol.Json)!),
                ("POST", "/node/v2/session") => Session(body.Deserialize<NodeDtos.SessionRequest>(NodeProtocol.Json)!),
                _ => Error(404, "not_found"),
            };
        }

        if (plain && answer is JsonObject o)
        {
            Rewrite?.Invoke(o);
        }

        if (LoseAnswers > 0)
        {
            LoseAnswers--;
            context.Abort();
            return;
        }

        context.Response.StatusCode = status;
        var bytes = file ?? Encoding.UTF8.GetBytes(answer?.ToJsonString() ?? string.Empty);
        context.Response.ContentType = plain ? "application/json" : SealedRequests.ContentType;
        await context.Response.Body.WriteAsync(
            plain ? bytes : session!.Keys.SealAnswer(method, path, session.Id, requestId, status, bytes));
    }

    private static string Text(byte[] raw)
    {
        if (raw is not [0x1f, 0x8b, ..])
        {
            return Encoding.UTF8.GetString(raw);
        }

        using var reader = new StreamReader(new GZipStream(new MemoryStream(raw), CompressionMode.Decompress), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static (int, JsonNode?) Error(int status, string error) =>
        (status, new JsonObject { ["error"] = error, ["message"] = error });

    private static JsonNode? Json<T>(T value) => JsonSerializer.SerializeToNode(value, NodeProtocol.Json);

    private (int, JsonNode?) Pair(NodeDtos.PairRequest r)
    {
        if (!_codes.TryGetValue(r.PairingId!, out var code))
        {
            return Error(403, "invalid_code");
        }

        (int, JsonNode?) Refuse(string error) =>
            (403, Json(new NodeDtos.PairRefusal(error, error, code.Secret.Mac(NodeHandshake.PairRefusal(r, 403, error, error)))));

        if (!NodeKey.TryParsePublicKey(r.PublicKey, out var key, out var nodeId)
            || !code.Secret.Verify(NodeHandshake.PairRequest(r), r.Mac)
            || !NodeKey.Verify(key, r.Signature, NodeHandshake.PairSigned(r)))
        {
            return Refuse("invalid_proof");
        }

        if (r.Origin != Origin)
        {
            return Refuse("wrong_origin");
        }

        if (code.NodeId is { } user && user != nodeId)
        {
            return Refuse("code_used");
        }

        if (Nodes.TryGetValue(nodeId, out var known) && known.Status == "revoked")
        {
            return Refuse("revoked");
        }

        code.NodeId = nodeId;
        Nodes[nodeId] = new StubNode(key, r.Name!, "approved");
        var pem = ServerKey.ExportSubjectPublicKeyInfoPem() + "\n";
        return (200, Json(new NodeDtos.PairResponse(pem, nodeId, code.Secret.Mac(NodeHandshake.PairAnswer(r, pem, nodeId)))));
    }

    private (int, JsonNode?) Session(NodeDtos.SessionRequest r)
    {
        var serverId = NodeKey.ComputeNodeId(ServerKey.ExportSubjectPublicKeyInfo());
        (int, JsonNode?) Refuse(int status, string error) => (status, Json(new NodeDtos.SessionRefusal(
            error, error, NodeKey.Sign(ServerKey, NodeHandshake.SessionRefusal(Origin, serverId, r, status, error, error)))));

        if (!Nodes.TryGetValue(r.NodeId!, out var node))
        {
            return Refuse(404, "unknown_node");
        }

        if (!NodeKey.Verify(node.Key, r.Signature, NodeHandshake.SessionRequest(Origin, serverId, r)))
        {
            return Refuse(403, "invalid_signature");
        }

        if (node.Status == "revoked")
        {
            return Refuse(403, "revoked");
        }

        using var ephemeral = NodeHandshake.NewEphemeral();
        var expires = DateTimeOffset.UtcNow + SessionTtl;
        var answer = new NodeDtos.SessionResponse(
            NodeKey.NewSecret(), NodeHandshake.PublicOf(ephemeral), NodeProtocol.FormatTime(expires), string.Empty);
        var transcript = NodeHandshake.SessionAnswer(Origin, serverId, r, answer);
        var keys = NodeHandshake.DeriveKeys(NodeHandshake.SharedSecret(ephemeral, r.EphemeralKey)!, transcript);
        _sessions[answer.SessionId] = new NodeSession(answer.SessionId, r.NodeId!, keys, expires);
        SessionsIssued++;
        return (200, Json(answer with { Signature = NodeKey.Sign(ServerKey, transcript) }));
    }

    private async Task<JsonNode> SealedAsync(string method, string path, JsonObject body)
    {
        switch (method, path)
        {
            case ("PUT", "/node/v2/state"):
                States.Enqueue(body.DeepClone());
                break;
            case ("POST", "/node/v2/commands/poll"):
                await WaitForCommandsAsync((int)body["wait"]!);
                var list = new JsonArray();
                while (Commands.TryDequeue(out var command))
                {
                    list.Add(command);
                }

                return new JsonObject { ["commands"] = list };
            default:
                Results.Enqueue(body.DeepClone());
                break;
        }

        return new JsonObject { ["ok"] = true };
    }

    /// <summary>The long poll: waits up to <paramref name="wait"/> seconds (at most 30) for a command.</summary>
    private async Task WaitForCommandsAsync(int wait)
    {
        var limit = TimeSpan.FromSeconds(Math.Clamp(wait, 0, 30));
        var start = Stopwatch.GetTimestamp();
        while (Commands.IsEmpty && Stopwatch.GetElapsedTime(start) < limit && !_closing.IsCancellationRequested)
        {
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        foreach (var node in Nodes.Values)
        {
            node.Key.Dispose();
        }

        ServerKey.Dispose();
        _closing.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class StubCode(PairingSecret secret)
    {
        public PairingSecret Secret { get; } = secret;

        public string? NodeId { get; set; }
    }
}

/// <summary>A node of the stub: its public key, name and status (<c>approved</c>, <c>revoked</c>).</summary>
public sealed class StubNode(ECDsa key, string name, string status)
{
    public ECDsa Key { get; } = key;

    public string Name { get; } = name;

    public string Status { get; set; } = status;
}
