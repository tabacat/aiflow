using System.Text.Json.Nodes;

namespace Aiflow.Plugin.Cli;

/// <summary>Request to detect whether a CLI is installed and signed in.</summary>
public sealed record CliDetectRequest
{
    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }

    /// <summary>Working folder context, if any.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>Path to the aiflow home directory, if any.</summary>
    public string? Home { get; init; }
}

/// <summary>Result of CLI detection.</summary>
public sealed record CliDetectResult
{
    /// <summary>Whether the CLI binary is installed and reachable.</summary>
    public bool Installed { get; init; }

    /// <summary>Whether the CLI has valid credentials / login.</summary>
    public bool SignedIn { get; init; }

    /// <summary>Detected CLI version string.</summary>
    public string? Version { get; init; }

    /// <summary>Resolved executable path.</summary>
    public string? Executable { get; init; }

    /// <summary>Signed-in account identifier, if known.</summary>
    public string? Account { get; init; }

    /// <summary>Subscription plan name, if known.</summary>
    public string? Plan { get; init; }

    /// <summary>Diagnostic error or hint when not installed or not signed in.</summary>
    public string? Error { get; init; }

    /// <summary>Models discovered during detection, if any.</summary>
    public IReadOnlyList<string>? Models { get; init; }

    /// <summary>Default model suggested by the CLI, if any.</summary>
    public string? DefaultModel { get; init; }

    /// <summary>Additional key-value details for doctor / status output.</summary>
    public IReadOnlyDictionary<string, string>? Details { get; init; }
}

/// <summary>Request to list models available to the CLI.</summary>
public sealed record CliModelsRequest
{
    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }

    /// <summary>Working folder context for per-project model discovery, if any.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>True to bypass any cached model list.</summary>
    public bool Refresh { get; init; }
}

/// <summary>Metadata for one model exposed by a CLI.</summary>
public sealed record CliModelInfo
{
    /// <summary>Model identifier passed to the CLI.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Human-readable model name.</summary>
    public string? Name { get; init; }

    /// <summary>Context window size in tokens, if known.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>Supported effort levels for this model, if restricted.</summary>
    public IReadOnlyList<string>? Efforts { get; init; }

    /// <summary>Default effort level for this model.</summary>
    public string? DefaultEffort { get; init; }
}

/// <summary>Result of listing CLI models.</summary>
public sealed record CliModelsResult
{
    /// <summary>Available models.</summary>
    public IReadOnlyList<CliModelInfo> Models { get; init; } = [];

    /// <summary>Default model identifier, if any.</summary>
    public string? DefaultModel { get; init; }

    /// <summary>Error message if model discovery failed.</summary>
    public string? Error { get; init; }
}

/// <summary>Request to initiate CLI login.</summary>
public sealed record CliLoginRequest
{
    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }
}

/// <summary>Result of CLI login request.</summary>
public sealed record CliLoginResult
{
    /// <summary>Whether login succeeded or started.</summary>
    public bool Ok { get; init; }

    /// <summary>Browser URL for device/OAuth login, if any.</summary>
    public string? Url { get; init; }

    /// <summary>One-time device code, if any.</summary>
    public string? Code { get; init; }

    /// <summary>Human-readable status message.</summary>
    public string? Message { get; init; }

    /// <summary>Error message if login failed.</summary>
    public string? Error { get; init; }

    /// <summary>Command for the user to run interactively, if applicable.</summary>
    public IReadOnlyList<string>? Command { get; init; }
}

/// <summary>An MCP server specification passed to a CLI session.</summary>
public sealed record CliMcpServer
{
    /// <summary>Logical server name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Executable command.</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>Command arguments.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Environment variables for the MCP server process.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Optional tool call timeout in seconds.</summary>
    public int? TimeoutSeconds { get; init; }
}

/// <summary>Request to prepare a hosted agent session.</summary>
public sealed record CliSessionRequest
{
    /// <summary>Unique aiflow session identifier.</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>Working directory (worktree or project folder).</summary>
    public string WorkFolder { get; init; } = string.Empty;

