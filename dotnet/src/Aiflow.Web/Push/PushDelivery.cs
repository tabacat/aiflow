using Aiflow.Server.Commands;
using Aiflow.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Push;

/// <summary>
/// Sends the queued messages: one at a time to a device, in their order, to at most <see cref="AtOnce"/> devices together, so
/// that a push service that hangs holds up only its own devices. It also ends the devices whose sign-in has ended.
/// </summary>
public sealed class PushDelivery(
    IServiceScopeFactory scopes, PushSender sender, PushSignal signal, PushTexts texts, TimeProvider time, ILogger<PushDelivery> logger)
    : BackgroundService
{
    public const int AtOnce = 4;

    /// <summary>A device whose page has not been open for so long is forgotten.</summary>
    public static readonly TimeSpan DeviceLifetime = TimeSpan.FromDays(60);

    /// <summary>A notification that is older stays on the device as it is.</summary>
    public static readonly TimeSpan ShownLifetime = TimeSpan.FromDays(30);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ShortestWait = TimeSpan.FromSeconds(1);

    /// <summary>The end of a sign-in and of a device is looked for at least so often.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan AfterError = TimeSpan.FromSeconds(5);

    private readonly Dictionary<Guid, Task> _running = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var woken = signal.Next;
                var wait = AfterError;
                try
                {
                    wait = await StartDueAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "The push queue could not be read");
                }

                await CommandSignals.WaitAsync(woken, wait, stoppingToken);
            }
        }
        finally
        {
            Task[] running;
            lock (_running)
            {
                running = [.. _running.Values];
            }

            await Task.WhenAll(running);
        }
    }

    /// <summary>Starts what is due and returns how long there is nothing more to do.</summary>
    private async Task<TimeSpan> StartDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AiflowDbContext>();
        var oldest = now - DeviceLifetime;
        await db.PushMessages.Where(m => m.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.PushDevices.Where(d => d.SyncedAt <= oldest).ExecuteDeleteAsync(ct);
        var forgotten = now - ShownLifetime;
        await db.PushShown.Where(s => s.CreatedAt <= forgotten).ExecuteDeleteAsync(ct);
        await EndSignInsAsync(db, now, ct);

        var waiting = await db.PushMessages.AsNoTracking().OrderBy(m => m.Id)
            .Select(m => new { m.DeviceId, m.Attempts, m.NextAttemptAt })
            .ToListAsync(ct);
        var next = now + LongestWait;
        foreach (var device in waiting.GroupBy(m => m.DeviceId))
        {
            // a message that waits for its next try holds back the later ones: they would come in another order
            var at = device.Where(m => m.Attempts > 0).Select(m => (DateTime?)m.NextAttemptAt).FirstOrDefault() ?? device.Min(m => m.NextAttemptAt);
            if (at > now)
            {
                next = at < next ? at : next;
                continue;
            }

            lock (_running)
            {
                // the end of one of them wakes this loop again
                if (_running.Count < AtOnce && !_running.ContainsKey(device.Key))
                {
                    _running[device.Key] = Task.Run(() => SendNextAsync(device.Key, ct), CancellationToken.None);
                }
            }
        }

        return next - now > ShortestWait ? next - now : ShortestWait;
    }

    /// <summary>The last notification of a device says that its sign-in has ended; what still waits for it is dropped.</summary>
    private async Task EndSignInsAsync(AiflowDbContext db, DateTime now, CancellationToken ct)
    {
        if (!await db.PushDevices.AnyAsync(d => !d.EndedNotice && d.SignInEndsAt <= now, ct))
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var device in await db.PushDevices.Where(d => !d.EndedNotice && d.SignInEndsAt <= now).ToListAsync(ct))
        {
            await db.PushMessages.Where(m => m.DeviceId == device.Id).ExecuteDeleteAsync(ct);
            db.PushMessages.Add(PushQueue.Message(device.Id, texts.SignInEnded(), now));
            device.EndedNotice = true;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task SendNextAsync(Guid id, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AiflowDbContext>();
            var now = time.GetUtcNow().UtcDateTime;
            var device = await db.PushDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
            var message = await db.PushMessages.AsNoTracking().Where(m => m.DeviceId == id && m.NextAttemptAt <= now)
                .OrderBy(m => m.Id).FirstOrDefaultAsync(ct);
            if (message is { Quiet: true } && !await db.PushShown.AnyAsync(s => s.DeviceId == id && s.Tag == message.Tag && s.Shown, ct))
            {
                await RemoveAsync(db, message, sent: false, ct); // nothing to change: it would come as a new notification
            }
            else if (device is not null && message is not null)
            {
                await KeepAsync(db, message, await sender.SendAsync(device, message, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // the server stops: the message is still in the queue
        }
#pragma warning disable CA1031 // nobody waits for this task, and one device must not stop the others
        catch (Exception e)
#pragma warning restore CA1031
        {
            logger.LogError(e, "A push message was not sent");
            await Task.Delay(AfterError, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            lock (_running)
            {
                _running.Remove(id);
            }

            signal.Wake();
        }
    }

    private async Task KeepAsync(AiflowDbContext db, PushMessage message, PushResult result, CancellationToken ct)
    {
        if (result.Outcome == PushOutcome.Retry)
        {
            logger.LogDebug("A push message waits for its next try: {Reason}", result.Reason);
            var delay = result.After ?? FirstRetry * Math.Pow(2, Math.Min(message.Attempts, 10));
            delay = result.After is null && delay > LastRetry ? LastRetry : delay < ShortestWait ? ShortestWait : delay;
            // a wait longer than its life: it expires first
            var next = delay > PushQueue.Lifetime ? message.ExpiresAt : time.GetUtcNow().UtcDateTime + delay;
            await db.PushMessages.Where(m => m.Id == message.Id).ExecuteUpdateAsync(
                s => s.SetProperty(m => m.Attempts, m => m.Attempts + 1).SetProperty(m => m.NextAttemptAt, next), ct);
            return;
        }

        await RemoveAsync(db, message, result.Outcome == PushOutcome.Sent, ct);
        await PushDevices.KeepResultAsync(db, message.DeviceId, result, logger, ct);
    }

    /// <summary>The message is done. The row of its notification follows: it is on the device now, or it is changed for good.</summary>
    private static async Task RemoveAsync(AiflowDbContext db, PushMessage message, bool sent, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var queued = await db.PushMessages.Where(m => m.Id == message.Id).ExecuteDeleteAsync(ct) > 0;
        var row = db.PushShown.Where(s => s.DeviceId == message.DeviceId && s.Tag == message.Tag);
        if (!message.Quiet && sent)
        {
            await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.Shown, true), ct);
        }
        else if (message.Quiet && queued) // else the task waits again or has a new event: the row is about that
        {
            await row.ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }
}
