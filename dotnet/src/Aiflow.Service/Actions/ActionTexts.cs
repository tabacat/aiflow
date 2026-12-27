using Aiflow.Core;

namespace Aiflow.Service.Actions;

/// <summary>The helpers of the panel actions: who sent an action.</summary>
public static class ActionTexts
{
    /// <summary>The origin of a command that came through the server: <c>remote:&lt;user&gt;</c>.</summary>
    public const string RemotePrefix = "remote:";

    /// <summary>The user of the server who sent the command; null: the local panel.</summary>
    public static string? RemoteUser(string origin) =>
        origin.StartsWith(RemotePrefix, StringComparison.Ordinal) ? origin[RemotePrefix.Length..] : null;

    /// <summary>Where the action came from, for the texts of events: (Russian, English).</summary>
    public static (string Ru, string En) Source(string origin) =>
        RemoteUser(origin) is { } user ? ($"remote: {user}", $"remote: {user}") : ("из панели", "from the panel");

    /// <summary><see cref="Source"/> in the language of the interface.</summary>
    public static string By(string origin)
    {
        var (ru, en) = Source(origin);
        return Lang.L(ru, en);
    }
}
