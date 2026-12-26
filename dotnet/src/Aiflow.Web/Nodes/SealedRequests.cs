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
    public const string SessionHeader = "X-Aiflow-Session";

    public const string RequestHeader = "X-Aiflow-Request";

    public const string ContentType = "application/octet-stream";

    /// <summary>The body of the endpoint is sealed and has at most <paramref name="maxBytes"/> of plaintext.</summary>
    public static RouteHandlerBuilder Sealed(this RouteHandlerBuilder endpoint, int maxBytes) =>
        endpoint.AddEndpointFilter(async (invocation, next) =>
            await OpenAsync(invocation.HttpContext, maxBytes) is { } refusal ? refusal : await next(invocation));

    /// <summary>200 with the sealed JSON of <paramref name="value"/>.</summary>
    public static IResult Answer(object value) => new SealedAnswer(value);

    /// <summary>The answer to a request that needs none: also sealed, so that nobody else can say it.</summary>
    public static IResult Accepted() => Answer(new { ok = true });

    private static async Task<IResult?> OpenAsync(HttpContext context, int maxBytes)
    {
        var request = context.Request;
        var services = context.RequestServices;
        var sessions = services.GetRequiredService<NodeSessions>();
        var requestId = request.Headers[RequestHeader].ToString();
        if (sessions.Find(request.Headers[SessionHeader].ToString()) is not { } session)
        {
            return UnknownSession();
        }

        if (!NodeDtos.IsId43(requestId))
        {
            return NodeProtocol.Error(StatusCodes.Status400BadRequest, "bad_request", $"{RequestHeader} must be 43 base64url characters.");
        }

        var limit = maxBytes + SessionKeys.Overhead;
        var bytes = request.ContentLength > limit ? null : await BodyReader.ReadLimitedAsync(request.Body, limit, context.RequestAborted);
        if (bytes is null)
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

    /// <summary>401: the node makes a new session and tries once more.</summary>
    public static IResult UnknownSession() =>
        NodeProtocol.Error(StatusCodes.Status401Unauthorized, "unknown_session", "The session is unknown or over: make a new one.");

    private sealed class SealedAnswer(object value) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var call = NodeCall.Of(context);
            var body = call.Session.Keys.SealAnswer(
                context.Request.Method, context.Request.Path.Value!, call.Session.Id, call.RequestId, StatusCodes.Status200OK,
                JsonSerializer.SerializeToUtf8Bytes(value, NodeProtocol.Json));
            context.Response.ContentType = ContentType;
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
        }
    }
}
