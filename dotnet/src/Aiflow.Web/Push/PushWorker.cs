using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aiflow.Server.Push;

/// <summary>
/// The service worker of the server panel (<c>sw.js</c>, embedded). It only shows notifications (<see cref="PushTexts"/>) and
/// does what their buttons say: it has no <c>fetch</c> handler, so the page never comes from it.
/// </summary>
public static class PushWorker
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(PushWorker).Assembly.GetManifestResourceStream("push/sw.js")
            ?? throw new InvalidOperationException("push/sw.js is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    });

    public static string Script(string lang)
    {
        var ru = lang == "ru";
        var texts = JsonSerializer.Serialize(
            new
            {
                news = ru ? "Есть новости. Откройте панель" : "There is news. Open the panel",
                button = ru ? "Кнопка работает" : "The button works",
                signedIn = ru ? "Вход на этом устройстве действует" : "This device is signed in",
                signedOut = ru ? "Вход истёк — войдите снова" : "The sign-in has ended — sign in again",
                noAnswer = ru ? "Сервер не ответил" : "The server did not answer",
                running = new
                {
                    approve = ru ? "Одобряю план…" : "Approving the plan…",
                    retry = ru ? "Повторяю…" : "Retrying…",
                },
                done = new
                {
                    approve = ru ? "План одобрен" : "The plan is approved",
                    retry = ru ? "Повтор запущен" : "The retry has started",
                },
                queued = ru ? "Одобрение принято, очередь скоро применит его" : "The approval is accepted, the queue applies it soon",
                notDone = ru ? "Действие не выполнено" : "Nothing was done",
                noConnection = ru ? "Нет связи с сервером" : "No connection to the server",
                refused = ru ? "Не выполнено: " : "Not done: ",
                expired = ru ? "компьютер не забрал команду" : "the computer did not pick up the command",
                lost = ru ? "Нет ответа сервера. Проверьте задачу в панели" : "No answer from the server. Check the task in the panel",
                late = ru
                    ? "Компьютер не отвечает. Действие выполнится, если он появится в течение 10 минут"
                    : "The computer does not answer. The action is done if it comes back within 10 minutes",
            },
            Json);
        return Template.Value.Replace("__TEXTS__", texts, StringComparison.Ordinal)
            .Replace("__CHECK__", PushTexts.CheckAction, StringComparison.Ordinal);
    }
}
