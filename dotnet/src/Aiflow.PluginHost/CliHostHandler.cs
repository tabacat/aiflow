using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>
/// Implements <see cref="ICliHost"/> inside <c>aiflow plugin-host</c> and dispatches <c>cli.*</c> RPC calls from the
/// service to the registered <see cref="ICliIntegration"/>.
/// </summary>
public sealed class CliHostHandler : ICliHost
{
    private readonly Lock _gate = new();
    private ICliIntegration? _integration;
    private bool _started;

    public void Register(ICliIntegration integration)
    {
        ArgumentNullException.ThrowIfNull(integration);
        lock (_gate)
        {
            if (_started)
            {
                throw new PluginException(L("ICliHost.Register нужно вызывать в StartAsync", "ICliHost.Register must be called in StartAsync"));
            }

            if (_integration is not null)
            {
                throw new PluginException(L("CLI-интеграция уже зарегистрирована", "a CLI integration is already registered"));
            }

            _integration = integration;
        }
    }

    public void Started()
    {
        lock (_gate)
        {
            _started = true;
            if (_integration is null)
            {
                throw new PluginLoadException(L("у плагина право «cli», но в StartAsync не вызван ICliHost.Register",
                    "the plugin has right \"cli\", but StartAsync did not call ICliHost.Register"));
            }
        }
    }

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject args, CancellationToken cancellation)
    {
        ICliIntegration integration;
        lock (_gate)
        {
            integration = _integration ?? throw new PluginCallException(PluginCallException.Failed, "CLI integration is not registered");
        }

        try
        {
            return method switch
            {
                "cli.detect" => PluginJson.Of(await integration.DetectAsync(PluginJson.To<CliDetectRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.models" => PluginJson.Of(await integration.ModelsAsync(PluginJson.To<CliModelsRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.login" => PluginJson.Of(await integration.LoginAsync(PluginJson.To<CliLoginRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.prepare_session" => PluginJson.Of(await integration.PrepareSessionAsync(PluginJson.To<CliSessionRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.prepare_review" => PluginJson.Of(await integration.PrepareReviewAsync(PluginJson.To<CliReviewRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.cleanup_session" => await CleanupAsync(integration, args, cancellation).ConfigureAwait(false),
                "cli.hook_in" => PluginJson.Of(await integration.HookInAsync(PluginJson.To<CliHookInRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.hook_out" => PluginJson.Of(await integration.HookOutAsync(PluginJson.To<CliHookOutRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.harness_status" => PluginJson.Of(await integration.HarnessStatusAsync(PluginJson.To<CliHarnessRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.harness_install" => PluginJson.Of(await integration.HarnessInstallAsync(PluginJson.To<CliHarnessActionRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.harness_update" => PluginJson.Of(await integration.HarnessUpdateAsync(PluginJson.To<CliHarnessActionRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.mcp_install" => PluginJson.Of(await integration.McpInstallAsync(PluginJson.To<CliMcpInstallRequest>(args), cancellation).ConfigureAwait(false)),
                "cli.subscription" => await integration.SubscriptionAsync(PluginJson.To<CliSubscriptionRequest>(args), cancellation).ConfigureAwait(false) is { } sub
                    ? PluginJson.Of(sub)
                    : null,
                "cli.limits" => await integration.LimitsAsync(PluginJson.To<CliLimitsRequest>(args), cancellation).ConfigureAwait(false) is { } lim
                    ? PluginJson.Of(lim)
                    : null,
                "cli.check_launch" => PluginJson.Of(await integration.CheckLaunchAsync(PluginJson.To<CliLaunchCheckRequest>(args), cancellation).ConfigureAwait(false)),
                _ => throw new PluginCallException(PluginCallException.Failed, $"unknown CLI method: {method}"),
            };
        }
        catch (PluginCallException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // plugin errors are returned over RPC as failed calls
        catch (Exception e)
#pragma warning restore CA1031
        {
            throw new PluginCallException(PluginCallException.Failed, PluginLoadException.TextOf(e));
        }
    }

    private static async Task<JsonNode?> CleanupAsync(ICliIntegration integration, JsonObject args, CancellationToken cancellation)
    {
        await integration.CleanupSessionAsync(PluginJson.To<CliCleanupRequest>(args), cancellation).ConfigureAwait(false);
        return null;
    }
}
