using System.Text.Json;
using Aiflow.Server.Audit;
using Aiflow.Server.Auth;
using Aiflow.Server.Commands;
using Aiflow.Server.Data;
using Aiflow.Server.Nodes;
using Aiflow.Server.Options;
using Microsoft.Extensions.Options;

namespace Aiflow.Server.Api;

/// <summary>Node administration for the panel: <c>/api/nodes</c>, the one-time codes, revoke and rename.</summary>
public static class NodeAdminEndpoints
{
    public const int MaxNameLength = 64;

    private const int MaxBodyBytes = 4 * 1024;

    public static RouteGroupBuilder MapNodeAdminEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/nodes", ListAsync);
        api.MapPost("/nodes/pairings", CreatePairingAsync);
        api.MapGet("/nodes/pairings/{id}", PairingAsync);
        api.MapPost("/nodes/{id}/revoke", RevokeAsync);
        api.MapPost("/nodes/{id}/rename", RenameAsync);
        return api;
    }

    /// <summary>Groups of four characters of the first 20 of the node id.</summary>
    public static string Fingerprint(string id)
    {
        var head = id.Length > 20 ? id[..20] : id;
        return string.Join(' ', Enumerable.Range(0, (head.Length + 3) / 4).Select(i => head.Substring(i * 4, Math.Min(4, head.Length - i * 4))));
    }

    public static string? CleanName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: >= 1 and <= MaxNameLength } && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    private static async Task<IResult> ListAsync(NodeRegistry registry, TimeProvider time, CommandTimings timings, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var nodes = await registry.ListAsync(ct);
        return Results.Json(new { nodes = nodes.Select(n => Dto(n, now, timings)) }, NodeProtocol.Json);
    }

    /// <summary>A new one-time code. This answer is the only place where the code ever appears.</summary>
    private static async Task<IResult> CreatePairingAsync(
        HttpContext context, PairingCodes codes, NodeRegistry registry, IOptions<AiflowOptions> options)
    {
        if (string.IsNullOrWhiteSpace(options.Value.PublicOrigin))
        {
            return ApiError.Result(
                StatusCodes.Status503ServiceUnavailable, "not_configured", "Aiflow:PublicOrigin is not set on the server.");
        }

        var user = AuditLog.ActorOf(context.User);
        if (!codes.TryCreate(user, out var code, out var pairing))
        {
            return ApiError.Result(
                StatusCodes.Status429TooManyRequests, "too_many_codes",
                $"{PairingCodes.MaxLive} codes wait already: use one of them or wait until they expire.");
        }

        await registry.AuditAsync("node.pairing_created", user, AuditLog.IpOf(context), null, context.RequestAborted);
        return Results.Json(
            new
            {
                id = pairing.Secret.Id,
                code = PairingCode.Format(code),
                origin = options.Value.PublicOrigin,
                expires_at = NodeProtocol.FormatTime(pairing.ExpiresAt),
            },
            NodeProtocol.Json);
    }

    private static async Task<IResult> PairingAsync(
        string id, PairingCodes codes, NodeRegistry registry, TimeProvider time, CommandTimings timings, CancellationToken ct)
    {
        var (status, nodeId) = codes.StatusOf(id);
        return nodeId is not null && await registry.FindAsync(nodeId, ct) is { } node
            ? Results.Json(new { status, node = Dto(node, time.GetUtcNow().UtcDateTime, timings) }, NodeProtocol.Json)
            : Results.Json(new { status }, NodeProtocol.Json);
    }

    private static async Task<IResult> RevokeAsync(
        string id, HttpContext context, NodeRegistry registry, NodeSessions sessions, CommandSignals signals, TimeProvider time,
        CommandTimings timings)
    {
        var ct = context.RequestAborted;
        if (await registry.FindAsync(id, ct) is null)
        {
            return NotFound();
        }

        if (!await registry.RevokeAsync(id, AuditLog.ActorOf(context.User), AuditLog.IpOf(context), ct))
        {
            return Conflict("The node is already revoked.");
        }

        sessions.EndNode(id);
        // Its open poll ends at once.
        signals.NotifyNode(id);

        return await ReplyAsync(id, registry, time, timings, ct);
    }

    private static async Task<IResult> RenameAsync(
        string id, HttpContext context, NodeRegistry registry, TimeProvider time, CommandTimings timings)
    {
        var ct = context.RequestAborted;
        var (root, error) = await BodyReader.ReadObjectAsync(context, MaxBodyBytes);
        if (error is not null)
        {
            return ApiError.Result(error.Status, error.Code, error.Message);
        }

        string? name = null;
        if (root.TryGetProperty("name", out var element) && element.ValueKind == JsonValueKind.String)
        {
            name = CleanName(element.GetString());
        }

        if (name is null)
        {
            return ApiError.Result(
                StatusCodes.Status400BadRequest, "bad_request",
                $"name must be 1 to {MaxNameLength} characters without control characters.");
        }

        if (!await registry.RenameAsync(id, name, AuditLog.ActorOf(context.User), AuditLog.IpOf(context), ct))
        {
            return NotFound();
        }

        return await ReplyAsync(id, registry, time, timings, ct);
    }

    private static async Task<IResult> ReplyAsync(
        string id, NodeRegistry registry, TimeProvider time, CommandTimings timings, CancellationToken ct) =>
        await registry.FindAsync(id, ct) is { } node
            ? Results.Json(Dto(node, time.GetUtcNow().UtcDateTime, timings), NodeProtocol.Json)
            : NotFound();

    private static IResult NotFound() =>
        ApiError.Result(StatusCodes.Status404NotFound, "not_found", "No such node.");

    private static IResult Conflict(string message) =>
        ApiError.Result(StatusCodes.Status409Conflict, "conflict", message);

    private static NodeDto Dto(Node n, DateTime now, CommandTimings timings)
    {
        var lastSeen = n.LastSeenAt is { } seen ? DateTime.SpecifyKind(seen, DateTimeKind.Utc) : (DateTime?)null;
        return new NodeDto(
            n.Id,
            Fingerprint(n.Id),
            n.Name,
            n.Status,
            CommandDtos.Time(n.CreatedAt),
            n.ApprovedAt is { } at ? CommandDtos.Time(at) : null,
            n.ApprovedBy,
            lastSeen is { } last ? CommandDtos.Time(last) : null,
            lastSeen is { } l && now - l <= timings.OnlineWindow,
            n.PluginVersion);
    }

    public sealed record NodeDto(
        string Id,
        string Fingerprint,
        string Name,
        string Status,
        string CreatedAt,
        string? ApprovedAt,
        string? ApprovedBy,
        string? LastSeen,
        bool Online,
        string? PluginVersion);
}
