using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.State;

namespace Aiflow.Server.Push;

/// <summary>What a device gets: the payload for the service worker, and the topic by which a push service replaces it.</summary>
public sealed record PushNote(string Payload, string Topic);

/// <summary>
/// The notifications in the language of the server (<c>ru</c> or <c>en</c>). The service worker (<see cref="PushWorker"/>)
/// reads the payload: <c>{v: 1, tag, title, body, url, actions?}</c>, or <c>{v: 1, close: tag}</c>.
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

    /// <summary>An event of a project. <paramref name="project"/>: the key of the server panel, <c>&lt;node_id&gt;/&lt;project_key&gt;</c>.</summary>
    public PushNote Event(SnapshotEvent e, string group, string project, string name)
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
        return Note(tag, $"{title} · {LabelOf(group)}", EventText.Short(e.Text), url);
    }

    /// <summary>The last notification of a device whose sign-in has ended.</summary>
    public PushNote SignInEnded() => Note("sign-in", "aiflow", L("Вход истёк — войдите снова", "The sign-in has ended — sign in again"), "/");

    public PushNote Test() => Note(
        TestTag, L("aiflow · Проверка", "aiflow · Test"), L("Уведомления доходят до этого устройства", "Notifications reach this device"), "/",
        new JsonObject { ["action"] = CheckAction, ["title"] = L("Проверить кнопку", "Check the button") });

    /// <summary>Takes the test notification away.</summary>
    public static PushNote CloseTest() => new(new JsonObject { ["v"] = 1, ["close"] = TestTag }.ToJsonString(Json), TopicOf(TestTag));

    private static PushNote Note(string tag, string title, string body, string url, params JsonNode[] actions)
    {
        var payload = new JsonObject { ["v"] = 1, ["tag"] = tag, ["title"] = title, ["body"] = body, ["url"] = url };
        if (actions.Length > 0)
        {
            payload["actions"] = new JsonArray(actions);
        }

        return new PushNote(payload.ToJsonString(Json), TopicOf(tag));
    }

    /// <summary>A push service takes at most 32 characters of base64url, and must not read the name of a project.</summary>
    private static string TopicOf(string tag) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(tag)))[..32];
}
