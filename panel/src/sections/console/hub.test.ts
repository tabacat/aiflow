// The chats of the panel on the server: over one socket of the page, and only of the projects whose computer gives them.
import { cleanup, fireEvent, render, screen, within } from "@testing-library/svelte";
import { tick } from "svelte";
import { afterEach, beforeEach, describe, expect, test, vi } from "vitest";
import Frame from "../../frame/Frame.svelte";
import { json } from "../../fixtures/index.ts";
import { toasts } from "../../kit/toast.svelte.ts";
import { setLang } from "../../lib/lang.svelte.ts";
import type { Mode } from "../../lib/types.ts";
import { openProjectChat, openSession } from "./index.ts";
import { getConsoles } from "./consoles.svelte.ts";
import { event, history, resetPage, Service, settle } from "./testing/service.ts";

vi.mock("./terminal/xterm.ts", () => import("./testing/xterm.ts"));

const TASK = "cache-cart-totals";
const KEY = "n2/shop-api";
let service: Service;

/** The task has only chats. */
function make(mode: Mode): void {
  service = new Service({ mode });
  for (const item of service.items(TASK)) item.chat = true;
  if (mode === "server") Object.assign(node(), { online: true, live: true });
  service.action = ({ id }) => ({ kind: "chat", sid: id ? "s1" : "c1", role: id ? "worker" : "coordinator" });
  service.histories = { s1: history([event({ kind: "text", text: "I read the plan" })]), c1: history([]) };
}

beforeEach(() => {
  resetPage();
  setLang("en");
  make("server");
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
  vi.restoreAllMocks();
});

const node = () => service.state.projects.find(({ key }) => key === KEY)!.node!;
const live = () => service.connections.live;
const field = () => screen.getByRole<HTMLTextAreaElement>("textbox", { name: "Message to the session" });
const chat = (sid = "s1") => live().openChats.find((one) => one.sid === sid)!;
const asked = () => service.calls.filter(({ route }) => route.endsWith("/history")).length;

async function open(): Promise<void> {
  render(Frame, { panel: service.panel });
  await settle();
}
async function openTask(): Promise<void> {
  await open();
  openSession(service.panel, KEY, TASK);
  await settle(1);
}

test("all chats of the page share one socket, and it closes with the last of them", async () => {
  await openTask();
  expect(screen.getByText("I read the plan")).toBeTruthy();
  openProjectChat(service.panel, KEY);
  await settle(1);
  expect(service.actions.map(({ action, project, id }) => ({ action, project, id }))).toEqual([
    { action: "open_session", project: KEY, id: TASK }, { action: "open_orchestrator", project: KEY, id: undefined },
  ]);
  expect(live().sockets.map(({ path }) => path)).toEqual(["/api/live"]);
  expect(live().openChats).toMatchObject([{ sid: "s1", project: KEY, after: 1 }, { sid: "c1", project: KEY }]);
  chat().events(event({ kind: "text", text: "Tests pass" }));
  chat().session({ status: "running" });
  await tick();
  expect(getConsoles(service.panel).tabs[0]!.chat!.events).toHaveLength(2);
  const consoles = getConsoles(service.panel);
  for (const tab of [...consoles.tabs]) await consoles.close(tab);
  expect(live().openSockets).toHaveLength(0);
});

test("the tabs come back after a reload", async () => {
  await openTask();
  await settle(10);
  cleanup();
  const { connections, histories } = service;
  service = new Service({ mode: "server" });
  service.histories = histories;
  expect(connections.live.openChats).toHaveLength(0);
  await open();
  await settle(1);
  expect(live().openChats).toMatchObject([{ sid: "s1", project: KEY }]);
  expect(service.actions).toEqual([]);
  expect(service.calls.some(({ route }) => /terminals|panel-log/.test(route))).toBe(false);
});

test("no button and no paste for files, and no terminal", async () => {
  await openTask();
  expect(screen.queryByRole("button", { name: "Attach a file" })).toBeNull();
  await fireEvent.paste(field(), { clipboardData: { files: [new File(["x"], "a.png", { type: "image/png" })], getData: () => "" } });
  expect(getConsoles(service.panel).tabs[0]!.chat!.files).toEqual([]);
  openProjectChat(service.panel, KEY);
  await settle(1);
  expect(screen.queryByRole("button", { name: "Open in an external terminal" })).toBeNull();
});

test("a session that is not a chat stays in the local panel", async () => {
  await open();
  const item = service.items(TASK).at(-1)!;
  delete item.chat;
  await service.tick();
  openSession(service.panel, KEY, TASK, item.key);
  await settle();
  expect(toasts.text).toBe("This session opens only in the local panel");
  expect(service.actions).toEqual([]);
});

test("a link of the agent opens in the browser of the user", async () => {
  const opened = vi.spyOn(window, "open").mockReturnValue(null);
  await openTask();
  getConsoles(service.panel).tabs[0]!.chat!.openLink("https://example.com/docs");
  expect(opened).toHaveBeenCalledWith("https://example.com/docs", "_blank", "noopener");
  expect(service.actions.some(({ action }) => action === "open_url")).toBe(false);
});

test("a sent message waits for its command without a word about the queue; one that expires comes back", async () => {
  await openTask();
  toasts.text = "";
  service.action = () => json({ queued: true, command: "k1" }, 202);
  await fireEvent.input(field(), { target: { value: "Go on" } });
  await fireEvent.click(screen.getByRole("button", { name: "Send" }));
  await settle();
  expect([field().value, toasts.text]).toEqual(["", ""]);
  expect(service.actions.at(-1)).toMatchObject({ action: "session_send", project: KEY, value: { sid: "s1", text: "Go on" } });
  service.command = { status: "expired" };
  await settle(2000);
  expect(field().value).toBe("Go on");
});