    /// <summary>Session role (planner, worker, reviewer, chat, agent, coordinator).</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>Requested model ID, or null for CLI default.</summary>
    public string? Model { get; init; }

    /// <summary>Requested effort level, or null for CLI default.</summary>
    public string? Effort { get; init; }

    /// <summary>Agent name/profile, if any.</summary>
    public string? Agent { get; init; }

    /// <summary>Requested access level (<c>read</c> or <c>write</c>).</summary>
    public string? Access { get; init; }

    /// <summary>Requested permission mode (<c>default</c>, <c>acceptEdits</c>, <c>plan</c>, <c>bypassPermissions</c>, <c>auto</c>).</summary>
    public string? PermissionMode { get; init; }

    /// <summary>System prompt or instructions appended/supplied to the CLI.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Initial preface text prepended to the first prompt.</summary>
    public string? Preface { get; init; }

    /// <summary>Directory for temporary prompt files.</summary>
    public string? PromptDir { get; init; }

    /// <summary>Session job directory for temporary artifacts.</summary>
    public string? JobDir { get; init; }

    /// <summary>Path to the current <c>aiflow</c> executable.</summary>
    public string? AiflowExe { get; init; }

    /// <summary>Full command argv to invoke the current <c>aiflow</c> (for example <c>[dotnet, Aiflow.dll]</c> or <c>[aiflow]</c>).</summary>
    public IReadOnlyList<string>? AiflowArgv { get; init; }

    /// <summary>User-configured CLI executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }

    /// <summary>Idle timeout in minutes.</summary>
    public int? IdleMinutes { get; init; }

    /// <summary>Whether safe <c>aiflow</c> CLI commands should be auto-approved.</summary>
    public bool AutoApproveAiflow { get; init; }

    /// <summary>MCP servers to attach to the session.</summary>
    public IReadOnlyList<CliMcpServer>? McpServers { get; init; }

    /// <summary>Additional readable/writable directories.</summary>
    public IReadOnlyList<string>? AdditionalDirs { get; init; }

    /// <summary>Explicitly allowed tool names.</summary>
    public IReadOnlyList<string>? AllowedTools { get; init; }

    /// <summary>Explicitly disallowed tool names.</summary>
    public IReadOnlyList<string>? DisallowedTools { get; init; }

    /// <summary>Extra environment variables to pass to the session.</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnv { get; init; }

    /// <summary>Existing thread ID when resuming a session.</summary>
    public string? ThreadId { get; init; }

    /// <summary>Path to the aiflow home directory, if any.</summary>
    public string? Home { get; init; }

    /// <summary>Path to the <c>aiflow-holder</c> executable, if resolved.</summary>
    public string? HolderExe { get; init; }

    /// <summary>Session-specific context window compaction threshold in tokens, if set.</summary>
    public long? Window { get; init; }

    /// <summary>Default context window compaction threshold in tokens, if set.</summary>
    public long? WindowDefault { get; init; }

    /// <summary>Prompt cache TTL setting (for example <c>5m</c> or <c>1h</c>), if configured.</summary>
    public string? CacheTtl { get; init; }

    /// <summary>Optional plugin-specific configuration object.</summary>
    public JsonObject? Extra { get; init; }
}

/// <summary>Request to prepare a review run.</summary>
public sealed record CliReviewRequest
{
    /// <summary>Unique aiflow session identifier for the review run, if any.</summary>
    public string? SessionId { get; init; }

    /// <summary>Working directory for the review.</summary>
    public string WorkFolder { get; init; } = string.Empty;

    /// <summary>Requested model ID, or null for CLI default.</summary>
    public string? Model { get; init; }

    /// <summary>Requested effort level, or null for CLI default.</summary>
    public string? Effort { get; init; }

    /// <summary>Agent name/profile, if any.</summary>
    public string? Agent { get; init; }

    /// <summary>System prompt or instructions.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Preface text.</summary>
    public string? Preface { get; init; }

