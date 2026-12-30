using System.Buffers.Text;
using System.Text.Json;
using Aiflow.Server.Commands;

namespace Aiflow.Server.Nodes;

/// <summary>A request of a node after it was opened: its session, its id and its plaintext.</summary>
public sealed record NodeCall(NodeSession Session, string RequestId, byte[] Body)
{
    public string NodeId => Session.NodeId;

    public static NodeCall Of(HttpContext context) => context.Features.Get<NodeCall>()!;
}

/// <summary>
/// The sealed requests of a session. The filter finds the session by the headers, opens the body and refuses everything
/// that the node did not seal for this very request; it reads no cookie. A handler gets the plaintext from
/// <see cref="NodeCall.Of"/> and answers with <see cref="Answer"/>; a refusal stays plain, and the node trusts none of it.
/// </summary>
public static class SealedRequests
{
    public const string SessionHeader = "X-Takt-Session";

    public const string LegacySessionHeader = "X-Aiflow-Session";

    public const string RequestHeader = "X-Takt-Request";

    public const string LegacyRequestHeader = "X-Aiflow-Request";

    /// <summary>The seal of a request for a WebSocket, which has no body: base64url of an empty sealed body.</summary>
    public const string SealHeader = "X-Takt-Seal";

    public const string LegacySealHeader = "X-Aiflow-Seal";

    public const string ContentType = "application/octet-stream";

    /// <summary>The body of the endpoint is sealed and has at most <paramref name="maxBytes"/> of plaintext.</summary>
    public static RouteHandlerBuilder Sealed(this RouteHandlerBuilder endpoint, int maxBytes) =>
        endpoint.AddEndpointFilter(async (invocation, next) =>
            await OpenAsync(invocation.HttpContext, maxBytes, BodyAsync) is { } refusal ? refusal : await next(invocation));

    /// <summary>
    /// The endpoint takes a WebSocket that a session opens: <see cref="SealHeader"/> stands for the body. The messages are
    /// sealed with <see cref="SocketOf"/>.
    /// </summary>
    public static RouteHandlerBuilder SealedSocket(this RouteHandlerBuilder endpoint) =>
        endpoint.AddEndpointFilter(async (invocation, next) =>
            invocation.HttpContext.WebSockets.IsWebSocketRequest
            && await OpenAsync(invocation.HttpContext, 0, SealAsync) is { } refusal ? refusal : await next(invocation));

    /// <summary>The seal of the server for the messages of the socket.</summary>
    public static SocketSeal SocketOf(NodeCall call) => call.Session.Keys.Socket(call.Session.Id, call.RequestId, server: true);

    /// <summary>200 with the sealed JSON of <paramref name="value"/>.</summary>
    public static IResult Answer(object value) => AnswerBytes(JsonSerializer.SerializeToUtf8Bytes(value, NodeProtocol.Json));

    /// <summary>200 with these sealed bytes as they are: a file.</summary>
    public static IResult AnswerBytes(byte[] plaintext) => new SealedAnswer(plaintext);

    /// <summary>The answer to a request that needs none: also sealed, so that nobody else can say it.</summary>
    public static IResult Accepted() => Answer(new { ok = true });

    private static async Task<IResult?> OpenAsync(HttpContext context, int maxBytes, Func<HttpContext, int, Task<byte[]?>> read)
    {
        var request = context.Request;
        var services = context.RequestServices;
        var sessions = services.GetRequiredService<NodeSessions>();
        var requestId = ReadHeader(request, RequestHeader, LegacyRequestHeader);
        if (sessions.Find(ReadHeader(request, SessionHeader, LegacySessionHeader)) is not { } session)
        {
            return UnknownSession();
        }

        if (!NodeDtos.IsId43(requestId))
        {
            return NodeProtocol.Error(StatusCodes.Status400BadRequest, "bad_request", $"{RequestHeader} must be 43 base64url characters.");
        }

        if (await read(context, maxBytes + SessionKeys.Overhead) is not { } bytes)
        {
            var error = BodyError.TooLarge(maxBytes);
            return NodeProtocol.Error(error.Status, error.Code, error.Message);
        }

        if (session.Keys.OpenRequest(request.Method, request.Path.Value!, session.Id, requestId, bytes) is not { } body)
        {
            return NodeProtocol.Error(StatusCodes.Status400BadRequest, "invalid_seal", "The body was not sealed for this request.");
        }

        if (!session.Accept(requestId))
        {
            return NodeProtocol.Error(StatusCodes.Status409Conflict, "repeated_request", "This request id was used already.");
        }

        if (!await services.GetRequiredService<NodeRegistry>().SeenAsync(session.NodeId, context.RequestAborted))
        {
            sessions.EndNode(session.NodeId);
            return UnknownSession();
        }

        context.Features.Set(new NodeCall(session, requestId, body));
        return null;
    }

    private static async Task<byte[]?> BodyAsync(HttpContext context, int limit) =>
        context.Request.ContentLength > limit
            ? null
            : await BodyReader.ReadLimitedAsync(context.Request.Body, limit, context.RequestAborted);

    // a header that is no base64url gives a seal that does not open
    private static Task<byte[]?> SealAsync(HttpContext context, int limit)
    {
        try
        {
            return Task.FromResult<byte[]?>(Base64Url.DecodeFromChars(ReadHeader(context.Request, SealHeader, LegacySealHeader)));
        }
        catch (FormatException)
        {
            return Task.FromResult<byte[]?>([]);
        }
    }

    private static string ReadHeader(HttpRequest request, string primary, string legacy)
    {
        var value = request.Headers[primary].ToString();
        return value.Length > 0 ? value : request.Headers[legacy].ToString();
    }

    /// <summary>401: the node makes a new session and tries once more.</summary>
    public static IResult UnknownSession() =>
        NodeProtocol.Error(StatusCodes.Status401Unauthorized, "unknown_session", "The session is unknown or over: make a new one.");

    private sealed class SealedAnswer(byte[] plaintext) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var call = NodeCall.Of(context);
            var body = call.Session.Keys.SealAnswer(
                context.Request.Method, context.Request.Path.Value!, call.Session.Id, call.RequestId, StatusCodes.Status200OK,
                plaintext);
            context.Response.ContentType = ContentType;
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
        }
    }
}
