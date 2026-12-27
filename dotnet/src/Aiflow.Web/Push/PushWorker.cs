using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aiflow.Server.Push;

/// <summary>
/// The service worker of the server panel. It only shows notifications (<see cref="PushTexts"/>) and follows their clicks: it
/// has no <c>fetch</c> handler, so the page never comes from it.
/// </summary>
public static class PushWorker
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A browser may punish a push that shows nothing, thus one that cannot be read shows a general notification.
    private const string Template = """
        const TEXTS = __TEXTS__;
        self.addEventListener("install", () => self.skipWaiting());
        self.addEventListener("activate", (e) => e.waitUntil(self.clients.claim()));

        const show = ({ title, body, tag, url, actions }) => self.registration.showNotification(title,
          { body, tag, renotify: true, icon: "/icon-192.png", data: { url }, actions: actions || [] });

        async function receive(data) {
          let message = null;
          try { message = data.json(); } catch (e) {}
          if (message && message.v === 1 && message.close) {
            for (const shown of await self.registration.getNotifications({ tag: message.close })) shown.close();
          } else if (message && message.v === 1 && message.title && message.tag) await show(message);
          else await show({ title: "aiflow", body: TEXTS.news, tag: "news", url: "/" });
        }
        self.addEventListener("push", (e) => e.waitUntil(receive(e.data)));

        // the button of the test notification: can a button work here with the sign-in of the page
        async function check() {
          let body = TEXTS.noAnswer;
          try {
            const answer = await fetch("/api/session", { cache: "no-store" });
            if (answer.ok) body = TEXTS.signedIn;
            else if (answer.status === 401) body = TEXTS.signedOut;
          } catch (e) {}
          await show({ title: TEXTS.button, body, tag: "check", url: "/" });
        }

        async function open(url) {
          const link = new URL(url || "/", self.location.origin);
          if (link.origin !== self.location.origin) return;
          const pages = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
          const page = pages.find((one) => new URL(one.url).pathname === "/");
          try {
            if (page) {
              await page.focus();
              page.postMessage({ type: "aiflow-open", query: link.search });
              return;
            }
          } catch (e) {}
          await self.clients.openWindow(link.href);
        }
        self.addEventListener("notificationclick", (e) => {
          e.notification.close();
          e.waitUntil(e.action === "__CHECK__" ? check() : open(e.notification.data && e.notification.data.url));
        });

        """;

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
            },
            Json);
        return Template.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("__TEXTS__", texts, StringComparison.Ordinal)
            .Replace("__CHECK__", PushTexts.CheckAction, StringComparison.Ordinal);
    }
}
