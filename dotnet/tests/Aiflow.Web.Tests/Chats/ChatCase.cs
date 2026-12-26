using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Chats;
using Aiflow.Server.Tests.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Chats;

/// <summary>One end of a WebSocket of the hub, a page or a node, with JSON messages.</summary>
public sealed class HubSocket(WebSocket socket) : IDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));

    public Task SendAsync(object message) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, endOfMessage: true, _timeout.Token);

    /// <summary>The next message, or null when the hub ended the socket.</summary>
    public async Task<JsonObject?> NextAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult part;
            try
            {
                part = await socket.ReceiveAsync(buffer, _timeout.Token);
            }
            catch (Exception e) when (e is WebSocketException or IOException)
            {
                return null;
            }

            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return JsonNode.Parse(message.ToArray())!.AsObject();
            }
        }
    }

    /// <summary>The next message, which must be of <paramref name="type"/>.</summary>
    public async Task<JsonObject> NextAsync(string type)
    {
        var message = await NextAsync();
        Assert.NotNull(message);
        Assert.Equal(type, JsonRead.AsString(message["type"]));
        return message;
    }

    public Task CloseAsync() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);

    public void Dispose()
    {
        socket.Dispose();
        _timeout.Dispose();
    }
}

/// <summary>The hub with one approved node that gives chats of the project <see cref="Key"/>, a signed-in user and the sockets of both.</summary>
public abstract class ChatCase : IAsyncLifetime
{
    protected const string Sid = "claude-0000abcd";
    protected const string Key = "3f9a1c07be";

    protected ChatCase() => Host = new NodeTestHost(
        timings: t => t.ActionWait = TimeSpan.FromMilliseconds(100),
        configure: b => b.ConfigureTestServices(s => s.AddSingleton(Limits)));

    protected NodeTestHost Host { get; }

    protected ChatLimits Limits { get; } = new();

    protected TestNode Node { get; } = new();

    protected CookiesByName Cookies { get; } = new();

    protected string Token { get; private set; } = string.Empty;

    protected HttpClient User { get; private set; } = null!;

    protected string Project => Node.NodeId + "/" + Key;

    public virtual async Task InitializeAsync()
    {
        Token = await Host.ApprovedTokenAsync(Node);
        await StateAsync(1, chats: true);
        User = await Host.UserAsync(cookies: Cookies);
    }

    public Task DisposeAsync()
    {
        User.Dispose();
        Node.Dispose();
        Host.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>The snapshot of the node: <see cref="Key"/> with or without <c>chats</c>.</summary>
    protected async Task StateAsync(long seq, bool chats)
    {
        var project = new JsonObject { ["key"] = Key, ["title"] = "proj" };
        if (chats)
        {
            project["chats"] = true;
        }

        var reply = await Host.PutStateAsync(Token, new JsonObject { ["seq"] = seq, ["projects"] = new JsonArray(project) });
        Assert.Equal(HttpStatusCode.NoContent, reply.Status);
    }

    protected Task<HubSocket> PageAsync(string? cookie = null, string? origin = "https://localhost") => OpenAsync("/api/live", headers =>
    {
        headers.Cookie = cookie ?? Cookies.Header;
        if (origin is not null)
        {
            headers.Origin = origin;
        }
    });

    protected Task<HubSocket> NodeAsync(string? token = null) => OpenAsync("/node/v1/live", headers =>
    {
        headers.Authorization = "Bearer " + (token ?? Token);
        headers[Server.Nodes.NodeProtocol.VersionHeader] = "1";
    });

    /// <summary>The page follows <see cref="Sid"/> as its chat <paramref name="sub"/>.</summary>
    protected Task FollowAsync(HubSocket page, int sub = 1, long after = 0) =>
        page.SendAsync(new { type = "chat", sub, project = Project, sid = Sid, after });

    protected static object Events(JsonNode? sub, params long[] seqs) =>
        new { type = "events", sub, events = seqs.Select(seq => new { seq, kind = "text", text = "event " + seq }) };

    /// <summary>The numbers of the events in the message: <c>4, 5</c>.</summary>
    protected static string Seqs(JsonObject message) => string.Join(", ", message["events"]!.AsArray().Select(e => (long)e!["seq"]!));

    protected Task<Reply> HistoryAsync(string? project = null, string sid = Sid, HttpClient? user = null) =>
        NodeTestHost.UserGetAsync(user ?? User, $"/api/session/{sid}/history?project={Uri.EscapeDataString(project ?? Project)}");

    protected async Task<JsonElement> NodeOfStateAsync() =>
        (await NodeTestHost.UserGetAsync(User, "/api/state")).Json.GetProperty("projects")[0].GetProperty("node");

    private async Task<HubSocket> OpenAsync(string path, Action<Microsoft.AspNetCore.Http.IHeaderDictionary> headers)
    {
        var client = Host.App.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => headers(request.Headers);
        return new HubSocket(await client.ConnectAsync(new Uri("wss://localhost" + path), CancellationToken.None));
    }
}
