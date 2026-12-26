using System.Security.Cryptography;
using System.Text.Json;
using Aiflow.Server.Commands;
using Aiflow.Server.Options;
using Microsoft.Extensions.Options;

namespace Aiflow.Server.Nodes;

/// <summary>
/// <c>/node/v2</c>: <c>pair</c> and <c>session</c>, which prove themselves with MACs and signatures. Every other endpoint of
/// the group is sealed with the keys of a session (<see cref="SealedRequests"/>).
/// </summary>
public static class NodeEndpoints
{
    // One pairing at a time: the check of the code, the row of the node and the use of the code belong together.
    private static readonly SemaphoreSlim PairGate = new(1, 1);

    public static RouteGroupBuilder MapNodeEndpoints(this IEndpointRouteBuilder app)
    {
        // No sign-in scheme: the cookie of a user means nothing here.
        var group = app.MapGroup(NodeProtocol.PathPrefix).AllowAnonymous();
        group.MapPost("/pair", PairAsync).RequireRateLimiting(NodeRateLimits.PairPolicy);
        group.MapPost("/session", SessionAsync).RequireRateLimiting(NodeRateLimits.SessionPolicy);
        return group;
    }

    private static async Task<IResult> PairAsync(
        HttpContext context, PairingCodes codes, ServerKey server, NodeRateLimits limits, NodeRegistry registry,
        IOptions<AiflowOptions> options)
    {
        if (NotConfigured(options) is { } notConfigured)
        {
            return notConfigured;
        }

        var (request, error) = await ReadAsync<NodeDtos.PairRequest>(context);
        if (request is null || request.Validate() is not null)
        {
            return BadRequest(error ?? request?.Validate());
        }

        if (!NodeKey.TryParsePublicKey(request.PublicKey, out var key, out var nodeId))
        {
            return NodeProtocol.Error(
                StatusCodes.Status400BadRequest, "invalid_public_key", "public_key must be a P-256 SPKI PEM (PUBLIC KEY).");
        }

        using (key)
        {
            var ip = NodeRateLimits.ClientIp(context);
            if (!limits.TryAcquire(NodeRateLimits.PairPolicy, nodeId, ip, out var retryAfter))
            {
                return await RateLimitedAsync(context, limits, registry, NodeRateLimits.PairPolicy, nodeId, retryAfter);
            }

            await PairGate.WaitAsync(context.RequestAborted);
            try
            {
                if (codes.Find(request.PairingId) is not { } pairing)
                {
                    // The server has no key of this code, so this answer cannot have a MAC.
                    await AuditFailureAsync(registry, nodeId, ip, "invalid_code");
                    return NodeProtocol.Error(StatusCodes.Status403Forbidden, "invalid_code", "The code is unknown, used or expired.");
                }

                async Task<IResult> Refuse(string code, string message)
                {
                    await AuditFailureAsync(registry, nodeId, ip, code);
                    const int Status = StatusCodes.Status403Forbidden;
                    var mac = pairing.Secret.Mac(NodeHandshake.PairRefusal(request, Status, code, message));
                    return Results.Json(new NodeDtos.PairRefusal(code, message, mac), NodeProtocol.Json, statusCode: Status);
                }

                if (!pairing.Secret.Verify(NodeHandshake.PairRequest(request), request.Mac)
                    || !NodeKey.Verify(key, request.Signature!, NodeHandshake.PairSigned(request)))
                {
                    codes.Burn(pairing);
                    return await Refuse("invalid_proof", "The request was not made with this code. The code is no longer valid: make a new one.");
                }

                if (request.Origin != Origin(options))
                {
                    return await Refuse(
                        "wrong_origin", $"The address of this server is {Origin(options)}, not {request.Origin}. The code is still valid.");
                }

                if (pairing.NodeId is { } user && user != nodeId)
                {
                    return await Refuse("code_used", "Another computer used this code already: make a new one.");
                }

                if (await registry.FindAsync(nodeId, context.RequestAborted) is { Status: NodeRegistry.Revoked })
                {
                    return await Refuse(NodeRegistry.Revoked, "The key of this computer was revoked.");
                }

                // The same node asks again when it lost the answer: the code has done its work already.
                if (pairing.NodeId is null)
                {
                    await registry.PairAsync(
                        nodeId, request.PublicKey!, NodeDtos.NormalizeName(request.Name)!, request.PluginVersion!, pairing.User, ip,
                        context.RequestAborted);
                    codes.Use(pairing, nodeId);
                }

                return Results.Json(
                    new NodeDtos.PairResponse(
                        server.PublicPem, nodeId, pairing.Secret.Mac(NodeHandshake.PairAnswer(request, server.PublicPem, nodeId))),
                    NodeProtocol.Json);
            }
            finally
            {
                PairGate.Release();
            }
        }
    }

