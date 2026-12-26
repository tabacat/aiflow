namespace Aiflow.Server.Chats;

/// <summary>Limits of the chat channel; one singleton on the hub, tests replace the values.</summary>
public sealed class ChatLimits
{
    /// <summary>The longest message between a node and the hub.</summary>
    public const int MaxNodeMessage = 16 * 1024 * 1024;

    /// <summary>The longest message of a page.</summary>
    public const int MaxPageMessage = 64 * 1024;

    /// <summary>The largest history of a session. The node stops sending after it, and the hub answers with an error.</summary>
    public const long MaxHistory = 64L * 1024 * 1024;

    /// <summary>How long a history can stay without its next part (real time).</summary>
    public TimeSpan HistoryWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The chats that one page can follow at the same time.</summary>
    public int MaxChats { get; set; } = 20;

    /// <summary>What can wait for a page that does not read; past it, the page loses its socket.</summary>
    public long MaxQueued { get; set; } = 32L * 1024 * 1024;
}
