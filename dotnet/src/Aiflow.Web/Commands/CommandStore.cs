using System.Text.Json;
using Aiflow.Server.Chats;
using Aiflow.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Commands;

public enum ResultOutcome
{
    /// <summary>No such command for this node.</summary>
    NotFound,

    /// <summary>The result is stored and the command is final now.</summary>
    Stored,

    /// <summary>The command was already final; nothing changed.</summary>
    Ignored,
}

/// <summary>
/// Commands in the database: creation, delivery, results and expiry, each with its audit entry in the same
/// transaction. State changes are conditional updates, so parallel requests never apply one change twice.
/// </summary>
public sealed class CommandStore(AiflowDbContext db, TimeProvider time, CommandTimings timings, ChatFiles files)
{
    public const string Queued = "queued";

    public const string Delivered = "delivered";

    public const string Done = "done";

    public const string Failed = "failed";

    public const string Expired = "expired";

    /// <summary>The largest number of commands in one answer of <c>POST /node/v2/commands/poll</c>.</summary>
    public const int MaxBatch = 20;

    public const string ServerActor = "server";

    private const string ChatPrefix = "session_";

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// An action of a chat: its value can have the text of the user. The value is erased when the command is final, and
    /// the command is deleted after <see cref="CommandTimings.ChatRetention"/>.
    /// </summary>
    public static bool IsChat(string action) => action.StartsWith(ChatPrefix, StringComparison.Ordinal);

    public async Task<Command> CreateAsync(
        Guid id, string nodeId, string projectKey, string action, string? task, JsonElement? value, bool later,
        string actor, string? ip, CancellationToken ct = default)
    {
        var now = Now;
        var command = new Command
        {
            Id = id,
            NodeId = nodeId,
            Project = projectKey,
            Action = action,
            Payload = CommandDtos.Serialize(new CommandDtos.Payload(task, value, later)),
            Status = Queued,
            IssuedBy = actor,
            CreatedAt = now,
            ExpiresAt = now + timings.Lifetime,
        };
        db.Commands.Add(command);
        AddAudit("command.issue", actor, ip, new { command = id, node_id = nodeId, project = projectKey, action, task });
        await db.SaveChangesAsync(ct);
        return command;
    }

    /// <summary>
    /// Marks the deliverable commands of the node <c>delivered</c> and returns them, oldest first: queued ones and
    /// delivered ones without a result for <see cref="CommandTimings.Redelivery"/>. Expired ones never go out.
    /// </summary>
    public async Task<IReadOnlyList<Command>> DeliverAsync(string nodeId, CancellationToken ct = default)
    {
        await ExpireOverdueAsync(nodeId: nodeId, ct: ct);

        var now = Now;
        var cutoff = now - timings.Redelivery;
        var candidates = await Deliverable(nodeId, now, cutoff)
            .OrderBy(c => c.CreatedAt)
            .Take(MaxBatch)
            .ToListAsync(ct);

        var delivered = new List<Command>();
        foreach (var command in candidates)
        {
            var id = command.Id;
            var changed = await Deliverable(nodeId, now, cutoff)
                .Where(c => c.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, Delivered).SetProperty(c => c.DeliveredAt, now), ct);
            if (changed == 1)
            {
                command.Status = Delivered;
                command.DeliveredAt = now;
                delivered.Add(command);
            }
        }

