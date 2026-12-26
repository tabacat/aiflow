using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;

namespace Aiflow.Service.Actions;

/// <summary>
/// Which sessions a user of the server can read and write: those of a project that is open to the server. A session
/// belongs to a project when the <c>root</c> of its record is the folder of the project; a session of the home folder
/// belongs to none.
/// </summary>
internal static class SessionAccess
{
    /// <summary>The session <paramref name="sid"/> is one of the project in <paramref name="root"/>.</summary>
    public static bool Owns(string root, string sid, string? home = null) =>
        HostedSessions.ToolOf(sid) is not null && HostedSessions.Read(sid, home) is { } record && Owns(root, record);

    /// <inheritdoc cref="Owns(string, string, string?)"/>
    public static bool Owns(string root, JsonObject record) =>
        JsonRead.AsString(record["root"]) is { Length: > 0 } own && RealPath.Same(own, root);

    /// <summary>
    /// The project <paramref name="key"/> when the server can have its session <paramref name="sid"/> now, else null:
    /// chats through the server are off, no such project, not initialized, closed to the server, or not its session.
    /// </summary>
    public static Store? Find(IEnumerable<KeyValuePair<string, Store>> stores, string key, string sid) =>
        GlobalSettings.Read().RemoteChats
        && stores.FirstOrDefault(s => s.Key == key).Value is { Initialized: true } store
        && !RemoteState.Hidden(store)
        && Owns(store.Root, sid)
            ? store
            : null;
}
