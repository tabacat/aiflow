// @vitest-environment jsdom
// @vitest-environment-options {"url":"http://127.0.0.1:8420/"}
import { readFileSync } from "node:fs";
import path from "node:path";
import { screen, within } from "@testing-library/svelte";
import { type Component, tick } from "svelte";
import { beforeEach, expect, test, vi } from "vitest";
import { fixture } from "../../fixtures/index.ts";
import { settingsRoutes } from "../../fixtures/settings.ts";
import { button, nextState, openSection, press, settle, testPage } from "../../fixtures/testing.ts";
import { toasts } from "../../kit/toast.svelte.ts";
import { setLang } from "../../lib/lang.svelte.ts";
import type { Panel } from "../../lib/panel.svelte.ts";
import type { PluginState } from "../../lib/types.ts";
import { refOf } from "../board/model/deps.ts";
import { boardOf } from "../board/state.svelte.ts";
import { SettingsPage } from "../settings/index.ts";
import { PluginTab } from "./index.ts";

testPage();
const PAGE = "http://localhost:51000/0123456789abcdef/";
const board = { id: "acme-board", name: "Acme Board", version: "1.0.0", state: "running", tab: { page: PAGE } } satisfies PluginState;
let now: PluginState;
let sent: Record<string, unknown>[];
beforeEach(() => {
  now = board;
  sent = [];
});

/** The section takes no properties in `openSection`. */
const Tab: Component = (internals) => PluginTab(internals, { id: "acme-board" });
const open = (also?: Component): Promise<Panel> =>
  openSection(Tab, settingsRoutes({}, sent), { tab: "plugin:acme-board", state: () => ({ ...fixture("board"), lang: "en", app_plugins: [now] }), ...(also && { also }) });
const next = async (panel: Panel, changes: Partial<PluginState>) => {
  now = { ...board, ...changes };
  await nextState(panel);
};
const place = () => screen.getByRole("region", { name: "Acme Board" });
const frame = () => document.querySelector("iframe");
const names = () => within(place()).queryAllByRole("button").map((one) => one.textContent!.trim());
const ready = (from: { source?: Window | null; origin?: string; data?: unknown } = {}) => {
  window.dispatchEvent(new MessageEvent("message", { source: frame()!.contentWindow, origin: "http://localhost:51000", data: { type: "aiflow:ready" }, ...from }));
  return tick();
};
/** What the page gets. */
const listen = () => vi.spyOn(frame()!.contentWindow!, "postMessage").mockImplementation(() => undefined);

test.each<[string, Partial<PluginState>, string, string[]]>([
  ["starting", { state: "starting", tab: {} }, "is starting", []],
  ["starting again", { state: "starting", tab: { error: "the board is closed" } }, "starts again", []],
  ["off", { state: "off", tab: {} }, "is off", ["Turn on", "Plugin settings"]],
  ["failed", { state: "failed", tab: { error: "the board is closed" } }, "the board is closed", ["Start again", "Plugin settings"]],
  ["incompatible", { state: "incompatible", tab: { error: "Update aiflow." } }, "Update aiflow.", ["Plugin settings"]],
  ["consent without the old version", { state: "consent", tab: {} }, "needs your consent", ["Plugin settings"]],
])("%s: says why there is no page", async (_, changes, text, buttons) => {
  now = { ...board, ...changes };
  await open();
  expect(place().textContent).toContain(text);
  expect(names()).toEqual(buttons);
  expect(frame()).toBeNull();
});

test("the buttons turn the plugin on and start it again", async () => {
  now = { ...board, state: "off", tab: {} };
  const panel = await open();
  await press("Turn on");
  await next(panel, { state: "failed", tab: {} });
  await press("Start again");
  expect(sent.filter(({ id }) => id)).toEqual([
    { action: "enable_app_plugin", id: "acme-board", enabled: true }, { action: "restart_app_plugin", id: "acme-board" },
  ]);
});

test("the settings open at the plugins", async () => {
  now = { ...board, state: "off", tab: {} };
  Object.assign(Element.prototype, { getAnimations: () => [], animate: () => undefined }); // jsdom has none
  const { ui } = await open(SettingsPage);
  await press("Plugin settings");
  expect(ui.tab).toBe("settings");
  expect(button("Plugins").getAttribute("aria-current")).toBe("true");
  expect(ui.settingsSection).toBeNull();
});

test("the page shows when it has said that it is there, also while an update waits for the consent", async () => {
  now = { ...board, state: "consent" };
  await open();
  expect(frame()!.src).toBe(PAGE);
  expect(place().getAttribute("aria-busy")).toBe("true");
  await ready();
  expect(place().getAttribute("aria-busy")).toBe("false");
  expect(frame()!.inert).toBeFalsy();
});

test.each([
  ["another window", () => ({ source: window })],
  ["another site in the frame", () => ({ origin: "http://localhost:51001" })],
  ["another message", () => ({ data: { type: "acme" } })],
  ["a message without data", () => ({ data: null })],
])("%s does not count as the page", async (_, from) => {
  await open();
  await ready(from());
  expect(place().getAttribute("aria-busy")).toBe("true");
});

