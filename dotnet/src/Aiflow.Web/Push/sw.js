// The service worker of the server panel. PushWorker.cs puts the texts in place of the placeholders.
const TEXTS = __TEXTS__;
const POLL_MS = 2000;
const POLLS = 10;

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", (e) => e.waitUntil(self.clients.claim()));

// `act` is what the button does: only the data of a notification that was shown here has it, never an address.
const show = ({ title, body, tag, url, actions, act, quiet }) => self.registration.showNotification(title, {
  body, tag, icon: "/icon-192.png", actions: actions || [], data: { title, url, actions, act },
  ...(quiet ? { silent: true } : { renotify: true }),
});

// The actions that run now, by the tag of the notification. A new notification with the tag takes its place, also of the result.
const running = new Map();

// A browser may punish a push that shows nothing, thus one that cannot be read shows a general notification.
async function receive(data) {
  let message = null;
  try { message = data.json(); } catch (e) {}
  if (message && message.v === 1 && message.title && message.tag) {
    if (!message.quiet) running.delete(message.tag);
    await show(message);
  } else await show({ title: "aiflow", body: TEXTS.news, tag: "news", url: "/" });
}
self.addEventListener("push", (e) => e.waitUntil(receive(e.data)));

const get = (path) => fetch(path, { cache: "no-store" });
const post = (path, token, body) => fetch(path, {
  method: "POST", cache: "no-store", headers: { "Content-Type": "application/json", "X-Aiflow-Token": token }, body: JSON.stringify(body),
});

// Tells the server that this device shows the notification no more, so that it does not come back. Nobody waits for it.
async function gone(tag, token) {
  try {
    const subscription = await self.registration.pushManager.getSubscription();
    if (!subscription) return;
    if (!token) {
      const session = await get("/api/session");
      if (!session.ok) return;
      token = (await session.json()).token;
    }
    await post("/api/push/devices/gone", token, { endpoint: subscription.endpoint, tag });
  } catch (e) {}
}

const refused = (data, status) => ({ body: TEXTS.refused + ((data && (data.message || data.error)) || status) });
const finished = (action, data) => ({ body: action === "approve" && data && data.queued ? TEXTS.queued : TEXTS.done[action] });

// The computer has not answered yet: asks for the result of its command.
async function resultOf(action, id) {
  for (let i = 0; i < POLLS; i++) {
    await new Promise((done) => setTimeout(done, POLL_MS));
    let command;
    try {
      const answer = await get("/api/commands/" + encodeURIComponent(id));
      if (!answer.ok) continue;
      command = await answer.json();
    } catch (e) { continue; }
    const result = command.result;
    if (command.status === "expired") return refused(null, TEXTS.expired);
    if (command.status === "failed" || (result && result.ok === false))
      return refused({ message: result && result.data && result.data.message, error: result && result.error }, command.status);
    if (command.status === "done") return finished(action, result && result.data);
  }
  return { body: TEXTS.late };
}

// Does the action → the text of the result. `again`: nothing was done for sure, so the button stays.
async function perform(act, tag) {
  const again = (text) => ({ body: text + ". " + TEXTS.notDone, again: true });
  let token;
  try {
    const session = await get("/api/session");
    if (session.status === 401) return again(TEXTS.signedOut);
    if (!session.ok) return again(TEXTS.noConnection);
    token = (await session.json()).token;
  } catch (e) { return again(TEXTS.noConnection); }
  await gone(tag, token);
  try {
    const answer = await post("/api/action", token, act);
    if (answer.status === 401) return again(TEXTS.signedOut);
    if (answer.status >= 500) return { body: TEXTS.lost };
    if (!answer.ok) return refused(await answer.json().catch(() => null), answer.status);
    const data = await answer.json();
    return answer.status === 202 ? await resultOf(act.action, data.command) : finished(act.action, data);
  } catch (e) { return { body: TEXTS.lost }; }
}

async function run(tag, { title, url, actions, act }) {
  if (running.has(tag)) return;
  const mine = {};
  running.set(tag, mine);
  await show({ title, body: TEXTS.running[act.action], tag, url, quiet: true });
  const { body, again } = await perform(act, tag);
  if (running.get(tag) !== mine) return; // a newer notification is there
  running.delete(tag);
  await show({ title, body, tag, url, quiet: true, ...(again ? { actions, act } : {}) });
}

// the button of the test notification: can a button work here with the sign-in of the page
async function check(tag) {
  let body = TEXTS.noAnswer;
  try {
    const answer = await get("/api/session");
    if (answer.ok) body = TEXTS.signedIn;
    else if (answer.status === 401) body = TEXTS.signedOut;
  } catch (e) {}
  await show({ title: TEXTS.button, body, tag, url: "/", quiet: true });
  await gone(tag);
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
  const { tag } = e.notification;
  const data = e.notification.data || {};
  if (e.action === "__CHECK__") return e.waitUntil(check(tag));
  if (e.action && data.act && data.act.action === e.action) return e.waitUntil(run(tag, data));
  e.notification.close();
  // the browser opens a window only right after the press, so the report comes second
  e.waitUntil(open(data.url).catch(() => undefined).then(() => gone(tag)));
});
self.addEventListener("notificationclose", (e) => e.waitUntil(gone(e.notification.tag)));