    /// <summary>Directory for temporary prompt files.</summary>
    public string? PromptDir { get; init; }

    /// <summary>Job directory for temporary artifacts.</summary>
    public string? JobDir { get; init; }

    /// <summary>Path to the current <c>aiflow</c> executable.</summary>
    public string? AiflowExe { get; init; }

    /// <summary>Full command argv to invoke the current <c>aiflow</c> (for example <c>[dotnet, Aiflow.dll]</c> or <c>[aiflow]</c>).</summary>
    public IReadOnlyList<string>? AiflowArgv { get; init; }

    /// <summary>User-configured CLI executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }

    /// <summary>MCP servers to attach to the review session.</summary>
    public IReadOnlyList<CliMcpServer>? McpServers { get; init; }

    /// <summary>Additional readable directories for the review session.</summary>
    public IReadOnlyList<string>? AdditionalDirs { get; init; }

    /// <summary>Extra environment variables.</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnv { get; init; }

    /// <summary>Path to the <c>aiflow-holder</c> executable, if resolved.</summary>
    public string? HolderExe { get; init; }

    /// <summary>User-configured environment variables for the review session.</summary>
    public IReadOnlyDictionary<string, string>? UserEnv { get; init; }

    /// <summary>Prompt cache TTL setting (for example <c>5m</c> or <c>1h</c>), if configured.</summary>
    public string? CacheTtl { get; init; }

    /// <summary>Optional plugin-specific configuration object.</summary>
    public JsonObject? Extra { get; init; }
}

/// <summary>Declarative regex advice rule for standard ACP sessions.</summary>
public sealed record CliAcpAdvice
{
    /// <summary>Regular expression matched against ACP error text.</summary>
    public string Pattern { get; init; } = string.Empty;

    /// <summary>Actionable message shown to the user when <see cref="Pattern"/> matches.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>Declarative ACP options passed to <c>aiflow-holder</c> under <c>launch.acp</c>.</summary>
public sealed record CliAcpLaunch
{
    /// <summary>Preferred ACP authentication method ID, or null to skip auth.</summary>
    public string? AuthMethod { get; init; }

    /// <summary>Display name for the ACP agent in holder diagnostics.</summary>
    public string? Name { get; init; }

    /// <summary>Hint shown when ACP authentication is required.</summary>
    public string? LoginHint { get; init; }

    /// <summary>Whether the holder should apply mode/model/effort settings via ACP session configuration.</summary>
    public bool ApplySettings { get; init; }

    /// <summary>Whether the ACP server accepts mid-turn steering prompts.</summary>
    public bool Steers { get; init; }

    /// <summary>Whether the ACP server supports <c>session/resume</c> instead of <c>session/load</c>.</summary>
    public bool Resumes { get; init; }

    /// <summary>Fallback mode lists keyed by requested mode name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ModeFallbacks { get; init; }

    /// <summary>Effort aliases keyed by canonical effort name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? EffortAliases { get; init; }

    /// <summary>Whether model IDs embed an effort suffix that should be split.</summary>
    public bool SplitEffortSuffix { get; init; }

    /// <summary>Character count threshold above which prompts are offloaded to a file in <c>prompt_dir</c>.</summary>
    public int? PromptFileThreshold { get; init; }

    /// <summary>Regex advice rules appended to matching ACP error messages.</summary>
    public IReadOnlyList<CliAcpAdvice>? Advice { get; init; }
}

/// <summary>Launch specification returned by <see cref="ICliIntegration.PrepareSessionAsync"/> and <see cref="ICliIntegration.PrepareReviewAsync"/>.</summary>
public sealed record CliLaunchResult
{
    /// <summary>Harness type: <c>acp</c>, <c>adapter</c>, or <c>oneshot</c>.</summary>
    public string Harness { get; init; } = "adapter";

    /// <summary>Command line for <c>harness == "acp"</c> or <c>"oneshot"</c>.</summary>
    public IReadOnlyList<string>? ServeArgv { get; init; }

