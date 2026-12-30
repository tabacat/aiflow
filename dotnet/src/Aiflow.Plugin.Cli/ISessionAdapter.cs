using System.Text.Json.Nodes;

namespace Aiflow.Plugin.Cli;

/// <summary>
/// A detached session adapter executed by <c>aiflow cli-adapter --folder &lt;verDir&gt; --entry &lt;dll&gt;</c>
/// speaking <c>aiflow-adapter/1</c> over stdio with <c>aiflow-holder</c>.
/// A plugin assembly that provides a pure-C# detached adapter exposes one public non-abstract class implementing
/// <see cref="ISessionAdapter"/> with a parameterless constructor.
/// </summary>
public interface ISessionAdapter : IAsyncDisposable
{
    /// <summary>Opens or resumes a session thread and returns its metadata.</summary>
    Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken);

    /// <summary>Sends or steers a user message into the session; returns <c>sent</c> or <c>queued</c>.</summary>
    Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken);

    /// <summary>Interrupts the active turn.</summary>
    Task InterruptAsync(CancellationToken cancellationToken);

    /// <summary>Delivers a user answer to a pending permission or question prompt.</summary>
    Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken);

    /// <summary>Compacts the session context, if supported.</summary>
    Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken) => Task.FromResult<AdapterCompacted?>(null);

    /// <summary>Rewinds the session to an earlier turn reference, if supported.</summary>
    Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken) => Task.FromResult<AdapterRewound?>(null);

    /// <summary>Queries current context usage breakdown, if supported.</summary>
    Task<JsonObject?> ContextUsageAsync(CancellationToken cancellationToken) => Task.FromResult<JsonObject?>(null);

    /// <summary>Gracefully closes the underlying CLI server or transport.</summary>
    Task CloseAsync(CancellationToken cancellationToken);
}

/// <summary>Callbacks from an <see cref="ISessionAdapter"/> back to <c>aiflow-holder</c>.</summary>
public interface IAdapterSink
{
    /// <summary>Signals that the adapter started a turn.</summary>
    void TurnStarted(string? turnRef = null);

    /// <summary>Emits an <c>aiflow-events/1</c> part event (text, reasoning, tool, plan, usage, system).</summary>
    void Part(JsonObject partEvent);

    /// <summary>Emits a permission or question prompt waiting for a reply.</summary>
    void Asked(JsonObject ask);

    /// <summary>Signals that a pending prompt was answered (for example auto-approved or answered externally).</summary>
    void Answered(string askId, string reply);

    /// <summary>Signals that the active turn ended.</summary>
    void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null);

    /// <summary>Signals that the active turn ended with explicit tri-state usage-limit classification (API 1.8).</summary>
    void TurnEnded(string reason, string? error, long? at, JsonObject? limit, bool limitKnown, string? turnRef = null) =>
        TurnEnded(reason, error, at, limit, turnRef);

    /// <summary>Notifies the holder whether the adapter is waiting on background tasks (API 1.8).</summary>
    void SetWaiting(bool value) { }

    /// <summary>Persists a partial patch into <c>session.adapter_state</c>.</summary>
    void State(JsonObject patch);

    /// <summary>Signals that a queued or steered message was delivered to the model.</summary>
    void Delivered(string text, string source);

    /// <summary>Asks the holder whether a queued mid-turn message can be steered right now.</summary>
    Task<bool> FreeAsync(CancellationToken cancellationToken = default);

    /// <summary>Signals that the underlying transport is reconnecting after an error.</summary>
    void Reconnecting(string error);

    /// <summary>Asks the holder whether an event with <paramref name="eventId"/> has already been logged.</summary>
    Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default);
}

/// <summary>Parameters for <see cref="ISessionAdapter.OpenAsync"/>.</summary>
public sealed record AdapterOpenRequest
{
    /// <summary>Existing thread ID to resume, or null to start a new thread.</summary>
    public string? ThreadId { get; init; }

    /// <summary>Working directory for the session.</summary>
    public string Cwd { get; init; } = string.Empty;