test("a page that says nothing can be loaded again, and a late one still shows", async () => {
  await open();
  await settle(14_000);
  expect(names()).toEqual([]);
  await settle(1_000);
  expect(names()).toEqual(["Load again", "Plugin settings"]);
  const old = frame();
  await press("Load again");
  expect(frame()).not.toBe(old);
  expect(place().getAttribute("aria-busy")).toBe("true");
  await settle(15_000);
  await ready();
  expect(names()).toEqual([]);
  expect(place().getAttribute("aria-busy")).toBe("false");
});

test("a new start of the plugin is a new page; the same state is none", async () => {
  const panel = await open();
  await ready();
  const old = frame();
  await next(panel, {});
  expect(frame()).toBe(old);
  await next(panel, { tab: { page: PAGE.replace("51000", "52000") } });
  expect(frame()).not.toBe(old);
  expect(place().getAttribute("aria-busy")).toBe("true");
  await ready({ origin: "http://localhost:52000" });
  expect(place().getAttribute("aria-busy")).toBe("false");
});

test("the page gets the look when it is there, when it loads itself again and at each change", async () => {
  let change: (event: Event) => void = () => undefined;
  const dark = { matches: false, addEventListener: (_: string, listener: (event: Event) => void) => (change = listener), removeEventListener: () => undefined };
  vi.stubGlobal("matchMedia", () => dark);
  await open();
  const post = listen();
  await ready();
  expect(post).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ type: "aiflow:look", scheme: "light", language: "en" }), "http://localhost:51000");
  expect(Object.keys((post.mock.calls[0]![0] as { values: object }).values).sort()).toEqual(
    ["bg", "fail", "focus", "font", "ink", "line", "line-strong", "link", "mono", "muted", "ok", "surface", "surface-2", "warn"]);
  await ready();
  expect(post).toHaveBeenCalledTimes(2);
  dark.matches = true;
  change(new Event("change"));
  await tick();
  expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ scheme: "dark" }), "http://localhost:51000");
  setLang("ru");
  await tick();
  expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ language: "ru" }), "http://localhost:51000");
  expect(post).toHaveBeenCalledTimes(4);
});

const openTask = (from: Parameters<typeof ready>[0] = {}) =>
  ready({ data: { type: "aiflow:open-task", project: "analytics", task: "funnel-dashboard" }, ...from });

test("the page opens a task on the board", async () => {
  const panel = await open();
  await ready();
  await openTask();
  expect(panel.ui.tab).toBe("tasks");
  expect(boardOf(panel).highlight).toBe(refOf("analytics", "funnel-dashboard"));
});

test("a task that is gone gives a message, and the page stays", async () => {
  const { ui } = await open();
  await ready();
  await openTask({ data: { type: "aiflow:open-task", project: "analytics", task: "gone" } });
  expect(toasts.text).toBe("This task is no longer in the panel");
  expect(ui.tab).toBe("plugin:acme-board");
});

test.each([
  ["another window", true, () => ({ source: window })],
  ["another site in the frame", true, () => ({ origin: "http://localhost:51001" })],
  ["a page that is not ready", false, () => ({})],
  ["a project that is no text", true, () => ({ data: { type: "aiflow:open-task", project: 1, task: "funnel-dashboard" } })],
  ["a message without a task", true, () => ({ data: { type: "aiflow:open-task", project: "analytics" } })],
])("%s opens no task", async (_, isReady, from) => {
  toasts.text = "";
  const { ui } = await open();
  if (isReady) await ready();
  await openTask(from());
  expect(ui.tab).toBe("plugin:acme-board");
  expect(toasts.text).toBe("");
});

/** Runs the script that aiflow gives to the page of a plugin, in a window whose parent is `parent`. */
function runScript(page: Record<string, unknown>, parent: unknown): { openTask: (project: string, task: string) => void } {
  const script = readFileSync(path.join(import.meta.dirname, "../../../../dotnet/src/Aiflow.PluginHost/Tab/aiflow.js"), "utf8");
  new Function("window", "parent", "addEventListener", script)(page, parent, () => undefined);
  return page.aiflow as ReturnType<typeof runScript>;
}

test("aiflow.js sends the task to the panel, and alone in a window it sends nothing", () => {
  const postMessage = vi.fn();
  const framed = runScript({}, { postMessage });
  expect(postMessage).toHaveBeenCalledExactlyOnceWith({ type: "aiflow:ready" }, "*");
  framed.openTask("webshop", "paint");
  expect(postMessage).toHaveBeenLastCalledWith({ type: "aiflow:open-task", project: "webshop", task: "paint" }, "*");

  postMessage.mockClear();
  const alone = { postMessage };
  runScript(alone, alone).openTask("webshop", "paint");
  expect(postMessage).not.toHaveBeenCalled();
});

test("the pointer is for the panel under an open drawer and while a border moves", async () => {
  const { ui } = await open();
  await ready();
  expect(frame()!.classList.contains("still")).toBe(false);
  ui.drawer = true; // over the page: a click there closes it
  await tick();
  expect(frame()!.classList.contains("still")).toBe(true);
  ui.drawer = false;
  ui.resizing = true;
  await tick();
  expect(frame()!.classList.contains("still")).toBe(true);
});

test("on localhost the page does not open: it would be the same site", async () => {
  vi.stubGlobal("location", new URL("http://localhost:8420/"));
  await open();
  expect(place().textContent).toContain("127.0.0.1");
  expect(frame()).toBeNull();
});