    /// <summary>Command line for <c>harness == "adapter"</c> (speaks <c>aiflow-adapter/1</c> on stdio).</summary>
    public IReadOnlyList<string>? AdapterArgv { get; init; }

    /// <summary>Declarative ACP options when <see cref="Harness"/> is <c>acp</c>.</summary>
    public CliAcpLaunch? Acp { get; init; }

    /// <summary>Opaque adapter configuration object passed to the adapter in <c>open</c>.</summary>
    public JsonObject? AdapterConfig { get; init; }

    /// <summary>Environment variables to set when starting the session process.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Relative paths inside the worktree that should be excluded from git staging/diff.</summary>
    public IReadOnlyList<string>? ExcludePaths { get; init; }

    /// <summary>Preface text prepended to the first turn.</summary>
    public string? Preface { get; init; }

    /// <summary>ACP mode or session mode name.</summary>
    public string? Mode { get; init; }

    /// <summary>Effective model identifier.</summary>
    public string? Model { get; init; }

    /// <summary>Effective effort level.</summary>
    public string? Effort { get; init; }

    /// <summary>Effective agent profile name.</summary>
    public string? Agent { get; init; }

    /// <summary>CLI version recorded on the session.</summary>
    public string? Version { get; init; }

    /// <summary>Idle timeout in minutes.</summary>
    public int? IdleMinutes { get; init; }

    /// <summary>Prompt directory for file-offloaded prompts.</summary>
    public string? PromptDir { get; init; }

    /// <summary>MCP servers to pass through to ACP.</summary>
    public IReadOnlyList<CliMcpServer>? McpServers { get; init; }

    /// <summary>Non-null error message if the session cannot be launched.</summary>
    public string? Error { get; init; }
}

/// <summary>Request to clean up session resources.</summary>
public sealed record CliCleanupRequest
{
    /// <summary>Session identifier.</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>Worktree or project folder.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>Session job directory.</summary>
    public string? JobDir { get; init; }
}

/// <summary>Request to translate an incoming CLI-native hook payload.</summary>
public sealed record CliHookInRequest
{
    /// <summary>Hook event name passed on the command line.</summary>
    public string Event { get; init; } = string.Empty;

    /// <summary>Raw JSON payload from stdin.</summary>
    public string PayloadJson { get; init; } = "{}";

    /// <summary>Working folder, if known.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>Session identifier, if known.</summary>
    public string? SessionId { get; init; }

    /// <summary>True when invoked via <c>--plugin</c> (manual CLI plugin hook).</summary>
    public bool Plugin { get; init; }
}

/// <summary>Result of translating an incoming CLI hook payload.</summary>
public sealed record CliHookInResult
{
    /// <summary>Canonical aiflow hook event name.</summary>
    public string? CanonicalEvent { get; init; }

    /// <summary>Canonical aiflow hook JSON payload.</summary>
    public string? CanonicalJson { get; init; }

    /// <summary>If true, bypass aiflow hook logic and exit cleanly.</summary>
    public bool PassThrough { get; init; }

    /// <summary>Optional direct stdout output when short-circuiting.</summary>
    public string? DirectOutputJson { get; init; }

    /// <summary>Optional exit code when short-circuiting.</summary>
    public int? ExitCode { get; init; }
}

/// <summary>Request to translate a canonical aiflow hook decision into CLI-native output.</summary>
public sealed record CliHookOutRequest
{
    /// <summary>Original CLI hook event name.</summary>
    public string Event { get; init; } = string.Empty;

    /// <summary>Canonical hook output JSON produced by aiflow.</summary>
    public string CanonicalResultJson { get; init; } = "{}";

    /// <summary>Working folder, if known.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>Session identifier, if known.</summary>
    public string? SessionId { get; init; }

    /// <summary>True when invoked via <c>--plugin</c> (manual CLI plugin hook).</summary>
    public bool Plugin { get; init; }
}

/// <summary>CLI-native hook output.</summary>
public sealed record CliHookOutResult
{
    /// <summary>JSON or text written to stdout.</summary>
    public string? OutputJson { get; init; }