describe("the channel", () => {
  test("the computer goes away and comes back: the messages stay, and the text goes", async () => {
    await openTask();
    chat().offline();
    node().live = false; // the board still says that it is online
    await service.tick();
    expect(screen.getByText(/the channel for the chats is not open yet/)).toBeTruthy();
    node().online = false;
    await service.tick();
    expect(screen.getByText(/The computer is not connected to the server/)).toBeTruthy();
    expect(screen.getByText("I read the plan")).toBeTruthy();
    expect(field().disabled).toBe(false);
    chat().session({ status: "idle" });
    await tick();
    expect(screen.queryByText(/The computer is not connected/)).toBeNull();
    expect(asked()).toBe(1);
  });

  test("a computer that is away when the chat opens: the history comes when it is back", async () => {
    const { s1 } = service.histories;
    service.histories.s1 = json({ error: "node_offline", message: "…" }, 503);
    await openTask();
    expect(screen.getByText(/The computer is not connected to the server/)).toBeTruthy();
    service.histories.s1 = s1!;
    await settle(3000);
    expect(screen.getByText("I read the plan")).toBeTruthy();
    expect(live().openChats).toHaveLength(1);
  });

  test("the switch is off: the field closes, nothing asks again until the user opens the chat once more", async () => {
    await openTask();
    chat().closed("off");
    await tick();
    expect(screen.getByText(/Chats through the server are off on this computer/)).toBeTruthy();
    expect(screen.getByText("I read the plan")).toBeTruthy();
    expect(field().disabled).toBe(true);
    await settle(60_000);
    expect([asked(), live().openChats.length]).toEqual([1, 0]);
    await fireEvent.click(within(screen.getByRole("tablist", { name: "Consoles" })).getByRole("tab"));
    await settle(1);
    expect([asked(), live().openChats.length, field().disabled]).toEqual([2, 1, false]);
    expect(screen.queryByText(/Chats through the server are off/)).toBeNull();
  });

  test.each([["chats_off", 503, /are off on this computer/], ["history_too_large", 502, /too large for the server/]])("a history that ends in %s is not asked for again", async (error, status, text) => {
    service.histories.s1 = json({ error }, status);
    await openTask();
    expect(screen.getByText(text)).toBeTruthy();
    await settle(10_000);
    expect(asked()).toBe(1);
  });

  test("the proxy lets no socket through: the text names the lines after the second refusal, and goes with the first open socket", async () => {
    live().refuses = true;
    await openTask();
    await settle(900);
    expect(screen.queryByText(/lets no WebSocket through/)).toBeNull(); // a restart of the server looks the same
    await settle(1200);
    expect(screen.getByText(/proxy_set_header Upgrade/)).toBeTruthy();
    expect(field().disabled).toBe(false);
    live().refuses = false;
    await settle(30_000);
    expect(screen.queryByText(/proxy_set_header Upgrade/)).toBeNull();
    expect(live().openChats).toMatchObject([{ sid: "s1", after: 1 }]);
  });

  test("after a lost socket the chat goes on from its last event", async () => {
    await openTask();
    const second = event({ kind: "text", text: "two" });
    chat().events(second);
    live().drop();
    await settle(1001);
    expect(live().openChats).toMatchObject([{ sid: "s1", project: KEY, after: second.seq }]);
    expect(asked()).toBe(1);
  });
});

describe.each(["local", "server"] as const)("a phone, %s", (mode) => {
  const page = () => screen.queryByRole("region", { name: TASK });
  beforeEach(() => {
    vi.stubGlobal("innerWidth", 390);
    make(mode);
    window.dispatchEvent(new Event("resize"));
  });

  test("an opened chat takes the whole page, and the arrow goes back to the board", async () => {
    await open();
    openSession(service.panel, mode === "local" ? "shop-api" : KEY, TASK);
    await settle(1);
    expect(within(page()!).getByText("I read the plan")).toBeTruthy();
    expect(screen.getAllByRole("log")).toHaveLength(1);
    await fireEvent.click(within(page()!).getByRole("button", { name: "Back to the board" }));
    expect(page()).toBeNull();
    expect(service.panel.ui.drawer).toBe(false);
    expect(live().openChats).toHaveLength(1);
  });

  test("the drawer has the strip with the tabs: a title opens the page, a cross closes the tab", async () => {
    await open();
    openSession(service.panel, mode === "local" ? "shop-api" : KEY, TASK);
    await settle(1);
    await fireEvent.click(within(page()!).getByRole("button", { name: "Back to the board" }));
    await fireEvent.click(document.querySelector<HTMLElement>("[aria-controls=dock-steps]")!);
    await settle(1);
    expect(page()).toBeNull();
    await fireEvent.click(within(screen.getByRole("tablist", { name: "Consoles" })).getByRole("tab"));
    expect(page()).toBeTruthy();
    await getConsoles(service.panel).close(getConsoles(service.panel).tabs[0]!);
    await tick();
    expect(page()).toBeNull();
  });
});

test("on a touch screen Enter is a new line, and the button sends", async () => {
  vi.stubGlobal("matchMedia", (query: string) => ({ matches: query === "(pointer: coarse)", addEventListener: () => undefined, removeEventListener: () => undefined }));
  await openTask();
  await fireEvent.input(field(), { target: { value: "Go on" } });
  await fireEvent.keyDown(field(), { key: "Enter" });
  expect(field().value).toBe("Go on");
  await fireEvent.click(screen.getByRole("button", { name: "Send" }));
  await settle();
  expect(service.actions.at(-1)).toMatchObject({ action: "session_send" });
});
