using Aiflow.Server.Chats;
using Aiflow.Server.Commands;

namespace Aiflow.Server.Nodes;

/// <summary>
/// Every 5 minutes: drops expired pairing codes, sessions and chat files, expires overdue commands and deletes final commands older
/// than 7 days (those of the chats after 15 minutes).
/// </summary>
public sealed class NodeCleanupService(
    IServiceScopeFactory scopes,
    PairingCodes codes,
    NodeSessions sessions,
    NodeRateLimits limits,
    ChatFiles files,
    TimeProvider time,
    ILogger<NodeCleanupService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Node cleanup failed");
            }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        codes.Purge();
        sessions.Purge();
        limits.Purge();
        files.Purge();
        await using var scope = scopes.CreateAsyncScope();
        var (expired, deleted) = await scope.ServiceProvider.GetRequiredService<CommandStore>().CleanupAsync(ct);
        if (expired > 0 || deleted > 0)
        {
            logger.LogInformation("Command cleanup: {Expired} expired, {Deleted} old final commands deleted", expired, deleted);
        }
    }
}
