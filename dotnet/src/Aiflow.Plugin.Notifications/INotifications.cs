namespace Aiflow.Plugin.Notifications;

/// <summary>Notifications on the desktop of the user (the right <c>notifications</c>).</summary>
public interface INotifications
{
    /// <summary>
    /// Shows a notification without sound within seconds, under the name of the plugin. When the user turned notifications
    /// off, nothing is shown and the call does not fail. More than 5 in a minute or 30 in an hour throw
    /// <c>PluginLimitException</c>; an empty text or an unknown project or task throws <c>PluginException</c>.
    /// </summary>
    Task ShowAsync(Notification notification, CancellationToken cancellationToken = default);
}

/// <summary>A notification. The user sees <c>Title: Text</c>, shortened to about 120 characters.</summary>
public sealed record Notification
{
    /// <summary>What it is about.</summary>
    public required string Title { get; init; }

    /// <summary>What happened.</summary>
    public required string Text { get; init; }

    /// <summary>The id of the project it is about: the notification switch of this project counts.</summary>
    public string? Project { get; init; }

    /// <summary>The id of a task of <see cref="Project"/>: a click opens it. Without a task a click opens the panel.</summary>
    public string? Task { get; init; }
}
