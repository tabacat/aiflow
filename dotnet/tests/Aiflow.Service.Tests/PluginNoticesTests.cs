using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Notifications;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The notifications of a plugin.</summary>
public sealed class PluginNoticesTests : PluginQueueCase
{
    private readonly PluginNotices _notices;

    public PluginNoticesTests() => _notices = new PluginNotices(Access, Home, Clock);

    private void Show(string title = "Board", string text = "A new idea", string? project = null, string? task = null, string plugin = "acme") =>
        _notices.Show(plugin, "Acme Board", new Notification { Title = title, Text = text, Project = project, Task = task });

    [Fact]
    public void The_title_names_the_plugin_and_its_own_title_goes_into_the_text()
    {
        Show("aiflow", "The plan\nis approved");

        var toast = Assert.Single(Toasts.Items);
        Assert.Equal(("aiflow · Acme Board", "aiflow: The plan is approved", "http://127.0.0.1:8765/", false),
            (toast.Title, toast.Text, toast.Link, toast.Loud));
        Assert.Empty(toast.Actions);

        Show(text: new string('x', 5000));
        Assert.True(Toasts.Items[1].Text.Length < 300);
    }

    [Fact]
    public void A_click_opens_the_named_task()
    {
        Add("a");

        Show(project: First.Id, task: "a");

        Assert.Contains("open=a", Assert.Single(Toasts.Items).Link, StringComparison.Ordinal);
        Assert.Throws<PluginCallException>(() => Show(project: First.Id, task: "nope"));
        Assert.Throws<PluginCallException>(() => Show(project: "nope"));
        Assert.Throws<PluginCallException>(() => Show(task: "a"));
        Assert.Throws<PluginCallException>(() => Show(title: " "));
        Assert.Single(Toasts.Items);
    }

    [Fact]
    public void The_switch_of_the_user_turns_them_off_without_an_error()
    {
        Store.SetConfig("desktop_notify", false);
        for (var i = 0; i < 10; i++)
        {
            Show(project: First.Id);
        }

        Assert.Empty(Toasts.Items);
        Show(); // of no project: the defaults
        Assert.Single(Toasts.Items);

        AiflowJson.Write(Path.Combine(Home, "config.json"), new JsonObject { ["desktop_notify"] = false });
        Show();
        Assert.Single(Toasts.Items);
    }

    [Fact]
    public void Not_more_than_five_in_a_minute_and_thirty_in_an_hour()
    {
        for (var i = 0; i < 6; i++)
        {
            for (var n = 0; n < 5; n++)
            {
                Show();
            }

            if (i == 0)
            {
                var error = Assert.Throws<PluginCallException>(() => Show());
                Assert.Equal(PluginCallException.Limit, error.Code);
                Assert.Contains("5 notifications", error.Message, StringComparison.Ordinal);
                Show(plugin: "other");
            }

            Clock.Now += TimeSpan.FromMinutes(1);
        }

        Assert.Contains("30 notifications", Assert.Throws<PluginCallException>(() => Show()).Message, StringComparison.Ordinal);
        Clock.Now += TimeSpan.FromMinutes(55);
        Show();
        Assert.Equal(32, Toasts.Items.Count);
    }

    [Fact]
    public async Task Plugins_add_while_the_service_shows()
    {
        var shown = 0;
        var queue = new ToastQueue(Seams with { ShowToasts = items => shown += items.Count }, new Server.Modes.ChangeFeed());
        var notices = new PluginNotices(Access with { Toasts = queue }, Home, Clock);
        using var stop = new CancellationTokenSource();
        var service = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                queue.Flush();
            }
        });

        Parallel.For(0, 200, i => notices.Show($"p{i}", "Acme", new Notification { Title = "a", Text = "b" }));
        await stop.CancelAsync();
        await service;
        queue.Flush();

        Assert.Empty(queue.Items);
        Assert.True(shown > 0);
    }
}
