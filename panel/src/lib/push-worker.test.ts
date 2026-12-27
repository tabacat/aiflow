// The service worker of the server (dotnet/src/Aiflow.Web/Push/sw.js), run in a scope that the test drives.
import { readFileSync } from "node:fs";
import { afterEach, beforeEach, expect, test, vi } from "vitest";

const TEXTS = {
  news: "news", button: "button works", signedIn: "signed in", signedOut: "signed out", noAnswer: "no answer",
  running: { approve: "approving", retry: "retrying" }, done: { approve: "approved", retry: "retried" },
  queued: "queued", notDone: "nothing was done", noConnection: "no connection", refused: "refused: ", expired: "expired", lost: "lost", late: "late",
};
const SCRIPT = readFileSync("../dotnet/src/Aiflow.Web/Push/sw.js", "utf8").replace("__TEXTS__", JSON.stringify(TEXTS)).replace("__CHECK__", "check");

interface Shown { title: string; body: string; tag: string; actions: { action: string }[]; data: Record<string, unknown>; silent?: boolean; renotify?: boolean }
type Answer = () => Response | Promise<Response>;

const ACT = { action: "approve", project: "n/shop", id: "t1", value: "v1" };
const PLAN = { v: 1, tag: "n/shop|t1", title: "shop · A plan", body: "ready", url: "/?task=t1", actions: [{ action: "approve", title: "Approve" }], act: ACT };
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });
const offline = () => { throw new TypeError("Failed to fetch"); };

/** The device: its notifications by tag, all that was shown in order, the requests of the worker. */
function device() {
  const listeners = new Map<string, (event: unknown) => void>();
  const now = new Map<string, Shown>();
  const shown: Shown[] = [];
  const sent: { route: string; body: unknown; token: string | null }[] = [];
  const opened: string[] = [];
  const routes: Record<string, Answer> = {
    "GET /api/session": () => json({ user: "alice", token: "T" }),
    "POST /api/push/devices/gone": () => json({}),
    "POST /api/action": () => json({ ok: true }),
  };
  const self = {
    location: { origin: "https://hub.example.com" },
    addEventListener: (type: string, listener: (event: unknown) => void) => listeners.set(type, listener),
    skipWaiting: () => Promise.resolve(),
    clients: { claim: () => Promise.resolve(), matchAll: async () => [], openWindow: async (url: string) => { opened.push(url); } },
    registration: {
      pushManager: { getSubscription: async () => ({ endpoint: "https://push.example.com/1" }) },
      showNotification: async (title: string, options: Omit<Shown, "title">) => { const one = { title, ...options }; now.set(one.tag, one); shown.push(one); },
    },
  };
  const fetch = async (path: string, init: RequestInit = {}) => {
    const route = `${init.method ?? "GET"} ${path}`;
    sent.push({ route, body: init.body ? JSON.parse(init.body as string) : undefined, token: new Headers(init.headers).get("X-Aiflow-Token") });
    return (routes[route] ?? (() => json({ error: "not_found" }, 404)))();
  };
  new Function("self", "fetch", SCRIPT)(self, fetch);

  async function fire(type: string, event: object): Promise<void> {
    const waits: Promise<unknown>[] = [];
    listeners.get(type)!({ ...event, waitUntil: (one: Promise<unknown>) => { waits.push(one); } });
    await Promise.all(waits);
  }
  const notification = (tag: string) => ({ ...now.get(tag)!, close: () => { now.delete(tag); } });
  return {
    now, shown, sent, opened, routes,
    push: (data: unknown) => fire("push", { data: { json: () => { if (typeof data === "string") throw new SyntaxError(); return data; } } }),
    press: (tag: string, action = "") => fire("notificationclick", { action, notification: notification(tag) }),
    swipe: (tag: string) => { const one = notification(tag); one.close(); return fire("notificationclose", { notification: one }); },
    did: () => sent.map(({ route }) => route),
  };
}