    /// <summary>Process exit code.</summary>
    public int ExitCode { get; init; }
}

/// <summary>Request to query harness status.</summary>
public sealed record CliHarnessRequest
{
    /// <summary>Harness identifier declared in <c>plugin.json</c>.</summary>
    public string HarnessId { get; init; } = string.Empty;

    /// <summary>Optional scope (<c>user</c> or <c>project</c>).</summary>
    public string? Scope { get; init; }

    /// <summary>Optional project folder.</summary>
    public string? ProjectFolder { get; init; }
}

/// <summary>Status of an installed or installable CLI harness.</summary>
public sealed record CliHarnessStatus
{
    /// <summary>Harness identifier.</summary>
    public string HarnessId { get; init; } = string.Empty;

    /// <summary>Whether the harness is installed.</summary>
    public bool Installed { get; init; }

    /// <summary>Whether the installed harness matches the current plugin assets.</summary>
    public bool UpToDate { get; init; }

    /// <summary>Installed harness version, if tracked.</summary>
    public string? InstalledVersion { get; init; }

    /// <summary>Available harness version.</summary>
    public string? AvailableVersion { get; init; }

    /// <summary>Filesystem path where the harness is installed.</summary>
    public string? Path { get; init; }

    /// <summary>Human-readable status detail.</summary>
    public string? Detail { get; init; }

    /// <summary>Error message, if status check failed.</summary>
    public string? Error { get; init; }
}

/// <summary>Request to install or update a harness.</summary>
public sealed record CliHarnessActionRequest
{
    /// <summary>Harness identifier.</summary>
    public string HarnessId { get; init; } = string.Empty;

    /// <summary>Scope (<c>user</c> or <c>project</c>).</summary>
    public string? Scope { get; init; }

    /// <summary>Project folder when scope is <c>project</c>.</summary>
    public string? ProjectFolder { get; init; }

    /// <summary>Path to the current <c>aiflow</c> executable.</summary>
    public string? AiflowExe { get; init; }

    /// <summary>Full command argv to invoke the current <c>aiflow</c>.</summary>
    public IReadOnlyList<string>? AiflowArgv { get; init; }

    /// <summary>Shared aiflow assets directory (skills, agents, AIFLOW.md).</summary>
    public string? SharedAssetsDir { get; init; }
}

/// <summary>Request to install or configure an MCP server entry for this CLI.</summary>
public sealed record CliMcpInstallRequest
{
    /// <summary>Target harness or companion app identifier.</summary>
    public string? Target { get; init; }

    /// <summary>Path to the current <c>aiflow</c> executable.</summary>
    public string? AiflowExe { get; init; }

    /// <summary>Full command argv to invoke the current <c>aiflow</c>.</summary>
    public IReadOnlyList<string>? AiflowArgv { get; init; }

    /// <summary>Optional project folder.</summary>
    public string? ProjectFolder { get; init; }
}

/// <summary>Outcome of a harness or MCP install/update operation.</summary>
public sealed record CliHarnessActionResult
{
    /// <summary>Whether the operation succeeded.</summary>
    public bool Ok { get; init; }

    /// <summary>Whether the operation made changes on disk (defaults to <see cref="Ok"/> when null).</summary>
    public bool? Changed { get; init; }

    /// <summary>Installed/updated path, if applicable.</summary>
    public string? Path { get; init; }

    /// <summary>Human-readable summary message.</summary>
    public string? Message { get; init; }

    /// <summary>Optional manual follow-up commands or instructions for the user.</summary>
    public IReadOnlyList<string>? Manual { get; init; }

    /// <summary>Error message on failure.</summary>
    public string? Error { get; init; }
}

/// <summary>Request to read subscription info.</summary>
public sealed record CliSubscriptionRequest
{
    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }
}

/// <summary>Subscription / plan details for a CLI.</summary>
public sealed record CliSubscriptionResult
{
    /// <summary>Plan identifier or display name.</summary>
    public string? Plan { get; init; }