    private static async Task<IResult> SessionAsync(
        HttpContext context, NodeSessions sessions, ServerKey server, NodeRateLimits limits, NodeRegistry registry, TimeProvider time,
        IOptions<AiflowOptions> options)
    {
        if (NotConfigured(options) is { } notConfigured)
        {
            return notConfigured;
        }

        var (request, error) = await ReadAsync<NodeDtos.SessionRequest>(context);
        if (request is null || request.Validate() is not null)
        {
            return BadRequest(error ?? request?.Validate());
        }

        var nodeId = request.NodeId!;
        var ip = NodeRateLimits.ClientIp(context);
        if (!limits.TryAcquire(NodeRateLimits.SessionPolicy, nodeId, ip, out var retryAfter))
        {
            return await RateLimitedAsync(context, limits, registry, NodeRateLimits.SessionPolicy, nodeId, retryAfter);
        }

        var origin = Origin(options);

        // The node believes only a signed refusal: anybody else could make it drop its connection.
        async Task<IResult> Refuse(int status, string code, string message)
        {
            await AuditFailureAsync(registry, nodeId, ip, code);
            var signature = server.Sign(NodeHandshake.SessionRefusal(origin, server.Id, request, status, code, message));
            return Results.Json(new NodeDtos.SessionRefusal(code, message, signature), NodeProtocol.Json, statusCode: status);
        }

        var node = await registry.FindAsync(nodeId, context.RequestAborted);
        if (node is null || node.Status == NodeRegistry.Outdated)
        {
            return await Refuse(StatusCodes.Status404NotFound, "unknown_node", "This computer is not connected to the server.");
        }

        if (!NodeKey.TryParsePublicKey(node.PublicKey, out var key, out _))
        {
            return await Refuse(StatusCodes.Status403Forbidden, "invalid_signature", "The stored key of the node is unusable.");
        }

        using (key)
        {
            if (!NodeKey.Verify(key, request.Signature!, NodeHandshake.SessionRequest(origin, server.Id, request)))
            {
                return await Refuse(StatusCodes.Status403Forbidden, "invalid_signature", "The signature does not verify.");
            }
        }

        if (node.Status != NodeRegistry.Approved)
        {
            return await Refuse(StatusCodes.Status403Forbidden, NodeRegistry.Revoked, "The key of this computer was revoked.");
        }

        using var ephemeral = NodeHandshake.NewEphemeral();
        if (NodeHandshake.SharedSecret(ephemeral, request.EphemeralKey) is not { } secret)
        {
            return BadRequest("ephemeral_key must be a P-256 public key.");
        }

        var expiresAt = time.GetUtcNow() + NodeSessions.Lifetime;
        var answer = new NodeDtos.SessionResponse(
            NodeKey.NewSecret(), NodeHandshake.PublicOf(ephemeral), NodeProtocol.FormatTime(expiresAt), string.Empty);
        var transcript = NodeHandshake.SessionAnswer(origin, server.Id, request, answer);
        sessions.Add(new NodeSession(answer.SessionId, nodeId, NodeHandshake.DeriveKeys(secret, transcript), expiresAt));
        CryptographicOperations.ZeroMemory(secret);
        return Results.Json(answer with { Signature = server.Sign(transcript) }, NodeProtocol.Json);
    }

    private static string Origin(IOptions<AiflowOptions> options) => options.Value.PublicOrigin!;

    private static IResult? NotConfigured(IOptions<AiflowOptions> options) =>
        string.IsNullOrWhiteSpace(options.Value.PublicOrigin)
            ? NodeProtocol.Error(StatusCodes.Status503ServiceUnavailable, "not_configured", "Aiflow:PublicOrigin is not set on the server.")
            : null;

    private static IResult BadRequest(string? message) =>
        NodeProtocol.Error(StatusCodes.Status400BadRequest, "bad_request", message ?? "The request body is invalid.");

    private static Task AuditFailureAsync(NodeRegistry registry, string nodeId, string ip, string error) =>
        registry.AuditAsync("node.auth_failed", "node:" + nodeId, ip, new { error });

    private static async Task<IResult> RateLimitedAsync(
        HttpContext context, NodeRateLimits limits, NodeRegistry registry, string policy, string nodeId, TimeSpan retryAfter)
    {
        var ip = NodeRateLimits.ClientIp(context);
        if (limits.ShouldAudit(NodeRateLimits.NodeKeyOf(policy, nodeId, ip)))
        {
            await registry.AuditAsync("node.rate_limited", "node:" + nodeId, ip, new { limit = policy, per = "node" });
        }

        return NodeRateLimits.Rejected(retryAfter, context);
    }

    /// <summary>Reads a JSON body of at most 16 KB; returns an error text instead of throwing.</summary>
    private static async Task<(T? Value, string? Error)> ReadAsync<T>(HttpContext context)
        where T : class
    {
        var bytes = context.Request.ContentLength > NodeProtocol.MaxBodyBytes
            ? null
            : await BodyReader.ReadLimitedAsync(context.Request.Body, NodeProtocol.MaxBodyBytes, context.RequestAborted);
        if (bytes is null)
        {
            return (null, "The request body is larger than 16 KB.");
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(bytes, NodeProtocol.Json);
            return value is null ? (null, "The request body must be a JSON object.") : (value, null);
        }
        catch (JsonException)
        {
            return (null, "The request body is not valid JSON for this request.");
        }
    }
}
