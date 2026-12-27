namespace Aiflow.Server.Data;

public class Node
{
    public required string Id { get; set; }

    public required string Name { get; set; }

    public required string PublicKey { get; set; }

    /// <summary>approved | outdated | revoked</summary>
    public required string Status { get; set; }

    public DateTime CreatedAt { get; set; }

    public string? ApprovedBy { get; set; }

    public DateTime? ApprovedAt { get; set; }

    public DateTime? LastSeenAt { get; set; }

    public string? PluginVersion { get; set; }
}

public class Snapshot
{
    public required string NodeId { get; set; }

    public Node? Node { get; set; }

    public long Seq { get; set; }

    public required string Json { get; set; }

    public DateTime ReceivedAt { get; set; }
}

public class Command
{
    public Guid Id { get; set; }

    public required string NodeId { get; set; }

    public Node? Node { get; set; }

    public required string Project { get; set; }

    public required string Action { get; set; }

    public string? Payload { get; set; }

    /// <summary>queued | delivered | done | failed | expired</summary>
    public required string Status { get; set; }

    public required string IssuedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? DeliveredAt { get; set; }

    public string? Result { get; set; }
}

/// <summary>The events of a project that the server has seen, so that each one is news only once.</summary>
public class PushMark
{
    public required string NodeId { get; set; }

    public Node? Node { get; set; }

    /// <summary>The key of the snapshot, without the node.</summary>
    public required string Project { get; set; }

    /// <summary>Their hashes, the oldest first.</summary>
    public required List<string> Events { get; set; }
}

/// <summary>A browser that takes notifications.</summary>
public class PushDevice
{
    public Guid Id { get; set; }

    public required string User { get; set; }

    /// <summary>The sign-in whose end pauses the device.</summary>
    public required string SignIn { get; set; }

    public DateTime? SignInEndsAt { get; set; }

    /// <summary>The device got its last notification: the sign-in has ended.</summary>
    public bool EndedNotice { get; set; }

    /// <summary>The address at the push service. Who knows it and the keys can write to the device: never logged.</summary>
    public required string Endpoint { get; set; }

    public required byte[] P256dh { get; set; }

    public required byte[] Auth { get; set; }

    /// <summary>The groups of events (<see cref="Push.PushEvents.Groups"/>).</summary>
    public required List<string> Events { get; set; }

    /// <summary>The projects as <c>&lt;node_id&gt;/&lt;project_key&gt;</c>; null: all, also later ones.</summary>
    public List<string>? Projects { get; set; }

    public string? LastError { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The page was last open in this browser.</summary>
    public DateTime SyncedAt { get; set; }
}

/// <summary>A notification that waits. A row that is sent, refused or out of date is deleted.</summary>
public class PushMessage
{
    public long Id { get; set; }

    public Guid DeviceId { get; set; }

    public PushDevice? Device { get; set; }

    public required string Payload { get; set; }

    public required string Topic { get; set; }

    /// <summary>The notification of the device that it shows or changes.</summary>
    public required string Tag { get; set; }

    /// <summary>It changes a notification without a sound (<see cref="PushShown"/>).</summary>
    public bool Quiet { get; set; }

    public DateTime ExpiresAt { get; set; }

    public int Attempts { get; set; }

    public DateTime NextAttemptAt { get; set; }
}

/// <summary>
/// A notification of a task that is on a device or on the way to it. When the task no longer waits for the user, it is changed
/// once without a sound (<see cref="Push.PushQueue"/>).
/// </summary>
public class PushShown
{
    public Guid DeviceId { get; set; }

    public PushDevice? Device { get; set; }

    public required string Tag { get; set; }

    /// <summary>Null, like <see cref="Project"/> and <see cref="Task"/>: the test notification.</summary>
    public string? NodeId { get; set; }

    /// <summary>The key of the snapshot, without the node.</summary>
    public string? Project { get; set; }

    public string? Task { get; set; }

    public required string Title { get; set; }

    public required string Body { get; set; }

    public required string Url { get; set; }

    /// <summary>The push service took a notification with this tag, and the user has not removed it.</summary>
    public bool Shown { get; set; }

    /// <summary>The task has waited for the user since the notification.</summary>
    public bool Waited { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class AuditEntry
{
    public long Id { get; set; }

    public DateTime At { get; set; }

    public required string Actor { get; set; }

    public string? Ip { get; set; }

    public required string Action { get; set; }

    public string? Details { get; set; }
}
