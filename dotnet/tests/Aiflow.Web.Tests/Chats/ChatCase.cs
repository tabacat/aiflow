using System.Buffers.Text;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Chats;
using Aiflow.Server.Nodes;
using Aiflow.Server.Tests.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Chats;

/// <summary>One end of a WebSocket of the hub, a page or a node, with JSON messages; those of a node are sealed.</summary>
public sealed class HubSocket(WebSocket socket, SocketSeal? seal = null) : IDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));

    public Task SendAsync(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        return SendRawAsync(seal?.Seal(bytes) ?? bytes);
    }

    public Task SendRawAsync(byte[] bytes) => socket.SendAsync(
        bytes, seal is null ? WebSocketMessageType.Text : WebSocketMessageType.Binary, endOfMessage: true, _timeout.Token);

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
                var bytes = message.ToArray();
                if (seal is not null)
                {
                    Assert.Equal(WebSocketMessageType.Binary, part.MessageType);
                    bytes = seal.Open(bytes);
                    Assert.NotNull(bytes);
                }

                return JsonNode.Parse(bytes)!.AsObject();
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

    protected string Token { get; set; } = string.Empty;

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
        Assert.Equal(HttpStatusCode.OK, reply.Status);
    }

    protected Task<HubSocket> PageAsync(string? cookie = null, string? origin = "https://localhost") => OpenAsync("/api/live", headers =>
    {
        headers.Cookie = cookie ?? Cookies.Header;
        if (origin is not null)
        {
            headers.Origin = origin;
        }
    });

    /// <summary>The socket of the node in its session; <paramref name="requestId"/> and <paramref name="path"/> are what it seals.
    /// The connection is open for the client before the hub attaches it, so this waits until the hub counts the node as live.</summary>
    protected async Task<HubSocket> NodeAsync(string? requestId = null, string path = NodeProtocol.PathPrefix + "/live")
    {
        requestId ??= NodeKey.NewSecret();
        var keys = Host.KeysOf(Token);
        var node = await OpenAsync(
            NodeProtocol.PathPrefix + "/live",
            headers =>
            {
                headers[NodeProtocol.VersionHeader] = "2";
                headers[SealedRequests.SessionHeader] = Token;
                headers[SealedRequests.RequestHeader] = requestId;
                headers[SealedRequests.SealHeader] = Base64Url.EncodeToString(keys.SealRequest("GET", path, Token, requestId, []));
            },
            keys.Socket(Token, requestId, server: false));
        var hub = Host.App.Services.GetRequiredService<ChatHub>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!hub.IsLive(Node.NodeId))
        {
            await Task.Delay(5, timeout.Token);
        }

        return node;
    }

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

    private async Task<HubSocket> OpenAsync(string path, Action<Microsoft.AspNetCore.Http.IHeaderDictionary> headers, SocketSeal? seal = null)
    {
        var client = Host.App.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => headers(request.Headers);
        return new HubSocket(await client.ConnectAsync(new Uri("wss://localhost" + path), CancellationToken.None), seal);
    }
}
