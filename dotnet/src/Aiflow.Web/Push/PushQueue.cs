using Aiflow.Server.Data;
using Aiflow.Server.State;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Push;

/// <summary>Wakes <see cref="PushDelivery"/>: there are new messages, or a device is free again.</summary>
public sealed class PushSignal
{
    private TaskCompletionSource _next = New();

    /// <summary>Completes on the next <see cref="Wake"/>. Take it before the database check, so that nothing is missed.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void Wake() => Interlocked.Exchange(ref _next, New()).TrySetResult();

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Turns the news of a snapshot into messages for the devices that want them.</summary>
public sealed class PushQueue(AiflowDbContext db, PushTexts texts, TimeProvider time)
{
    /// <summary>A push service and this server keep a message for so long.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Marks the events of the snapshot as seen and queues a message for each new one; true when there is one. It runs in the
    /// transaction that stores the snapshot, so an event is neither lost nor sent twice. Marks are kept without devices too:
    /// else the first one would get everything old.
    /// </summary>
    public async Task<bool> AddAsync(string nodeId, ParsedSnapshot snapshot, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var marks = await db.PushMarks.Where(m => m.NodeId == nodeId).ToDictionaryAsync(m => m.Project, StringComparer.Ordinal, ct);
        var news = new List<(SnapshotEvent Event, string Group, string Project, string Name)>();
        foreach (var project in snapshot.Projects.DistinctBy(p => p.Key, StringComparer.Ordinal))
        {
            var known = marks.GetValueOrDefault(project.Key);
            var (mark, fresh) = PushEvents.Look(known?.Events, project, snapshot.Now ?? now);
            if (mark is not null && known is not null)
            {
                known.Events = mark;
            }
            else if (mark is not null)
            {
                db.PushMarks.Add(new PushMark { NodeId = nodeId, Project = project.Key, Events = mark });
            }

            foreach (var e in fresh)
            {
                if (PushEvents.GroupOf(e.Kind) is { } group)
                {
                    news.Add((e, group, nodeId + "/" + project.Key, project.Name));
                }
            }
        }

        var queued = news.Count > 0 && await AddMessagesAsync(news, now.UtcDateTime, ct);
        await db.SaveChangesAsync(ct);
        return queued;
    }

    /// <summary>A message that is sent as soon as possible, or after <paramref name="delay"/>.</summary>
    public static PushMessage Message(Guid device, PushNote note, DateTime now, TimeSpan delay = default) => new()
    {
        DeviceId = device,
        Payload = note.Payload,
        Topic = note.Topic,
        ExpiresAt = now + Lifetime,
        NextAttemptAt = now + delay,
    };

    private async Task<bool> AddMessagesAsync(
        List<(SnapshotEvent Event, string Group, string Project, string Name)> news, DateTime now, CancellationToken ct)
    {
        var devices = await db.PushDevices.AsNoTracking()
            .Where(d => !d.EndedNotice && (d.SignInEndsAt == null || d.SignInEndsAt > now))
            .ToListAsync(ct);
        var queued = false;
        foreach (var (e, group, project, name) in news)
        {
            var note = texts.Event(e, group, project, name);
            foreach (var device in devices.Where(d => d.Events.Contains(group) && d.Projects?.Contains(project) != false))
            {
                db.PushMessages.Add(Message(device.Id, note, now));
                queued = true;
            }
        }

        return queued;
    }
}
