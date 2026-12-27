import { fireEvent, screen } from "@testing-library/svelte";
import { beforeEach, expect, test, vi } from "vitest";
import { json, type Routes } from "../../fixtures/index.ts";
import { FakePush, SERVER_KEY } from "../../fixtures/push.ts";
import { button, field, nextState, openSection, press, settle, testPage } from "../../fixtures/testing.ts";
import type { Panel } from "../../lib/panel.svelte.ts";
import { SettingsPage } from "./index.ts";

testPage();
let device: { id: string; events: string[]; projects: string[] | null; last_error: string | null };
let sent: [route: string, body: unknown][];
beforeEach(() => {
  device = { id: "d1", events: ["question", "plan", "human", "failure"], projects: null, last_error: null };
  sent = [];
});

/** The server; `given` answers in place of it. */
function open(push: FakePush, given: Routes = {}): Promise<Panel> {
  const routes: Routes = {
    "GET /api/push": () => ({ public_key: SERVER_KEY }),
    "POST /api/push/devices": () => device,
    "POST /api/push/devices/sync": () => device,
    "PATCH /api/push/devices/d1": ({ body }) => Object.assign(device, body),
    "DELETE /api/push/devices/d1": () => ({}),
    "POST /api/push/devices/d1/test": () => ({}),
    ...given,
  };
  const kept = Object.fromEntries(Object.entries(routes).map(([route, answer]): [string, Routes[string]] =>
    [route, (request) => { sent.push([route, request.body]); return answer(request); }]));
  return openSection(SettingsPage, kept, { mode: "server", tab: "settings", push });
}
const failure = () => screen.getByRole("alert").textContent;
const isOff = () => screen.queryByRole("button", { name: "Turn on notifications" }) !== null;
const gone = () => json({ error: "not_found", message: "No such device." }, 404);

test("what the browser does not allow has no button", async () => {
  const push = new FakePush();
  push.works = false;
  await open(push);
  expect(screen.getByText(/This browser cannot take notifications/)).toBeTruthy();
  push.works = true;
  push.allowed = "denied";
  await open(push);
  expect(screen.getByText(/The browser blocks the notifications/)).toBeTruthy();
  expect(sent).toEqual([]);
});

test("turning on asks the user, subscribes with the key of the server and tells it", async () => {
  const push = new FakePush();
  await open(push);
  expect(sent).toEqual([]); // nothing to ask the server about
  await press("Turn on notifications");
  expect(sent).toEqual([["GET /api/push", undefined], ["POST /api/push/devices", { endpoint: push.subscription!.endpoint, p256dh: "p", auth: "a" }]]);
  expect(push.subscription!.key).toBe(SERVER_KEY);
  expect(screen.getByText("On for this device")).toBeTruthy();
  expect(field(/A question of an agent/).checked).toBe(true);
  expect(field(/Finished/).checked).toBe(false);
  expect(field(/All projects/).checked).toBe(true);
});

test("the answer to the question of the browser counts", async () => {
  const push = new FakePush();
  push.answer = "default";
  await open(push);
  await press("Turn on notifications");
  expect(isOff()).toBe(true);
  push.answer = "denied";
  await press("Turn on notifications");
  expect(screen.getByText(/The browser blocks the notifications/)).toBeTruthy();
  expect(sent).toEqual([]);
});

test("a subscription that the server refuses does not stay in the browser", async () => {
  const push = new FakePush();
  await open(push, { "POST /api/push/devices": () => json({ error: "push_host", message: "The push service push.example.com is not allowed." }, 400) });
  await press("Turn on notifications");
  expect(failure()).toBe("Failed: The push service push.example.com is not allowed.");
  expect(push.subscription).toBeNull();
  expect(isOff()).toBe(true);
});

test("a browser that is subscribed goes on with its settings", async () => {
  device.events = ["queue"];
  device.last_error = "push.example.com: HTTP 403";
  await open(FakePush.subscribed());
  expect(sent.at(-1)).toEqual(["POST /api/push/devices/sync", { endpoint: "https://push.example.com/1" }]);
  expect(field(/The queue/).checked).toBe(true);
  expect(field(/A question of an agent/).checked).toBe(false);
  expect(failure()).toContain("push.example.com: HTTP 403");
});

test("a subscription that the server does not know, or for another key, ends", async () => {
  const unknown = FakePush.subscribed();
  await open(unknown, { "POST /api/push/devices/sync": gone });
  expect([isOff(), unknown.subscription]).toEqual([true, null]);
});

test("a subscription for another key of the server ends", async () => {
  const other = FakePush.subscribed("old-key");
  await open(other);
  expect([isOff(), other.subscription]).toEqual([true, null]);
  expect(sent.map(([route]) => route)).toEqual(["GET /api/push"]);
});

test("without an answer the subscription stays, and the page asks again when it shows", async () => {
  let works = false;
  const push = FakePush.subscribed();
  const panel = await open(push, { "POST /api/push/devices/sync": () => { if (!works) throw new TypeError("network"); return device; } });
  expect(failure()).toBe("Failed: network");
  expect(push.subscription).not.toBeNull();
  works = true;
  panel.ui.showTab("tasks");
  await settle();
  panel.ui.showTab("settings");
  await settle();
  expect(screen.getByText("On for this device")).toBeTruthy();
  expect(screen.queryByRole("alert")).toBeNull();
});