    /// <summary>Opaque adapter configuration from <see cref="CliLaunchResult.AdapterConfig"/>.</summary>
    public JsonObject? Config { get; init; }

    /// <summary>Persisted adapter state from previous runs of this session.</summary>
    public JsonObject? AdapterState { get; init; }

    /// <summary>Environment variables configured for this session.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Full launch object from the session record.</summary>
    public JsonObject? Launch { get; init; }

    /// <summary>Current turn number in the event log when opening or resuming the session (API 1.8).</summary>
    public int? Turn { get; init; }
}

/// <summary>Metadata returned by <see cref="ISessionAdapter.OpenAsync"/>.</summary>
public sealed record AdapterOpened
{
    /// <summary>Opened or resumed thread identifier.</summary>
    public string ThreadId { get; init; } = string.Empty;

    /// <summary>Mid-turn delivery mode: null (after tools), <c>reported</c>, or <c>never</c>.</summary>
    public string? MidTurn { get; init; }

    /// <summary>Whether <see cref="ISessionAdapter.CompactAsync"/> is supported.</summary>
    public bool SupportsCompact { get; init; }

    /// <summary>Whether <see cref="ISessionAdapter.RewindAsync"/> is supported.</summary>
    public bool SupportsRewind { get; init; }

    /// <summary>Whether <see cref="ISessionAdapter.ContextUsageAsync"/> is supported.</summary>
    public bool SupportsContextUsage { get; init; }

    /// <summary>Optional current turn reference for rewind.</summary>
    public string? TurnRef { get; init; }
}

/// <summary>Parameters for <see cref="ISessionAdapter.SendAsync"/>.</summary>
public sealed record AdapterSendRequest
{
    /// <summary>Message text to send.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>True when a turn is already active.</summary>
    public bool Busy { get; init; }

    /// <summary>Message source (<c>user</c>, <c>system</c>, <c>steer</c>, etc.).</summary>
    public string Source { get; init; } = "user";
}

/// <summary>Parameters for <see cref="ISessionAdapter.ReplyAsync"/>.</summary>
public sealed record AdapterReplyRequest
{
    /// <summary>Prompt identifier.</summary>
    public string AskId { get; init; } = string.Empty;

    /// <summary>Prompt kind (<c>permission</c> or <c>question</c>).</summary>
    public string AskKind { get; init; } = "permission";

    /// <summary>Reply value (string or string array JSON node).</summary>
    public JsonNode? Reply { get; init; }

    /// <summary>Optional free-form text accompanying the reply.</summary>
    public string? Text { get; init; }

    /// <summary>Full ask object for adapters that need prompt context.</summary>
    public JsonObject? Ask { get; init; }
}

/// <summary>Result of <see cref="ISessionAdapter.CompactAsync"/>.</summary>
public sealed record AdapterCompacted
{
    /// <summary>Estimated context tokens remaining after compaction, if known.</summary>
    public int? After { get; init; }

    /// <summary>True when this CLI version does not support compaction (marks <c>compact_missing</c> in the holder).</summary>
    public bool Unsupported { get; init; }
}

/// <summary>Parameters for <see cref="ISessionAdapter.RewindAsync"/>.</summary>
public sealed record AdapterRewindRequest
{
    /// <summary>Current thread identifier.</summary>
    public string ThreadId { get; init; } = string.Empty;

    /// <summary>Turn reference to rewind to.</summary>
    public string Ref { get; init; } = string.Empty;
}

/// <summary>Result of <see cref="ISessionAdapter.RewindAsync"/>.</summary>
public sealed record AdapterRewound
{
    /// <summary>Thread identifier after rewind (may be a forked thread).</summary>
    public string ThreadId { get; init; } = string.Empty;

    /// <summary>True if the rewind succeeded.</summary>
    public bool Rewound { get; init; }

    /// <summary>Optional explanation when <see cref="Rewound"/> is false.</summary>
    public string? Error { get; init; }

    /// <summary>Optional adapter state patch produced by the rewind.</summary>
    public JsonObject? State { get; init; }
}
