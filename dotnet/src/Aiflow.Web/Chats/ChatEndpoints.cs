using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Audit;
using Aiflow.Server.Auth;
using Aiflow.Server.Commands;
using Aiflow.Server.Nodes;
using Aiflow.Server.Options;
using Aiflow.Server.State;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Aiflow.Server.Chats;

/// <summary>
/// The routes of the chats on the hub: <c>GET /node/v2/live</c>, the socket that a node opens; <c>GET /api/live</c>, the
/// one socket of a page; <c>GET /api/session/{sid}/history</c>; <c>POST /api/files</c> and <c>POST /node/v2/files/{id}</c>,
/// the way of an attached file through <see cref="ChatFiles"/>. The hub checks the user, the origin and that an approved
/// node has the project; whether the session belongs to the project only the node knows, and it checks that each time.
/// </summary>
public static class ChatEndpoints
{
    public const string UpgradeRequired = "upgrade_required";

    private const int MaxSid = 200;

    private const string UpgradeMessage =
        "This address takes only a WebSocket. A proxy before the server must pass the headers Upgrade and Connection.";

    /// <summary>Maps the socket of the nodes on <c>/node/v2</c>.</summary>
    public static RouteGroupBuilder MapNodeChatEndpoint(this RouteGroupBuilder node)
    {
        node.MapGet("/live", NodeAsync).SealedSocket();
        node.MapPost("/files/{id}", FileAsync).Sealed(0);
        node.MapPost("/files/{id}/taken", Taken).Sealed(0);
        return node;
    }

