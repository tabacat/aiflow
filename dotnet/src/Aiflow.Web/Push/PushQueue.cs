using Aiflow.Core;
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
    /// A notification that is not needed any more is changed after so long: the task can wait again at once. It is longer than
    /// one try to send a message, so by then it is known whether the notification was shown.
    /// </summary>
    public static readonly TimeSpan QuietDelay = TimeSpan.FromSeconds(30);

    private sealed record News(SnapshotEvent Event, string Group, SnapshotProject Project);

    /// <summary>
    /// Marks the events of the snapshot as seen and queues a message for each new one; also a quiet message for each
    /// notification whose task no longer waits for the user. True when there is a message. It runs in the transaction that
    /// stores the snapshot, so an event is neither lost nor sent twice. Marks are kept without devices too: else the first one
    /// would get everything old.
    /// </summary>
    public async Task<bool> AddAsync(string nodeId, ParsedSnapshot snapshot, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var marks = await db.PushMarks.Where(m => m.NodeId == nodeId).ToDictionaryAsync(m => m.Project, StringComparer.Ordinal, ct);
        var news = new List<News>();
        var projects = snapshot.Projects.DistinctBy(p => p.Key, StringComparer.Ordinal).ToList();
        foreach (var project in projects)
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
                    news.Add(new News(e, group, project));
                }
            }
        }

        var shown = await db.PushShown.Where(s => s.NodeId == nodeId).ToDictionaryAsync(s => (s.DeviceId, s.Tag), ct);
        var queued = false;
        if (news.Count > 0 || shown.Count > 0)
        {
            var devices = await db.PushDevices.AsNoTracking()
                .Where(d => !d.EndedNotice && (d.SignInEndsAt == null || d.SignInEndsAt > now.UtcDateTime))
                .ToListAsync(ct);
            var replaced = new HashSet<PushShown>();
            foreach (var one in news)
            {
                queued |= await AddMessagesAsync(nodeId, one, devices, shown, replaced, now.UtcDateTime, ct);
            }

            db.PushShown.RemoveRange(replaced);
            queued |= await FollowAsync(projects, [.. shown.Values.Except(replaced)], [.. devices.Select(d => d.Id)], now.UtcDateTime, ct);
        }

        await db.SaveChangesAsync(ct);
        return queued;
    }

    /// <summary>A message that is sent as soon as possible, or after <paramref name="delay"/>.</summary>
    public static PushMessage Message(Guid device, PushNote note, DateTime now, TimeSpan delay = default) => new()
    {
        DeviceId = device,
        Payload = note.Payload,
        Topic = note.Topic,
        Tag = note.Tag,
        Quiet = note.Quiet,
        ExpiresAt = now + Lifetime,
        NextAttemptAt = now + delay,
    };

    /// <summary>
    /// The messages of one event. Where the device gets one, the row of its notification follows: it has the new texts, or it is
    /// in <paramref name="replaced"/>, when the new notification waits for nothing.
    /// </summary>
    private async Task<bool> AddMessagesAsync(
        string nodeId, News news, List<PushDevice> devices, Dictionary<(Guid Device, string Tag), PushShown> shown,
        HashSet<PushShown> replaced, DateTime now, CancellationToken ct)
    {
        var (e, group, project) = news;
        var key = nodeId + "/" + project.Key;
        var task = e.Task is { } id ? project.Tasks.GetValueOrDefault(id) : null;
        var note = texts.Event(e, group, key, project.Name, task);
        var follows = PushTexts.IsOfTask(e) && PushEvents.Defaults.Contains(group) && !IsClosed(task);
        var queued = false;
        foreach (var device in devices.Where(d => d.Events.Contains(group) && d.Projects?.Contains(key) != false))
        {
            db.PushMessages.Add(Message(device.Id, note, now));
            queued = true;
            await db.PushMessages.Where(m => m.DeviceId == device.Id && m.Tag == note.Tag && m.Quiet).ExecuteDeleteAsync(ct);
            var row = shown.GetValueOrDefault((device.Id, note.Tag));
            if (!follows)
            {
                if (row is not null)
                {
                    replaced.Add(row);
                }

                continue;
            }

            if (row is null)
            {
                row = new PushShown { DeviceId = device.Id, Tag = note.Tag, Title = note.Title, Body = note.Body, Url = note.Url };
                shown[(device.Id, note.Tag)] = row;
                db.PushShown.Add(row);
            }

            // `Shown` stays: until the new notification comes, the older one is still on the device
            replaced.Remove(row);
            (row.NodeId, row.Project, row.Task) = (nodeId, project.Key, e.Task);
            (row.Title, row.Body, row.Url) = (note.Title, note.Body, note.Url);
            (row.Waited, row.CreatedAt) = (project.Waiting.Contains(e.Task!), now);
        }

        return queued;
    }

    /// <summary>
    /// Looks at the tasks of the notifications. One that no longer waits for the user, or is closed: what was not sent is
    /// dropped, and a quiet message changes what is on the device. One that waits again takes that message back.
    /// </summary>
    private async Task<bool> FollowAsync(
        List<SnapshotProject> projects, List<PushShown> rows, HashSet<Guid> devices, DateTime now, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return false;
        }

        var quiet = (await db.PushMessages.AsNoTracking().Where(m => m.Quiet).Select(m => new { m.DeviceId, m.Tag }).ToListAsync(ct))
            .Select(m => (m.DeviceId, m.Tag)).ToHashSet();
        var queued = false;
        foreach (var row in rows)
        {
            // a project that could not be read, or a task that is not in the snapshot, says nothing about the notification
            if (projects.Find(p => p.Key == row.Project) is not { Failed: false } project || !project.Tasks.TryGetValue(row.Task!, out var task))
            {
                continue;
            }

            var waiting = quiet.Contains((row.DeviceId, row.Tag));
            if (project.Waiting.Contains(row.Task!) && !IsClosed(task))
            {
                row.Waited = true;
                if (waiting)
                {
                    await db.PushMessages.Where(m => m.DeviceId == row.DeviceId && m.Tag == row.Tag && m.Quiet).ExecuteDeleteAsync(ct);
                }
            }
            else if ((row.Waited || IsClosed(task)) && !waiting && devices.Contains(row.DeviceId))
            {
                // One that is being sent now is dropped too, and `Shown` comes when the push service has taken it. So the quiet
                // message always goes into the queue, and the delivery drops it when nothing was shown.
                await db.PushMessages.Where(m => m.DeviceId == row.DeviceId && m.Tag == row.Tag).ExecuteDeleteAsync(ct);
                db.PushMessages.Add(Message(row.DeviceId, texts.NotNeeded(row), now, QuietDelay));
                queued = true;
            }
        }

        return queued;
    }

    private static bool IsClosed(SnapshotTask? task) => task?.State is { } state && TaskStates.Terminal.Contains(state);
}
