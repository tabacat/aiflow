using System.Diagnostics;
using System.Text.Json;
using Aiflow.Server.Audit;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Commands;

/// <summary>Node side of the commands: <c>POST /node/v2/commands/poll</c> (long-poll) and <c>POST /node/v2/commands/{id}/result</c>.</summary>
public static class CommandEndpoints
{
    private const int MaxPollBytes = 1024;

    /// <summary>A result body is capped at 1 MB.</summary>
    public const int MaxResultBytes = 1024 * 1024;

    public static RouteGroupBuilder MapCommandEndpoints(this RouteGroupBuilder node)
    {
        node.MapPost("/commands/poll", PollAsync).Sealed(MaxPollBytes);
        node.MapPost("/commands/{id}/result", ResultAsync).Sealed(MaxResultBytes);
        return node;
    }

    private static async Task<IResult> PollAsync(
        HttpContext context, CommandStore store, NodeSessions sessions, CommandSignals signals, CommandTimings timings)
    {
        var call = NodeCall.Of(context);
        var (root, error) = BodyReader.ParseObject(call.Body);
        if (error is not null)
        {
            return NodeProtocol.Error(error.Status, error.Code, error.Message);
        }

        var timeout = timings.DefaultPoll;
        if (root.TryGetProperty("wait", out var wait))
        {
            if (wait.ValueKind != JsonValueKind.Number || !wait.TryGetInt32(out var seconds) || seconds < 0)
            {
                return NodeProtocol.Error(
                    StatusCodes.Status400BadRequest, "bad_request", "wait must be a non-negative integer number of seconds.");
            }

            timeout = TimeSpan.FromSeconds(seconds);
        }

        if (timeout > timings.MaxPoll)
        {
            timeout = timings.MaxPoll;
        }

        var nodeId = call.NodeId;
        var ct = context.RequestAborted;
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                // The signal is taken before the check: a command created after the check still wakes the wait.
                var signal = signals.NodeSignal(nodeId);
                // A revoked node is woken too: its session is over, and it gets nothing more.
                if (sessions.Find(call.Session.Id) is null)
                {
                    return SealedRequests.UnknownSession();
                }

                var commands = await store.DeliverAsync(nodeId, ct);
                var remaining = timeout - Stopwatch.GetElapsedTime(started);
                if (commands.Count > 0 || !await CommandSignals.WaitAsync(signal, remaining, ct))
                {
                    return SealedRequests.Answer(new { commands = commands.Select(CommandDtos.ForNode).ToList() });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The node closed the poll: nothing is delivered.
            return Results.Empty;
        }
    }

    private static async Task<IResult> ResultAsync(
        HttpContext context, string id, CommandStore store, CommandSignals signals)
    {
        if (!Guid.TryParse(id, out var commandId))
        {
            return NotFound();
        }

        var call = NodeCall.Of(context);
        var (root, error) = BodyReader.ParseObject(call.Body);
        if (error is not null)
        {
            return NodeProtocol.Error(error.Status, error.Code, error.Message);
        }

        if (!root.TryGetProperty("ok", out var okElement) || okElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return NodeProtocol.Error(StatusCodes.Status400BadRequest, "bad_request", "ok must be true or false.");
        }

        string? nodeError = null;
        if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind != JsonValueKind.Null)
        {
            if (errorElement.ValueKind != JsonValueKind.String)
            {
                return NodeProtocol.Error(StatusCodes.Status400BadRequest, "bad_request", "error must be a string or null.");
            }

            nodeError = errorElement.GetString();
        }

        JsonElement? data = root.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null
            ? dataElement
            : null;

        var outcome = await store.StoreResultAsync(
            call.NodeId, commandId, okElement.GetBoolean(), data, nodeError, AuditLog.IpOf(context), context.RequestAborted);
        if (outcome == ResultOutcome.NotFound)
        {
            return NotFound();
        }

        if (outcome == ResultOutcome.Stored)
        {
            signals.NotifyResult(commandId);
        }

        return SealedRequests.Accepted();
    }

    private static IResult NotFound() =>
        NodeProtocol.Error(StatusCodes.Status404NotFound, "not_found", "No such command for this node.");
}