    /// <summary>Account identifier.</summary>
    public string? Account { get; init; }

    /// <summary>Whether the user is authenticated.</summary>
    public bool Active { get; init; }
}

/// <summary>Request to fetch current rate-limit windows.</summary>
public sealed record CliLimitsRequest
{
    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }

    /// <summary>Working folder context, if any.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>Path to the aiflow home directory, if any.</summary>
    public string? Home { get; init; }

    /// <summary>Whether polling the provider's remote usage API is enabled.</summary>
    public bool PollApi { get; init; }
}

/// <summary>One rate-limit window returned by a CLI plugin.</summary>
public sealed record CliLimitWindow
{
    /// <summary>Canonical window key (for example <c>five_hour</c>, <c>week</c>, <c>day</c>).</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>Optional localized or display label.</summary>
    public string? Label { get; init; }

    /// <summary>Utilization percentage (0–100).</summary>
    public double UsedPercent { get; init; }

    /// <summary>ISO-8601 UTC timestamp when the window resets, if known.</summary>
    public string? ResetsAt { get; init; }

    /// <summary>Window duration in minutes, if known.</summary>
    public int? DurationMinutes { get; init; }

    /// <summary>True when the window has not started yet (idle).</summary>
    public bool NotStarted { get; init; }
}

/// <summary>Current usage limits returned by a CLI plugin.</summary>
public sealed record CliLimitsResult
{
    /// <summary>Provider identifier matching <c>cli.limits.provider</c>.</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>State: <c>ok</c>, <c>no_login</c>, <c>no_limits</c>, or <c>unavailable</c>.</summary>
    public string State { get; init; } = "unavailable";

    /// <summary>Plan name, if known.</summary>
    public string? Plan { get; init; }

    /// <summary>Account identifier, if known.</summary>
    public string? AccountId { get; init; }

    /// <summary>User identifier, if known.</summary>
    public string? UserId { get; init; }

    /// <summary>Rate-limit windows.</summary>
    public IReadOnlyList<CliLimitWindow> Windows { get; init; } = [];

    /// <summary>Diagnostic error when <see cref="State"/> is <c>unavailable</c>.</summary>
    public string? Error { get; init; }

    /// <summary>Optional localized note shown to the user.</summary>
    public string? Note { get; init; }

    /// <summary>True when <see cref="Windows"/> is the complete set of windows for this plan.</summary>
    public bool Complete { get; init; }

    /// <summary>Additional quota-group providers returned alongside the primary provider.</summary>
    public IReadOnlyList<CliLimitsResult>? AdditionalProviders { get; init; }

    /// <summary>Optional machine-readable source identifier (for example <c>claude_api</c>, <c>codex_app_server</c>).</summary>
    public string? Source { get; init; }

    /// <summary>Optional display label for the data source.</summary>
    public string? SourceLabel { get; init; }

    /// <summary>Optional ISO-8601 UTC timestamp when the limits were fetched.</summary>
    public string? FetchedAt { get; init; }
}

/// <summary>Request to check whether a CLI session can be launched in a folder.</summary>
public sealed record CliLaunchCheckRequest
{
    /// <summary>Working folder to validate (for example folder trust).</summary>
    public string? WorkFolder { get; init; }

    /// <summary>True when checking a fixed-launch session (such as a reviewer).</summary>
    public bool FixedLaunch { get; init; }

    /// <summary>User-configured executable override, if any.</summary>
    public string? ExecutableOverride { get; init; }
}

/// <summary>Result of checking whether a CLI session can be launched.</summary>
public sealed record CliLaunchCheckResult
{
    /// <summary>True when the session can be launched.</summary>
    public bool Ok { get; init; } = true;

    /// <summary>Whether the working folder is trusted by the CLI, when applicable.</summary>
    public bool? Trusted { get; init; }

    /// <summary>Actionable error message when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    /// <summary>Machine-readable error code (for example <c>untrusted</c>).</summary>
    public string? Code { get; init; }
}