let phone: ReturnType<typeof device>;
const plan = () => phone.now.get(PLAN.tag)!;
const GONE = { route: "POST /api/push/devices/gone", body: { endpoint: "https://push.example.com/1", tag: PLAN.tag }, token: "T" };
beforeEach(() => { vi.useFakeTimers(); phone = device(); });
afterEach(() => { vi.useRealTimers(); });

test("a message is shown, a quiet one without a sound, and one that cannot be read as news", async () => {
  await phone.push(PLAN);
  expect(plan()).toMatchObject({ title: PLAN.title, body: "ready", renotify: true, actions: PLAN.actions });
  expect(plan().silent).toBeUndefined();
  await phone.push({ v: 1, tag: PLAN.tag, title: PLAN.title, body: "over", url: PLAN.url, quiet: true });
  expect(plan()).toMatchObject({ body: "over", silent: true, actions: [] });
  expect(plan().renotify).toBeUndefined();
  for (const bad of ["not json", { v: 1, close: PLAN.tag }, { v: 2 }]) await phone.push(bad);
  expect(phone.shown.slice(2).map(({ body }) => body)).toEqual(["news", "news", "news"]);
});

test("a press opens the task, and a press or a swipe tells the server that the notification is gone", async () => {
  await phone.push(PLAN);
  await phone.press(PLAN.tag);
  expect(phone.opened).toEqual(["https://hub.example.com/?task=t1"]);
  expect(phone.now.size).toBe(0);
  expect(phone.sent.at(-1)).toEqual(GONE);
  await phone.push(PLAN);
  await phone.swipe(PLAN.tag);
  expect(phone.did()).toEqual(["GET /api/session", GONE.route, "GET /api/session", GONE.route]);
});

test("a report that fails says nothing, and a signed-out device sends none", async () => {
  phone.routes["GET /api/session"] = () => json({}, 401);
  await phone.push(PLAN);
  await phone.swipe(PLAN.tag);
  phone.routes["GET /api/session"] = offline;
  await phone.push(PLAN);
  await phone.press(PLAN.tag);
  expect(phone.did()).toEqual(["GET /api/session", "GET /api/session"]);
  expect(phone.shown).toHaveLength(2);
});

test("a link to another site is not opened", async () => {
  await phone.push({ ...PLAN, url: "https://example.org/" });
  await phone.press(PLAN.tag);
  expect(phone.opened).toEqual([]);
});

test("the button does what its notification says and shows the result in its place", async () => {
  await phone.push(PLAN);
  const work = phone.press(PLAN.tag, "approve");
  expect(plan()).toMatchObject({ body: "approving", actions: [], silent: true });
  await work;
  expect(phone.sent.slice(1)).toEqual([GONE, { route: "POST /api/action", body: ACT, token: "T" }]);
  expect(plan()).toMatchObject({ title: PLAN.title, body: "approved", actions: [], silent: true });
  await phone.press(PLAN.tag); // the result still opens the task
  expect(phone.opened).toEqual(["https://hub.example.com/?task=t1"]);
});

test("a button that the notification does not have does nothing but open it", async () => {
  await phone.push({ ...PLAN, actions: undefined, act: undefined });
  await phone.press(PLAN.tag, "approve");
  expect(phone.did()).not.toContain("POST /api/action");
});

test("a second press during the action does nothing", async () => {
  let answer: (response: Response) => void = () => undefined;
  phone.routes["POST /api/action"] = () => new Promise((resolve) => { answer = resolve; });
  await phone.push(PLAN);
  const old = { ...plan(), close: () => undefined };
  const first = phone.press(PLAN.tag, "approve");
  phone.now.set(PLAN.tag, old); // the press came before the change was drawn
  await phone.press(PLAN.tag, "approve");
  await vi.advanceTimersByTimeAsync(0);
  answer(json({ ok: true }));
  await first;
  expect(phone.did().filter((route) => route === "POST /api/action")).toHaveLength(1);
});

