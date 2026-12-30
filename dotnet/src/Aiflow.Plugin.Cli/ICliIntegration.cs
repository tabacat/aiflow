namespace Aiflow.Plugin.Cli;

/// <summary>
/// Runtime integration for one agent CLI. Implement the methods corresponding to the capabilities declared in
/// <c>plugin.json</c> under <c>cli</c>; optional methods have default no-op / unsupported implementations.
/// </summary>
public interface ICliIntegration
{
    /// <summary>Checks whether the CLI is installed, signed in, and what version/account it reports.</summary>
    Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken);

    /// <summary>Returns the models available for this CLI.</summary>
    Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliModelsResult());

    /// <summary>Starts or describes an interactive login flow for this CLI.</summary>
    Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliLoginResult { Ok = false, Error = "login is not supported by this CLI plugin" });

    /// <summary>Prepares launch arguments, environment, and adapter/ACP config for a hosted session.</summary>
    Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliLaunchResult { Error = "sessions are not supported by this CLI plugin" });

    /// <summary>Prepares launch arguments for a review run (holder or oneshot).</summary>
    Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliLaunchResult { Error = "reviews are not supported by this CLI plugin" });

    /// <summary>Cleans up temporary files or state created for a session.</summary>
    Task CleanupSessionAsync(CliCleanupRequest request, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Translates an incoming CLI-native hook payload into a canonical aiflow hook event.</summary>
    Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHookInResult { PassThrough = true });

    /// <summary>Translates a canonical aiflow hook decision back into CLI-native hook output.</summary>
    Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHookOutResult { ExitCode = 0 });

    /// <summary>Checks the installation status of a harness declared by this plugin.</summary>
    Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false });

    /// <summary>Installs a harness declared by this plugin.</summary>
    Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "harness install is not supported by this CLI plugin" });

    /// <summary>Updates a harness declared by this plugin.</summary>
    Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "harness update is not supported by this CLI plugin" });

    /// <summary>Installs or updates the aiflow MCP server configuration for this CLI or companion app.</summary>
    Task<CliHarnessActionResult> McpInstallAsync(CliMcpInstallRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "MCP install is not supported by this CLI plugin" });

    /// <summary>Reads subscription or plan information for this CLI, if available.</summary>
    Task<CliSubscriptionResult?> SubscriptionAsync(CliSubscriptionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<CliSubscriptionResult?>(null);

    /// <summary>Reads current usage limits / rate-limit windows for this CLI, if available.</summary>
    Task<CliLimitsResult?> LimitsAsync(CliLimitsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<CliLimitsResult?>(null);

    /// <summary>Checks whether a session can be launched in the requested folder (API 1.8).</summary>
    Task<CliLaunchCheckResult> CheckLaunchAsync(CliLaunchCheckRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliLaunchCheckResult { Ok = true });
}
