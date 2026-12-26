using System.Text.Json;
using Aiflow.Server.Chats;
using Aiflow.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Nodes;

/// <summary>The nodes in the database; also writes the node audit entries.</summary>
public sealed class NodeRegistry(AiflowDbContext db, TimeProvider time, ChatHub chats, ChatFiles files)
{
    public const string Approved = "approved";

    /// <summary>Connected with an earlier protocol, without a server key: the user connects the computer again.</summary>
    public const string Outdated = "outdated";

    public const string Revoked = "revoked";

    public static readonly TimeSpan LastSeenInterval = TimeSpan.FromSeconds(10);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public Task<Node?> FindAsync(string nodeId, CancellationToken ct = default) =>
        db.Nodes.AsNoTracking().FirstOrDefaultAsync(n => n.Id == nodeId, ct);

    /// <summary>
    /// The node is connected from now on. A known node keeps its name on the server and its snapshot. The caller has checked
    /// the code and that the node is not revoked.
    /// </summary>
    public async Task PairAsync(
        string nodeId, string publicKeyPem, string name, string pluginVersion, string user, string ip, CancellationToken ct = default)
    {
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, ct);
        if (node is null)
        {
            node = new Node { Id = nodeId, Name = name, PublicKey = publicKeyPem, Status = Approved, CreatedAt = Now };
            db.Nodes.Add(node);
        }

        node.Status = Approved;
        node.ApprovedBy = user;
        node.ApprovedAt = Now;
        node.PluginVersion = pluginVersion;
        AddAudit("node.pair", user, ip, new { node_id = nodeId, name = node.Name });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// False when the node is not connected any more. Records the node's <c>LastSeenAt</c>, at most once per
    /// <see cref="LastSeenInterval"/>, so a poll does not write on every request.
    /// </summary>
    public async Task<bool> SeenAsync(string nodeId, CancellationToken ct = default)
    {
        var match = await db.Nodes.AsNoTracking()
            .Where(n => n.Id == nodeId && n.Status == Approved)
            .Select(n => new { n.LastSeenAt })
            .FirstOrDefaultAsync(ct);
        if (match is null)
        {
            return false;
        }

        var now = Now;
        var stale = now - LastSeenInterval;
        if (match.LastSeenAt is not { } seen || seen <= stale)
        {
            await db.Nodes.Where(n => n.Id == nodeId && (n.LastSeenAt == null || n.LastSeenAt <= stale))
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.LastSeenAt, now), ct);
        }

        return true;
    }

    /// <summary>
    /// The nodes for the panel; those that wait for the user first. A revoked node is not in the list: it stays only in the
    /// database, so that its key is refused.
    /// </summary>
    public async Task<List<Node>> ListAsync(CancellationToken ct = default)
    {
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.Status != Revoked).ToListAsync(ct);
        return nodes
            .OrderBy(n => n.Status == Outdated ? 0 : 1)
            .ThenBy(n => n.Name, StringComparer.Ordinal)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Changes the name of the node; false when there is no such node.</summary>
    public async Task<bool> RenameAsync(string nodeId, string name, string actor, string? ip = null, CancellationToken ct = default)
    {
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, ct);
        if (node is null)
        {
            return false;
        }

        var from = node.Name;
        node.Name = name;
        AddAudit("node.rename", actor, ip, new { node_id = nodeId, from, to = name });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Revokes the node, closes its chat socket and removes the files that wait for it; the caller ends its sessions.</summary>
    public async Task<bool> RevokeAsync(string nodeId, string actor, string? ip = null, CancellationToken ct = default)
    {
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, ct);
        if (node is null || node.Status == Revoked)
        {
            return false;
        }

        node.Status = Revoked;
        AddAudit("node.revoke", actor, ip, new { node_id = nodeId, name = node.Name });
        await db.SaveChangesAsync(ct);
        chats.Revoke(nodeId);
        files.RemoveNode(nodeId);
        return true;
    }

    public async Task AuditAsync(string action, string actor, string? ip, object? details, CancellationToken ct = default)
    {
        AddAudit(action, actor, ip, details);
        await db.SaveChangesAsync(ct);
    }

    // Details are JSON objects, like the entries of AuditLog; saved together with the change they describe.
    private void AddAudit(string action, string actor, string? ip, object? details) =>
        db.Audit.Add(new AuditEntry
        {
            At = Now,
            Actor = actor,
            Ip = ip,
            Action = action,
            Details = details is null ? null : JsonSerializer.Serialize(details, AuditJson),
        });

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);
}
