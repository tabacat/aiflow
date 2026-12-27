using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Data;
using Aiflow.Server.State;

namespace Aiflow.Server.Push;

/// <summary>What a device gets. A new one takes the place of the notification with the same tag.</summary>
/// <param name="Payload">For the service worker.</param>
/// <param name="Quiet">It only changes a notification, without a sound.</param>
public sealed record PushNote(string Tag, string Title, string Body, string Url, string Payload, bool Quiet = false)
{
    /// <summary>By this a push service replaces a message: at most 32 characters of base64url, and not the name of a project.</summary>
    public string Topic => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(Tag)))[..32];
}

/// <summary>
/// The notifications in the language of the server (<c>ru</c> or <c>en</c>). The service worker (<see cref="PushWorker"/>)
/// reads the payload: <c>{v: 1, tag, title, body, url, actions?, act?, quiet?}</c>. <c>act</c> is the body of
/// <c>POST /api/action</c> that the button with the same action sends.
/// </summary>
public sealed class PushTexts(string lang)
{
    /// <summary>The button of the test notification.</summary>
    public const string CheckAction = "check";

    /// <summary>The tag of the test notification.</summary>
    public const string TestTag = "test";

    private const int MaxName = 80;
    private const int MaxTask = 200;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string L(string ru, string en) => lang == "ru" ? ru : en;

    private string LabelOf(string group) => group switch
    {
        PushEvents.Question => L("Вопрос агента", "A question of an agent"),
        PushEvents.Plan => L("План на одобрение", "A plan to approve"),
        PushEvents.Human => L("Нужен человек", "Needs you"),
        PushEvents.Failure => L("Сбой", "A failure"),
        PushEvents.Finished => L("Готово", "Finished"),
        _ => L("Очередь", "The queue"),
    };

    /// <summary>The event has the one notification of its task; a failed step after the merge has its own each time.</summary>
    public static bool IsOfTask(SnapshotEvent e) => e.Task is { Length: <= MaxTask } && e.Kind != "after_merge_failed";

    /// <summary>
    /// An event of a project. <paramref name="project"/>: the key of the server panel, <c>&lt;node_id&gt;/&lt;project_key&gt;</c>.
    /// <paramref name="row"/>: the task as it is now, for the button.
    /// </summary>
    public PushNote Event(SnapshotEvent e, string group, string project, string name, SnapshotTask? row = null)
    {
        var task = e.Task is { Length: <= MaxTask } id ? id : null;
        // a newer event of a task takes the place of the older one; a failed step after the merge is told each time
        var tag = task is null ? $"{project}|#{e.Kind}" : $"{project}|{task}";
        if (e.Kind == "after_merge_failed")
        {
            tag += "|" + PushEvents.HashOf(e);
        }

        var url = task is null
            ? "/"
            : $"/?{(group == PushEvents.Question ? "open" : "task")}={Uri.EscapeDataString(task)}&project={Uri.EscapeDataString(project)}";
        var title = name.Length > MaxName ? name[..MaxName] + "…" : name;
        var more = new JsonObject();
        if (task is not null && ButtonOf(e, row) is { } button)
        {
            more["actions"] = new JsonArray(new JsonObject { ["action"] = button.Action, ["title"] = button.Title });
            more["act"] = new JsonObject { ["action"] = button.Action, ["project"] = project, ["id"] = task, ["value"] = button.Value };
        }

        return Note(tag, $"{title} · {LabelOf(group)}", EventText.Short(e.Text), url, more);
    }

    /// <summary>
    /// The button and what it is about: the node refuses it for another plan or stop. An older node gives no
    /// <c>plan_at</c> and <c>stop_at</c> and would not check, so its notifications have no button. <c>needs</c> does not count:
    /// it is empty for a moment while the planner ends its turn.
    /// </summary>
    private (string Action, string Title, string Value)? ButtonOf(SnapshotEvent e, SnapshotTask? row) => (e.Kind, row) switch
    {
        ("plan_ready" or "plan_updated", { State: "plan_review", Questions: false, PlanApproved: false, PlanAt: { } plan }) =>
            ("approve", L("Одобрить план", "Approve plan"), plan),
        ("needs_human", { State: "needs_human", StopAt: { } stop }) => ("retry", L("Повторить", "Retry"), stop),
        _ => null,
    };

    /// <summary>The notification in place of one whose task no longer waits for the user.</summary>
    public PushNote NotNeeded(PushShown shown) =>
        Note(shown.Tag, shown.Title, L("Уже не требуется: ", "No longer needed: ") + shown.Body, shown.Url, quiet: true);

    /// <summary>The last notification of a device whose sign-in has ended.</summary>
    public PushNote SignInEnded() => Note("sign-in", "aiflow", L("Вход истёк — войдите снова", "The sign-in has ended — sign in again"), "/");

    public PushNote Test() => Note(
        TestTag, TestTitle, L("Уведомления доходят до этого устройства", "Notifications reach this device"), "/",
        new JsonObject
        {
            ["actions"] = new JsonArray(new JsonObject { ["action"] = CheckAction, ["title"] = L("Проверить кнопку", "Check the button") }),
        });

    /// <summary>The quiet change of the test notification.</summary>
    public PushNote TestOver() => Note(TestTag, TestTitle, L("Проверка закончена", "The test is over"), "/", quiet: true);

    private string TestTitle => L("aiflow · Проверка", "aiflow · Test");

    private static PushNote Note(string tag, string title, string body, string url, JsonObject? more = null, bool quiet = false)
    {
        var payload = new JsonObject { ["v"] = 1, ["tag"] = tag, ["title"] = title, ["body"] = body, ["url"] = url };
        foreach (var (name, value) in more ?? [])
        {
            payload[name] = value?.DeepClone();
        }

        if (quiet)
        {
            payload["quiet"] = true;
        }

        return new PushNote(tag, title, body, url, payload.ToJsonString(Json), quiet);
    }
}
