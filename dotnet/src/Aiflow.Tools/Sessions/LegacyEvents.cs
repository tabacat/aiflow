namespace Aiflow.Tools.Sessions;

/// <summary>
/// Format-keyed readers for archival session logs written before <c>aiflow-events/1</c> (and for
/// <see cref="HolderCli.LegacyLog"/> mixed logs). Independent of <c>CliCatalog</c> and installed CLI plugins so old
/// transcripts always remain readable.
/// </summary>
public static class LegacyEvents
{
    /// <summary>
    /// Returns the legacy event reader for <paramref name="format"/> (a legacy format/tool key such as <c>qwen</c>,
    /// <c>antigravity</c>, <c>opencode</c>, <c>cursor</c>, <c>custom-*</c>, or <c>codex</c>).
    /// </summary>
    public static HostedEvents For(string? format, string? sessionRe = null) => format switch
    {
        "qwen" => new QwenEvents(),
        "antigravity" => new AntigravityEvents(),
        "opencode" => new OpencodeEvents(),
        "cursor" => new CursorEvents(),
        _ when format?.StartsWith("custom-", StringComparison.Ordinal) == true => new CustomEvents(sessionRe),
        _ => new CodexEvents(),
    };
}
