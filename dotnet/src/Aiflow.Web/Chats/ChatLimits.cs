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

    /// <summary>The largest file of a message; nginx passes it with <c>client_max_body_size 11m</c>.</summary>
    public const int MaxFile = 10 * 1024 * 1024;

    /// <summary>The most files of one message.</summary>
    public const int MaxFiles = 20;

    /// <summary>The longest name of a file.</summary>
    public const int MaxFileName = 255;

    /// <summary>The size of all files that wait for their nodes.</summary>
    public long MaxStored { get; set; } = 500L * 1024 * 1024;

    /// <summary>How long a file waits: from the upload, and again from the creation of its command.</summary>
    public TimeSpan FileTerm { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long a history can stay without its next part (real time).</summary>
    public TimeSpan HistoryWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The chats that one page can follow at the same time.</summary>
    public int MaxChats { get; set; } = 20;

    /// <summary>What can wait for a page that does not read; past it, the page loses its socket.</summary>
    public long MaxQueued { get; set; } = 32L * 1024 * 1024;
}
