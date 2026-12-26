using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server;
using Aiflow.Server.Chats;
using Aiflow.Server.Data;
using Aiflow.Server.Modes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aiflow.Service.Tests.Node;

/// <summary>
/// The real hub on a Kestrel at <c>127.0.0.1</c>, with the test sign-in and a data folder of its own. It can stop and
/// start again on the same address. The hub takes the test for its proxy, so its Secure cookies work over plain HTTP.
/// </summary>
internal sealed class RealHub : IAsyncDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "aiflow-hub-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly HttpClient _http;
    private WebApplication? _app;

    private RealHub()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Origin = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        _http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(Origin) };
        _http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
    }

    public string Origin { get; }

    public static async Task<RealHub> StartAsync()
    {
        var hub = new RealHub();
        await hub.UpAsync();
        await hub.SendAsync(HttpMethod.Post, "/e2e/login", new JsonObject { ["user"] = "alice", ["groups"] = new JsonArray("aiflow") });
        var session = await hub.GetAsync("/api/session");
        hub._http.DefaultRequestHeaders.Add("X-Aiflow-Token", JsonRead.Str(session.Body!["token"]));
        return hub;
    }

    public async Task UpAsync()
    {
        var builder = WebHost.CreateBuilder(
        [
            "--environment=E2E", "--urls=" + Origin, "--contentRoot=" + AppContext.BaseDirectory, "--Aiflow:TestAuth=true",
            "--Aiflow:PublicOrigin=" + Origin, "--Aiflow:KnownProxies=127.0.0.1", "--Aiflow:DataDir=" + _data,
        ]);
        builder.Logging.ClearProviders();
        _app = WebHost.Build(builder, AuthMode.Oidc(builder));
        await _app.StartAsync();
    }

    public async Task DownAsync()
    {
        await _app!.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    public Task<(HttpStatusCode Status, JsonObject? Body)> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public Task<(HttpStatusCode Status, JsonObject? Body)> PostAsync(string path, JsonObject? body = null) => SendAsync(HttpMethod.Post, path, body);

    public Task<(HttpStatusCode Status, JsonObject? Body)> HistoryAsync(string project, string sid) =>
        GetAsync($"/api/session/{sid}/history?project={Uri.EscapeDataString(project)}");

    public async Task<HubPage> PageAsync()
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Cookie", CookieHeader);
        socket.Options.SetRequestHeader("Origin", Origin);
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        await socket.ConnectAsync(new Uri("ws" + Origin["http".Length..] + "/api/live"), CancellationToken.None);
        return new HubPage(socket);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await DownAsync();
        }

        _http.Dispose();
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_data, "aiflow.db")}"))
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }

        Directory.Delete(_data, recursive: true);
    }

    /// <summary>Uploads a file as the page does → its id.</summary>
    public async Task<string> UploadAsync(string project, byte[] data)
    {
        using var content = new ByteArrayContent(data);
        var (status, body) = await SendAsync(HttpMethod.Post, $"/api/files?project={Uri.EscapeDataString(project)}", content);
        Assert.Equal(HttpStatusCode.OK, status);
        return JsonRead.Str(body!["file"]);
    }

    /// <summary>The files that wait on the disk of the hub.</summary>
    public string[] Waiting()
    {
        var root = Path.Combine(_data, "files");
        return Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [];
    }

    /// <summary>All that the database has of the commands: their values, results and audit.</summary>
    public string Stored()
    {
        using var scope = _app!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiflowDbContext>();
        return string.Join('\n', db.Commands.AsEnumerable().Select(c => c.Payload + c.Result).Concat(db.Audit.AsEnumerable().Select(a => a.Details)));
    }

    private string CookieHeader => string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}"));

    private Task<(HttpStatusCode Status, JsonObject? Body)> SendAsync(HttpMethod method, string path, JsonObject? body = null) =>
        SendAsync(method, path, body is null ? null : JsonContent.Create(body));

    private async Task<(HttpStatusCode Status, JsonObject? Body)> SendAsync(HttpMethod method, string path, HttpContent? content)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", CookieHeader);
        }

        using var response = await _http.SendAsync(request);
        foreach (var line in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
        {
            var pair = line.Split(';')[0].Split('=', 2);
            _cookies[pair[0]] = pair[1];
        }

        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? (JsonObject)JsonNode.Parse(text)! : null);
    }
}

/// <summary>The socket of a page of <see cref="RealHub"/>; the messages wait in a queue until the test takes them.</summary>
internal sealed class HubPage : IAsyncDisposable
{
    private readonly ClientWebSocket _raw;
    private readonly JsonSocket _socket;
    private readonly BlockingCollection<JsonObject> _messages = [];
    private readonly Task _run;

    public HubPage(ClientWebSocket raw)
    {
        _raw = raw;
        _socket = new JsonSocket(raw, ChatLimits.MaxNodeMessage);
        _run = _socket.RunAsync(
            (message, _) =>
            {
                _messages.Add(message);
                return Task.CompletedTask;
            },
            CancellationToken.None);
    }

    public Task Ended => _socket.Ended;

    public void Follow(int sub, string project, string sid, long after) => _socket.Post(new JsonObject
    {
        ["type"] = "chat",
        ["sub"] = sub,
        ["project"] = project,
        ["sid"] = sid,
        ["after"] = after,
    });

    /// <summary>The next message of <paramref name="type"/>; the ones before it are skipped.</summary>
    public JsonObject Next(string type)
    {
        while (_messages.TryTake(out var message, TimeSpan.FromSeconds(20)))
        {
            if (JsonRead.AsString(message["type"]) == type)
            {
                return message;
            }
        }

        throw new TimeoutException($"no message `{type}`");
    }

    /// <summary>The numbers of the events up to <paramref name="last"/>, from as many messages as they come in.</summary>
    public string SeqsTo(long last)
    {
        var seqs = new List<long>();
        while (seqs.Count == 0 || seqs[^1] < last)
        {
            seqs.AddRange(Next("events")["events"]!.AsArray().Select(e => (long)e!["seq"]!));
        }

        return string.Join(", ", seqs);
    }

    public async ValueTask DisposeAsync()
    {
        _socket.End();
        await _run;
        _socket.Dispose();
        _raw.Dispose();
        _messages.Dispose();
    }
}