        return delivered;
    }

    /// <summary>
    /// Stores the first result of a command of this node. <c>ok: false</c> with <c>error: "expired"</c> means the
    /// node let it expire. A result for a command the server already expired goes only to the audit log.
    /// </summary>
    public async Task<ResultOutcome> StoreResultAsync(
        string nodeId, Guid id, bool ok, JsonElement? data, string? error, string? ip, CancellationToken ct = default)
    {
        if (await db.Commands.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.NodeId == nodeId, ct) is not { } command)
        {
            return ResultOutcome.NotFound;
        }

        await ExpireOverdueAsync(commandId: id, ct: ct);

        var status = ok ? Done : error == Expired ? Expired : Failed;
        var result = CommandDtos.Serialize(new CommandDtos.Result(ok, data, error));
        var actor = "node:" + nodeId;
        var payload = CommandDtos.FinalPayload(command);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Commands
            .Where(c => c.Id == id && (c.Status == Queued || c.Status == Delivered))
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Status, status).SetProperty(c => c.Result, result).SetProperty(c => c.Payload, payload), ct);
        if (changed == 1)
        {
            AddAudit("command.result", actor, ip, new { command = id, ok, error });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            RemoveFiles(command);
            return ResultOutcome.Stored;
        }

        var current = await db.Commands.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new { c.Status, c.Result })
            .FirstAsync(ct);
        if (current is { Status: Expired, Result: null })
        {
            AddAudit("command.result", actor, ip, new { command = id, ok, error, late = true });
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return ResultOutcome.Ignored;
    }

    /// <summary>The command, with its expiry applied first.</summary>
    public async Task<Command?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await ExpireOverdueAsync(commandId: id, ct: ct);
        return await db.Commands.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
    }

    /// <summary>
    /// The only way a command becomes <c>expired</c> on the server: queued or delivered past its lifetime.
    /// Each command gets exactly one <c>command.expired</c> entry, whichever path expires it first.
    /// </summary>
    public async Task<int> ExpireOverdueAsync(string? nodeId = null, Guid? commandId = null, CancellationToken ct = default)
    {
        var now = Now;
        var query = Overdue(now);
        if (nodeId is not null)
        {
            query = query.Where(c => c.NodeId == nodeId);
        }

        if (commandId is { } single)
        {
            query = query.Where(c => c.Id == single);
        }

        var overdue = await query.ToListAsync(ct);
        var count = 0;
        foreach (var command in overdue)
        {
            var id = command.Id;
            var payload = CommandDtos.FinalPayload(command);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var changed = await Overdue(now).Where(c => c.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, Expired).SetProperty(c => c.Payload, payload), ct);
            if (changed == 1)
            {
                AddAudit("command.expired", ServerActor, null, new { command = id });
                await db.SaveChangesAsync(ct);
                count++;
            }

            await transaction.CommitAsync(ct);
            if (changed == 1)
            {
                RemoveFiles(command);
            }
        }

        return count;
    }

    // after the commit: until then the node can still ask for the files
    private void RemoveFiles(Command command) => files.Remove(command.NodeId, command.Project, CommandDtos.FileIds(command));

    /// <summary>
    /// Expires overdue commands and deletes final ones older than <see cref="CommandTimings.Retention"/>, those of the
    /// chats older than <see cref="CommandTimings.ChatRetention"/>.
    /// </summary>
    public async Task<(int Expired, int Deleted)> CleanupAsync(CancellationToken ct = default)
    {
        var expired = await ExpireOverdueAsync(ct: ct);
        var cutoff = Now - timings.Retention;
        var chatCutoff = Now - timings.ChatRetention;
        var deleted = await db.Commands
            .Where(c => (c.Status == Done || c.Status == Failed || c.Status == Expired)
                && (c.CreatedAt <= cutoff || (c.CreatedAt <= chatCutoff && c.Action.StartsWith(ChatPrefix))))
            .ExecuteDeleteAsync(ct);
        return (expired, deleted);
    }

    private IQueryable<Command> Deliverable(string nodeId, DateTime now, DateTime cutoff) =>
        db.Commands.AsNoTracking().Where(c =>
            c.NodeId == nodeId
            && c.ExpiresAt > now
            && (c.Status == Queued || (c.Status == Delivered && c.DeliveredAt <= cutoff)));

    private IQueryable<Command> Overdue(DateTime now) =>
        db.Commands.AsNoTracking().Where(c => (c.Status == Queued || c.Status == Delivered) && c.ExpiresAt <= now);

    private void AddAudit(string action, string actor, string? ip, object? details) =>
        db.Audit.Add(new AuditEntry
        {
            At = Now,
            Actor = actor,
            Ip = ip,
            Action = action,
            Details = details is null ? null : JsonSerializer.Serialize(details, AuditJson),
        });
}
