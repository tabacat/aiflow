using Aiflow.Server.Nodes;

namespace Aiflow.Server.State;

/// <summary><c>PUT /node/v2/state</c>: the node's snapshot of its projects.</summary>
public static class StateEndpoints
{
    public static RouteGroupBuilder MapStateEndpoints(this RouteGroupBuilder node)
    {
        node.MapPut("/state", PutStateAsync).Sealed(SnapshotReader.MaxBytes);
        return node;
    }

    private static async Task<IResult> PutStateAsync(HttpContext context, SnapshotStore store)
    {
        var call = NodeCall.Of(context);
        var (snapshot, error) = await SnapshotReader.ReadAsync(call.Body, context.RequestAborted);
        if (error is not null)
        {
            return NodeProtocol.Error(error.Status, error.Code, error.Message);
        }

        // An old or repeated seq is ignored: still accepted, so the node does not retry it.
        await store.SaveAsync(call.NodeId, snapshot!, context.RequestAborted);
        return SealedRequests.Accepted();
    }
}
