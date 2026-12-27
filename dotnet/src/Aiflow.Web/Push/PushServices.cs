namespace Aiflow.Server.Push;

public static class PushServices
{
    /// <summary>Registers the notifications: their key in <paramref name="dataDir"/>, the queue and the delivery.</summary>
    public static IServiceCollection AddPush(this IServiceCollection services, string dataDir, PushHosts hosts, string lang)
    {
        services.AddSingleton(sp => PushKey.LoadOrCreate(dataDir, sp.GetRequiredService<ILogger<PushKey>>()));
        services.AddSingleton(hosts);
        services.AddSingleton(new PushTexts(lang));
        services.AddSingleton<PushSignal>();
        services.AddSingleton(_ => PushHttp.Create());
        services.AddSingleton<PushSender>();
        services.AddScoped<PushQueue>();
        services.AddScoped<PushDevices>();
        services.AddHostedService<PushDelivery>();
        return services;
    }
}
