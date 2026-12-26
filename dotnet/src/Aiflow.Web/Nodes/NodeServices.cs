using Aiflow.Server.Chats;
using Aiflow.Server.Commands;
using Aiflow.Server.Modes;
using Aiflow.Server.State;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aiflow.Server.Nodes;

public static class NodeServices
{
    /// <summary>
    /// Registers the node protocol: the server key in <paramref name="dataDir"/>, pairing codes, sessions, registry, rate
    /// limits, snapshots, commands and the cleanup service.
    /// </summary>
    public static IServiceCollection AddNodeAuth(this IServiceCollection services, string dataDir)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => ServerKey.LoadOrCreate(dataDir, sp.GetRequiredService<ILogger<ServerKey>>()));
        services.AddSingleton<PairingCodes>();
        services.AddSingleton<NodeSessions>();
        services.AddSingleton<NodeRateLimits>();
        services.AddScoped<NodeRegistry>();
        services.TryAddSingleton(new CommandTimings());
        services.TryAddSingleton(new ChatLimits());
        services.AddSingleton<ChatHub>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ChatFiles>(sp, dataDir));
        services.AddSingleton<CommandSignals>();
        services.AddScoped<CommandStore>();
        services.AddScoped<SnapshotStore>();
        // The hub mode: projects from the node snapshots, actions as commands to the nodes.
        services.AddScoped<IProjectSource, NodeProjects>();
        services.AddScoped<NodeCommands>();
        services.AddScoped<IActionTarget>(sp => sp.GetRequiredService<NodeCommands>());
        services.AddSingleton<NodeCleanupService>();
        services.AddHostedService(sp => sp.GetRequiredService<NodeCleanupService>());
        services.AddRateLimiter(NodeRateLimits.Configure);
        return services;
    }
}