test("a newer notification is not covered by the result", async () => {
  let answer: (response: Response) => void = () => undefined;
  phone.routes["POST /api/action"] = () => new Promise((resolve) => { answer = resolve; });
  await phone.push(PLAN);
  const work = phone.press(PLAN.tag, "approve");
  await vi.advanceTimersByTimeAsync(0);
  await phone.push({ ...PLAN, body: "a new plan" });
  answer(json({ ok: true }));
  await work;
  expect(plan().body).toBe("a new plan");
});

test.each<[name: string, route: string, answer: Answer, body: string, button: boolean]>([
  ["signed out", "GET /api/session", () => json({}, 401), "signed out. nothing was done", true],
  ["no connection", "GET /api/session", offline, "no connection. nothing was done", true],
  ["the server is ill", "GET /api/session", () => json({}, 502), "no connection. nothing was done", true],
  ["signed out in between", "POST /api/action", () => json({}, 401), "signed out. nothing was done", true],
  ["refused", "POST /api/action", () => json({ error: "error", message: "the plan has changed" }, 409), "refused: the plan has changed", false],
  ["refused without a text", "POST /api/action", () => new Response("no", { status: 403 }), "refused: 403", false],
  ["the answer was lost", "POST /api/action", offline, "lost", false],
  ["a proxy answers", "POST /api/action", () => new Response("bad gateway", { status: 502 }), "lost", false],
  ["the approval waits", "POST /api/action", () => json({ ok: true, queued: true }), "queued", false],
])("the result: %s", async (_, route, answer, body, button) => {
  phone.routes[route] = answer;
  await phone.push(PLAN);
  await phone.press(PLAN.tag, "approve");
  expect(plan()).toMatchObject({ body, actions: button ? PLAN.actions : [] });
  delete phone.routes[route];
  phone.routes["GET /api/session"] = () => json({ token: "T" });
  phone.routes["POST /api/action"] = () => json({ ok: true });
  const before = phone.did().filter((one) => one === "POST /api/action").length;
  await phone.press(PLAN.tag, "approve"); // the kept button works
  expect(phone.did().filter((one) => one === "POST /api/action").length - before).toBe(button ? 1 : 0);
});

test.each<[name: string, command: object, body: string]>([
  ["done", { status: "done", result: { ok: true, data: {} } }, "retried"],
  ["refused", { status: "failed", result: { ok: false, error: "error", data: { message: "it does not wait" } } }, "refused: it does not wait"],
  ["expired", { status: "expired", result: null }, "refused: expired"],
])("the result of a computer that answers later: %s", async (_, command, body) => {
  const retry = { ...PLAN, actions: [{ action: "retry", title: "Retry" }], act: { ...ACT, action: "retry" } };
  const answers: Answer[] = [() => json({ status: "delivered", result: null }), offline, () => json(command)];
  phone.routes["POST /api/action"] = () => json({ command: "c1" }, 202);
  phone.routes["GET /api/commands/c1"] = () => answers.shift()!();
  await phone.push(retry);
  const work = phone.press(PLAN.tag, "retry");
  await vi.advanceTimersByTimeAsync(6000);
  await work;
  expect(plan().body).toBe(body);
});

test("a computer that does not answer in 20 seconds", async () => {
  phone.routes["POST /api/action"] = () => json({ command: "c1" }, 202);
  phone.routes["GET /api/commands/c1"] = () => json({ status: "queued", result: null });
  await phone.push(PLAN);
  const work = phone.press(PLAN.tag, "approve");
  await vi.advanceTimersByTimeAsync(20_000);
  await work;
  expect(plan().body).toBe("late");
});

test.each<[body: string, answer: Answer]>([["signed in", () => json({ token: "T" })], ["signed out", () => json({}, 401)], ["no answer", offline]])(
  "the button of the test notification: %s", async (body, answer) => {
    phone.routes["GET /api/session"] = answer;
    await phone.push({ v: 1, tag: "test", title: "Test", body: "x", url: "/", actions: [{ action: "check", title: "Check" }] });
    await phone.press("test", "check");
    expect(phone.now.get("test")).toMatchObject({ title: "button works", body, silent: true });
    expect(phone.did().includes(GONE.route)).toBe(body === "signed in");
  });
