using System.Text.Json.Nodes;
using Aiflow.Server.Chats;
using Aiflow.Server.Commands;
using Aiflow.Server.Data;
using Aiflow.Server.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Modes;

/// <summary>
/// The projects of the hub: those of every approved node with a snapshot, keyed <c>&lt;node_id&gt;/&lt;project_key&gt;</c>,
/// each with its <c>node</c> object (<c>live</c>: the node has its chat socket; <c>groups</c>: its projects can be grouped).
/// Nodes go by name, then by id. The top of the state gets <c>node_limits</c>, the usage limits of each node that sends them,
/// and <c>project_groups</c>, the groups of all nodes.
/// </summary>
public sealed class NodeProjects(AiflowDbContext db, TimeProvider time, CommandTimings timings, ChatHub chats) : IProjectSource
{
    public async Task<IReadOnlyList<JsonObject>> ProjectsAsync(CancellationToken ct) => (await StateAsync(ct)).Projects;

    public async Task<(IReadOnlyList<JsonObject> Projects, JsonObject Top)> StateAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rows = await db.Snapshots.AsNoTracking()
            .Where(s => s.Node!.Status == NodeRegistry.Approved)
            .Select(s => new { s.NodeId, s.Json, s.ReceivedAt, s.Node!.Name, s.Node.LastSeenAt, s.Node.PluginVersion })
            .ToListAsync(ct);

        var projects = new List<JsonObject>();
        var limits = new JsonArray();
        var groups = new JsonArray();
        foreach (var row in rows.OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.NodeId, StringComparer.Ordinal))
        {
            var lastSeen = row.LastSeenAt is { } seen ? DateTime.SpecifyKind(seen, DateTimeKind.Utc) : (DateTime?)null;
            var node = new JsonObject
            {
                ["id"] = row.NodeId,
                ["name"] = row.Name,
                ["online"] = lastSeen is { } at && now.UtcDateTime - at <= timings.OnlineWindow,
                ["live"] = chats.IsLive(row.NodeId),
                ["last_seen"] = lastSeen is { } last ? CommandDtos.Time(last) : null,
                ["plugin_version"] = row.PluginVersion,
                ["snapshot_at"] = CommandDtos.Time(row.ReceivedAt),
            };

            if (JsonNode.Parse(row.Json) is not JsonObject snapshot || snapshot["projects"] is not JsonArray items)
            {
                continue;
            }

            if (snapshot["project_groups"] is JsonArray own)
            {
                node["groups"] = true;
                CommandDtos.PrefixGroups(own, row.NodeId);
                foreach (var group in own.OfType<JsonObject>())
                {
                    groups.Add(group.DeepClone());
                }
            }

            var first = projects.Count;
            var list = items.ToList();
            items.Clear();
            foreach (var item in list)
            {
                if (item is JsonObject project && project["key"]?.GetValue<string>() is { } key)
                {
                    project["key"] = row.NodeId + "/" + key;
                    project["node"] = node.DeepClone();
                    projects.Add(project);
                }
            }

            if (snapshot["limits"] is JsonObject told)
            {
                limits.Add(new JsonObject
                {
                    ["node"] = new JsonObject { ["id"] = row.NodeId, ["name"] = row.Name, ["online"] = node["online"]!.DeepClone() },
                    ["project"] = projects.Count > first ? projects[first]["key"]!.DeepClone() : null,
                    ["received_at"] = CommandDtos.Time(row.ReceivedAt),
                    ["limits"] = told.DeepClone(),
                });
            }
        }

        return (projects, new JsonObject { ["node_limits"] = limits, ["project_groups"] = groups });
    }
}