test("a choice shows and is saved at once; projects can be chosen", async () => {
  const panel = await open(FakePush.subscribed());
  const [first] = panel.store.state!.projects;
  await fireEvent.click(field(/Finished/));
  await settle();
  expect(sent.at(-1)).toEqual(["PATCH /api/push/devices/d1", { events: ["question", "plan", "human", "failure", "finished"], projects: null }]);
  await fireEvent.click(field(/All projects/));
  await settle();
  expect(device.projects).toEqual(panel.store.state!.projects.map(({ key }) => key));
  await fireEvent.click(screen.getAllByLabelText(new RegExp(`^${first!.name}`))[0]!);
  await settle();
  expect(device.projects).not.toContain(first!.key);
  await nextState(panel);
  expect(field(/All projects/).checked).toBe(false);
});

test("quick changes all stay, and a refused one goes back", async () => {
  let refuse = false;
  await open(FakePush.subscribed(), {
    "PATCH /api/push/devices/d1": ({ body }) => (refuse ? json({ error: "busy" }, 500) : Object.assign(device, body)),
  });
  void fireEvent.click(field(/Finished/));
  await fireEvent.click(field(/The queue/));
  await settle();
  expect(device.events).toEqual(["question", "plan", "human", "failure", "finished", "queue"]);
  refuse = true;
  await fireEvent.click(field(/The queue/));
  await settle();
  expect(failure()).toBe("Failed: busy");
  expect(field(/The queue/).checked).toBe(true);
});

test("the test says what to do, or why it failed", async () => {
  let answer: () => Response | object = () => ({});
  await open(FakePush.subscribed(), { "POST /api/push/devices/d1/test": () => answer() });
  await press("Send a test");
  expect(screen.getByText(/Press “Check the button”/)).toBeTruthy();
  answer = () => json({ error: "push_failed", message: "push.example.com: HTTP 403" }, 502);
  await press("Send a test");
  expect(failure()).toBe("Failed: push.example.com: HTTP 403");
  expect(screen.queryByText(/Press “Check the button”/)).toBeNull();
  expect(button("Send a test").disabled).toBe(false);
});

const log = () => screen.getByText(/^Diagnostics:/).textContent;

test("the card tells what the worker did with the test notification", async () => {
  const push = FakePush.subscribed();
  await open(push);
  expect(log()).toMatch(/no test on record; no close came/);
  push.shown = Date.now();
  await settle(5000);
  expect(log()).toMatch(/the test was shown .+; no close came \(as of /);
  push.closed = { at: Date.now(), tag: "test" }; // the browser has stopped the worker
  await settle(5000);
  expect(log()).toMatch(/the close came .+; no result$/);
  push.closed = { ...push.closed, all: ["test", "other"], found: 1, left: 1, later: 0 };
  await settle(5000);
  expect(log()).toContain("notifications in all: 2 (test, other); with the tag test: 1; after the close: 1, a second later: 0");
  push.closed = { at: Date.now(), tag: "test", error: "TypeError: no" };
  await settle(5000);
  expect(log()).toMatch(/the close came [^;]+; error: TypeError: no$/);
  push.shown = Date.now() + 1; // the next test: the old close is not for it
  await settle(5000);
  expect(log()).toContain("no close came");
});

test("a page that shows again updates the worker and reads the log; a hidden one does nothing", async () => {
  let hidden = false;
  const spy = vi.spyOn(document, "hidden", "get").mockImplementation(() => hidden);
  const show = async (on: boolean) => { hidden = !on; document.dispatchEvent(new Event("visibilitychange")); await settle(); };
  const push = FakePush.subscribed();
  const panel = await open(push);
  expect(push.updates).toBe(1);
  await show(false);
  push.shown = Date.now();
  await settle(20_000);
  expect([push.updates, log()]).toEqual([1, expect.stringContaining("no test on record")]);
  push.update = async () => { push.updates++; throw new TypeError("no connection"); };
  await show(true);
  expect([push.updates, log()]).toEqual([2, expect.stringContaining("the test was shown")]);
  expect(screen.queryByRole("alert")).toBeNull();
  panel.ui.showTab("tasks");
  await settle();
  await show(true);
  expect(push.updates).toBe(2);
  spy.mockRestore();
});

test("a test that finds the subscription ended turns the card off", async () => {
  let ended = false;
  const push = FakePush.subscribed();
  await open(push, {
    "POST /api/push/devices/sync": () => (ended ? gone() : device),
    "POST /api/push/devices/d1/test": () => ((ended = true), json({ error: "push_failed", message: "push.example.com: HTTP 410" }, 502)),
  });
  await press("Send a test");
  expect([isOff(), push.subscription]).toEqual([true, null]);
  expect(failure()).toContain("HTTP 410");
});

test("turning off tells the server and the browser; a failure of the server leaves it on", async () => {
  const remove = vi.fn<() => Response | object>(() => json({ error: "locked" }, 500));
  const push = FakePush.subscribed();
  await open(push, { "DELETE /api/push/devices/d1": remove });
  await press("Turn off");
  expect(failure()).toBe("Failed: locked");
  expect(push.subscription).not.toBeNull();
  remove.mockReturnValue({});
  push.sticks = true; // the server sends nothing more, so this is enough
  await press("Turn off");
  expect(isOff()).toBe(true);
});