    /// <summary>Maps the routes of the page; must come before the 404 catch-all of <c>/api</c>.</summary>
    public static RouteGroupBuilder MapChatEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/live", PageAsync);
        api.MapGet("/session/{sid}/history", HistoryAsync);
        api.MapPost("/files", UploadAsync);
        return api;
    }

    // the raw bytes of one file, without its name: a proxy writes the address of a request to its log
    private static async Task<IResult> UploadAsync(HttpContext context, string? project, ChatFiles files, SnapshotStore snapshots)
    {
        var ct = context.RequestAborted;
        var (nodeId, key) = Split(project);
        if (await snapshots.ChatsOfAsync(nodeId, key, ct) is not { } chats)
        {
            return ApiError.Result(
                StatusCodes.Status404NotFound, "unknown_project", "No approved node has this project in its last snapshot.");
        }

        if (!chats)
        {
            return Off();
        }

        var data = context.Request.ContentLength > ChatLimits.MaxFile
            ? null
            : await BodyReader.ReadLimitedAsync(context.Request.Body, ChatLimits.MaxFile, ct);
        if (data is null)
        {
            return ApiError.Result(StatusCodes.Status413PayloadTooLarge, "too_large", "A file can have at most 10 MB.");
        }

        return files.Save(nodeId, key, data) is { } id
            ? Results.Json(new { file = id })
            : ApiError.Result(
                StatusCodes.Status507InsufficientStorage, "storage_full",
                "The server has no room for more files now. Try again in some minutes.");
    }

    private static async Task<IResult> FileAsync(HttpContext context, string id, ChatFiles files) =>
        await files.ReadAsync(NodeCall.Of(context).NodeId, id, context.RequestAborted) is { } data
            ? SealedRequests.AnswerBytes(data)
            : NodeProtocol.Error(StatusCodes.Status404NotFound, "not_found", "No such file for this node.");

    private static IResult Taken(HttpContext context, string id, ChatFiles files)
    {
        files.Taken(NodeCall.Of(context).NodeId, id);
        return SealedRequests.Accepted();
    }

    /// <summary>
    /// The name of the sign-in that the request belongs to, and its end. All tabs of a browser have the same one, a
    /// second browser of the same user has another.
    /// </summary>
    public static async Task<(string Name, DateTimeOffset? Ends)> SignInOf(HttpContext context)
    {
        var properties = (await context.AuthenticateAsync(AuthSetup.CookieScheme)).Properties;
        var issued = properties?.IssuedUtc?.UtcTicks.ToString(CultureInfo.InvariantCulture);
        return (AuditLog.ActorOf(context.User) + "|" + issued, properties?.ExpiresUtc);
    }

    private static async Task<IResult> NodeAsync(HttpContext context, ChatHub hub, NodeRegistry registry, IHostApplicationLifetime lifetime)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            return NodeProtocol.Error(StatusCodes.Status400BadRequest, UpgradeRequired, UpgradeMessage);
        }

        var call = NodeCall.Of(context);
        var nodeId = call.NodeId;
        using var raw = await context.WebSockets.AcceptWebSocketAsync();
        using var socket = new JsonSocket(raw, ChatLimits.MaxNodeMessage, seal: SealedRequests.SocketOf(call));
        var link = hub.Attach(nodeId, socket);
        try
        {
            // revoked between the check of the session and the line above: nothing else would close the socket
            if (await registry.FindAsync(nodeId, context.RequestAborted) is not { Status: NodeRegistry.Approved })
            {
                hub.Revoke(nodeId);
            }

            await socket.RunAsync(
                (message, size) =>
                {
                    hub.Receive(link, message, size);
                    return Task.CompletedTask;
                },
                lifetime.ApplicationStopping);
        }
        finally
        {
            hub.Detach(link);
        }

        return Results.Empty;
    }

    private static async Task<IResult> PageAsync(
        HttpContext context, ChatHub hub, ChatLimits limits, IServiceScopeFactory scopes, IOptions<AiflowOptions> options,
        TimeProvider time, IHostApplicationLifetime lifetime)
    {
        if (!OriginOk(context, options.Value))
        {
            return ApiError.Result(StatusCodes.Status403Forbidden, "forbidden", "The page is not of this server.");
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            return ApiError.Result(StatusCodes.Status400BadRequest, UpgradeRequired, UpgradeMessage);
        }

        var (signIn, ends) = await SignInOf(context);
        using var raw = await context.WebSockets.AcceptWebSocketAsync();
        using var socket = new JsonSocket(raw, ChatLimits.MaxPageMessage, limits.MaxQueued);
        var page = hub.AddPage(signIn, socket);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        await using var timer = time.CreateTimer(_ => socket.End(), null, Left(ends, time), Timeout.InfiniteTimeSpan);
        try
        {
            await socket.RunAsync((message, _) => HandleAsync(message, hub, page, scopes), ending.Token);
        }
        finally
        {
            hub.RemovePage(page);
        }

        return Results.Empty;
    }

    /// <summary>How long the sign-in still lasts. A timer takes at most about 49 days; the sign-in is shorter.</summary>
    private static TimeSpan Left(DateTimeOffset? ends, TimeProvider time)
    {
        if (ends is not { } at)
        {
            return Timeout.InfiniteTimeSpan;
        }

        var left = at - time.GetUtcNow();
        return left < TimeSpan.Zero ? TimeSpan.Zero : left > AuthSetup.SessionTime ? AuthSetup.SessionTime : left;
    }

    // a message that this hub does not know is of a newer page: nothing happens
    private static async Task HandleAsync(JsonObject message, ChatHub hub, ChatHub.PageLink page, IServiceScopeFactory scopes)
    {
        if (JsonRead.Int(message["sub"]) is not { } sub)
        {
            return;
        }

        switch (JsonRead.AsString(message["type"]))
        {
            case "chat" when JsonRead.AsString(message["sid"]) is { } sid:
                var (nodeId, project) = Split(JsonRead.AsString(message["project"]));
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var snapshots = scope.ServiceProvider.GetRequiredService<SnapshotStore>();
                    if (sid.Length > MaxSid || await snapshots.ChatsOfAsync(nodeId, project) is not { } chats)
                    {
                        hub.Unsubscribe(page, sub);
                        page.Socket.Post(new JsonObject { ["type"] = "gone", ["sub"] = sub });
                        break;
                    }

                    hub.Subscribe(page, sub, nodeId, project, sid, JsonRead.Int(message["after"]) ?? 0, off: !chats);
                }

                break;
            case "chat_end":
                hub.Unsubscribe(page, sub);
                break;
        }
    }

    private static async Task<IResult> HistoryAsync(
        HttpContext context, string sid, string? project, ChatHub hub, SnapshotStore snapshots, AuditLog audit)
    {
        var ct = context.RequestAborted;
        var (nodeId, key) = Split(project);
        if (sid.Length > MaxSid || await snapshots.ChatsOfAsync(nodeId, key, ct) is not { } chats)
        {
            return Unknown();
        }

        var (outcome, status, events) = await hub.HistoryAsync(nodeId, key, sid, ct);
        if (outcome == HistoryOutcome.Ok)
        {
            // a page asks again and again while the computer is away: only a chat that opens is an entry
            await audit.WriteAsync(context, context.User, "chat.open", new { project, sid });
        }

        return outcome switch
        {
            HistoryOutcome.Ok => Results.Json(new JsonObject { ["sid"] = sid, ["status"] = status, ["events"] = events }),
            HistoryOutcome.Unknown => Unknown(),
            HistoryOutcome.Off => Off(),
            HistoryOutcome.Offline when !chats => Off(),
            HistoryOutcome.Offline => ApiError.Result(
                StatusCodes.Status503ServiceUnavailable, "node_offline", "The computer of this project has no connection for chats."),
            HistoryOutcome.TooLarge => ApiError.Result(
                StatusCodes.Status502BadGateway, "history_too_large", "The history of this session is larger than 64 MB. Open it in the local panel."),
            _ => ApiError.Result(StatusCodes.Status504GatewayTimeout, "timeout", "The computer of this project did not answer in time."),
        };
    }

    private static IResult Unknown() =>
        ApiError.Result(StatusCodes.Status404NotFound, "unknown_session", "This project has no such session.");

    private static IResult Off() =>
        ApiError.Result(StatusCodes.Status503ServiceUnavailable, "chats_off", "Chats through the server are off on this computer.");

    /// <summary><c>&lt;node&gt;/&lt;key&gt;</c>; empty parts name no project.</summary>
    private static (string NodeId, string Project) Split(string? project)
    {
        var slash = project?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        return slash > 0 ? (project![..slash], project[(slash + 1)..]) : (string.Empty, string.Empty);
    }

    // a browser sends the cookie with a socket of any site, so the page must be of this server. nginx can pass the host
    // without its port: then the public address decides
    private static bool OriginOk(HttpContext context, AiflowOptions options)
    {
        var origin = context.Request.Headers.Origin.ToString();
        return origin.Length > 0
            && (string.Equals(origin, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase)
                || string.Equals(origin, options.PublicOrigin, StringComparison.OrdinalIgnoreCase));
    }
}
