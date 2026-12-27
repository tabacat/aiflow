using Aiflow.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Push;

/// <summary>The sign-in of a request: <see cref="Chats.ChatEndpoints.SignInOf"/>.</summary>
public sealed record PushSignIn(string User, string Name, DateTimeOffset? Ends);

/// <summary>The browsers that take notifications. A user has only his own.</summary>
public sealed class PushDevices(AiflowDbContext db, TimeProvider time, ILogger<PushDevices> logger)
{
    public const int MaxPerUser = 20;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Adds the browser. One that the user has already keeps its settings; one of another user starts again with the default
    /// ones. The user sees only the browser in front of him, so above <see cref="MaxPerUser"/> the ones that were not open for
    /// the longest time go.
    /// </summary>
    public async Task<PushDevice> AddAsync(PushSignIn signIn, string endpoint, byte[] p256dh, byte[] auth, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.PushDevices.Where(d => d.Endpoint == endpoint && d.User != signIn.User).ExecuteDeleteAsync(ct);
        var device = await db.PushDevices.FirstOrDefaultAsync(d => d.Endpoint == endpoint, ct);
        if (device is null)
        {
            var surplus = await db.PushDevices.Where(d => d.User == signIn.User).OrderByDescending(d => d.SyncedAt)
                .Skip(MaxPerUser - 1).Select(d => d.Id).ToListAsync(ct);
            await db.PushDevices.Where(d => surplus.Contains(d.Id)).ExecuteDeleteAsync(ct);
            device = new PushDevice
            {
                Id = Guid.NewGuid(),
                User = signIn.User,
                SignIn = signIn.Name,
                Endpoint = endpoint,
                P256dh = p256dh,
                Auth = auth,
                Events = [.. PushEvents.Defaults],
                CreatedAt = Now,
            };
            db.PushDevices.Add(device);
        }

        device.P256dh = p256dh;
        device.Auth = auth;
        await RefreshAsync(device, signIn, ct);
        await transaction.CommitAsync(ct);
        return device;
    }

    /// <summary>The page is open in this browser: its device goes on with the current sign-in. Null: the user has no such device.</summary>
    public async Task<PushDevice?> SyncAsync(PushSignIn signIn, string endpoint, CancellationToken ct)
    {
        var device = await db.PushDevices.FirstOrDefaultAsync(d => d.Endpoint == endpoint && d.User == signIn.User, ct);
        if (device is not null)
        {
            await RefreshAsync(device, signIn, ct);
        }

        return device;
    }

    private async Task RefreshAsync(PushDevice device, PushSignIn signIn, CancellationToken ct)
    {
        if (device.EndedNotice)
        {
            await db.PushMessages.Where(m => m.DeviceId == device.Id).ExecuteDeleteAsync(ct); // "sign in again" is out of date
        }

        device.SignIn = signIn.Name;
        device.SignInEndsAt = signIn.Ends?.UtcDateTime;
        device.EndedNotice = false;
        device.SyncedAt = Now;
        await db.SaveChangesAsync(ct);
    }

    public Task<PushDevice?> FindAsync(string user, Guid id, CancellationToken ct) =>
        db.PushDevices.FirstOrDefaultAsync(d => d.Id == id && d.User == user, ct);

    public async Task<bool> RemoveAsync(string user, Guid id, CancellationToken ct) =>
        await db.PushDevices.Where(d => d.Id == id && d.User == user).ExecuteDeleteAsync(ct) > 0;

    /// <summary>The user logs out: the devices of this sign-in get nothing more.</summary>
    public Task RemoveSignInAsync(string signIn, CancellationToken ct) =>
        db.PushDevices.Where(d => d.SignIn == signIn).ExecuteDeleteAsync(ct);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    /// <summary>
    /// The user has pressed or removed the notification of his browser: nothing changes it any more. False: the user has no such
    /// device. An ordinary message that is still in the queue shows it again, so the row stays for that one.
    /// </summary>
    public async Task<bool> GoneAsync(string user, string endpoint, string tag, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.PushDevices.Where(d => d.Endpoint == endpoint && d.User == user).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct) is not { } id)
        {
            return false;
        }

        var messages = db.PushMessages.Where(m => m.DeviceId == id && m.Tag == tag);
        var row = db.PushShown.Where(s => s.DeviceId == id && s.Tag == tag);
        await messages.Where(m => m.Quiet).ExecuteDeleteAsync(ct);
        if (await messages.AnyAsync(ct))
        {
            await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.Shown, false), ct);
        }
        else
        {
            await row.ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>The test notification is about to be sent: from now on <see cref="GoneAsync"/> knows it.</summary>
    public async Task StartTestAsync(Guid device, PushNote note, CancellationToken ct)
    {
        if (!await db.PushShown.AnyAsync(s => s.DeviceId == device && s.Tag == note.Tag, ct))
        {
            db.PushShown.Add(new PushShown
            {
                DeviceId = device,
                Tag = note.Tag,
                Title = note.Title,
                Body = note.Body,
                Url = note.Url,
                CreatedAt = Now,
            });
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>The test notification was sent: it changes after <paramref name="delay"/>, unless the user has removed it already.</summary>
    public async Task FinishTestAsync(Guid device, PushNote over, TimeSpan delay, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.PushShown.Where(s => s.DeviceId == device && s.Tag == over.Tag)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Shown, true).SetProperty(x => x.CreatedAt, Now), ct) > 0)
        {
            await db.PushMessages.Where(m => m.DeviceId == device && m.Tag == over.Tag).ExecuteDeleteAsync(ct); // of the test before
            db.PushMessages.Add(PushQueue.Message(device, over, Now, delay));
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>The test notification was not sent. The one of an earlier test can still be on the device.</summary>
    public Task DropTestAsync(Guid device, PushNote note, CancellationToken ct) =>
        db.PushShown.Where(s => s.DeviceId == device && s.Tag == note.Tag && !s.Shown).ExecuteDeleteAsync(ct);

    public Task KeepResultAsync(Guid device, PushResult result, CancellationToken ct) => KeepResultAsync(db, device, result, logger, ct);

    /// <summary>What the answer of the push service means for the device: it is gone, or its last error is new or over.</summary>
    internal static async Task KeepResultAsync(AiflowDbContext db, Guid device, PushResult result, ILogger logger, CancellationToken ct)
    {
        if (result.Outcome == PushOutcome.Gone)
        {
            await db.PushDevices.Where(d => d.Id == device).ExecuteDeleteAsync(ct);
            return;
        }

        if (result.Outcome != PushOutcome.Sent)
        {
            logger.LogWarning("A push message was dropped: {Reason}", result.Reason);
        }

        await db.PushDevices.Where(d => d.Id == device && d.LastError != result.Reason)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastError, result.Reason), ct);
    }
}
