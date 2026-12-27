import { cleanup, fireEvent, render, screen, within } from "@testing-library/svelte";
import { beforeEach, describe, expect, test, vi } from "vitest";
import { fakePanel, fixture } from "../fixtures/index.ts";
import { backButton, deviceScreen, resizeTo } from "../fixtures/phone.ts";
import { StoryService } from "../fixtures/service.ts";
import { press, settle, testPage } from "../fixtures/testing.ts";
import { toasts } from "../kit/toast.svelte.ts";
import type { Panel, PanelOptions } from "../lib/panel.svelte.ts";
import type { PanelState } from "../lib/types.ts";
import Frame from "./Frame.svelte";

testPage();
beforeEach(() => {
  vi.stubGlobal("ResizeObserver", class { observe() {} unobserve() {} disconnect() {} }); // jsdom has none
  resizeTo(360);
});

async function open(options: Partial<PanelOptions> = {}, state: PanelState = fixture("board", "server")): Promise<Panel> {
  const service = new StoryService(() => state);
  const panel = fakePanel({ ...service.routes, "POST /api/logout": () => ({}) }, { mode: "server", connections: service.connections, ...options });
  render(Frame, { panel });
  await settle();
  return panel;
}
const isPhone = () => document.documentElement.hasAttribute("data-phone");
const bar = () => screen.getByRole("navigation", { name: "Panel sections" });
const place = (name: RegExp) => within(bar()).getByRole<HTMLButtonElement>("button", { name });
const go = (name: RegExp) => press(name, bar());
const sheet = () => screen.queryByRole("dialog");
const shownPages = () => [...document.querySelectorAll<HTMLElement>("[id^='panel-']")].filter(({ hidden }) => !hidden).map(({ id }) => id);

describe("what is a phone", () => {
  test("a narrow window is one, and it ends with the window", async () => {
    const { ui } = await open();
    expect([ui.phone, isPhone()]).toEqual([true, true]);
    resizeTo(1440);
    await settle();
    expect([ui.phone, isPhone()]).toEqual([false, false]);
    expect(screen.getByRole("tablist", { name: "Panel sections" })).toBeTruthy();
    expect(screen.queryByRole("navigation", { name: "Panel sections" })).toBeNull();
  });

  test.each([
    ["a phone that is turned", 800, [360, 800], true, true],
    ["a tablet, also with its keyboard open", 1024, [768, 1024], true, false],
    ["a low window of a computer", 900, [1920, 1080], false, false],
    ["a small screen without touch", 800, [800, 480], false, false],
  ] as const)("%s", async (_, width, [side, other], touch, expected) => {
    deviceScreen(side, other, touch);
    vi.stubGlobal("innerHeight", 340);
    resizeTo(width);
    const { ui } = await open();
    expect([ui.phone, isPhone()]).toEqual([expected, expected]);
  });
});

describe("the bar", () => {
  test("every page of the server is at most two presses away", async () => {
    await open();
    await go(/^Events/);
    expect(shownPages()).toEqual(["panel-events"]);
    for (const [name, id] of [["Usage", "usage"], ["Nodes", "nodes"], ["Audit log", "audit"], ["Settings", "settings"]] as const) {
      await go(/^More/);
      await press(name, sheet()!);
      expect(sheet()).toBeNull();
      expect(shownPages()).toEqual([`panel-${id}`]);
      expect(place(/^More/).getAttribute("aria-current")).toBe("page");
    }
    await go(/^Tasks/);
    expect(shownPages()).toEqual(["panel-tasks"]);
  });

  test("the tab of a plugin is under More, with its name in the header", async () => {
    await open({ mode: "local" }, { ...fixture("board"), app_plugins: [{ id: "acme", name: "Acme Board", version: "1.0.0", state: "starting", tab: {} }] });
    await go(/^More/);
    await press("Acme Board", sheet()!);
    expect(shownPages()).toEqual(["panel-plugin:acme"]);
    expect(screen.getByRole("heading", { level: 1, name: "Acme Board" })).toBeTruthy();
  });

  test("Steps opens the drawer and closes it, and gets the focus back; a page closes the drawer", async () => {
    const { ui } = await open();
    await go(/Steps/);
    expect([ui.drawer, place(/Steps/).getAttribute("aria-expanded")]).toEqual([true, "true"]);
    await fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(ui.drawer).toBe(false);
    expect(document.activeElement).toBe(place(/Steps/));
    await go(/Steps/);
    await go(/Steps/);
    expect(ui.drawer).toBe(false);
    await go(/Steps/);
    await go(/^Events/);
    expect(ui.drawer).toBe(false);
    expect(shownPages()).toEqual(["panel-events"]);
  });

  test("the count of the steps that wait is there on every page", async () => {
    const state = fixture("board", "server");
    await open({}, state);
    const count = within(place(/Steps/)).getByTitle(/^Waiting for you: [1-9]/).title;
    await go(/^Events/);
    expect(within(place(/Steps/)).getByTitle(count)).toBeTruthy();
  });

  test("the way out is under More, on the server only", async () => {
    const reload = vi.fn();
    await open({ reload });
    await go(/^More/);
    await press("Log out");
    expect(reload).toHaveBeenCalledOnce();
  });
});

describe("the installation", () => {
  const offer = () => {
    const event = Object.assign(new Event("beforeinstallprompt"), { prompt: vi.fn(), userChoice: Promise.resolve() });
    window.dispatchEvent(event);
    return event;
  };

  test("the button is under More only while the browser offers it", async () => {
    await open();
    await go(/^More/);
    expect(screen.queryByRole("button", { name: "Install app" })).toBeNull();
    const { prompt } = offer();
    await settle();
    await press("Install app");
    expect(prompt).toHaveBeenCalledOnce();
    await go(/^More/);
    expect(screen.queryByRole("button", { name: "Install app" })).toBeNull();
  });

  test.each([[360, /home screen/], [1440, /Start menu/]])("at %d px the message names the right place", async (width, words) => {
    resizeTo(width);
    await open();
    window.dispatchEvent(new Event("appinstalled"));
    expect(toasts.text).toMatch(words);
  });
});

describe("the list of projects", () => {
  const openList = () => press(/^Projects: /);
  const pick = async (selector: string) => {
    await fireEvent.click(sheet()!.querySelector(selector)!);
    await settle();
  };

  test("a choice filters the board and closes the list, also the one that is there already", async () => {
    const { ui } = await open();
    await openList();
    await pick(".project-row .pick");
    const chosen = ui.project;
    expect(chosen).toBeTruthy();
    expect(sheet()).toBeNull();
    await openList();
    await pick(".project-row .pick");
    expect([ui.project, sheet()]).toEqual([chosen, null]);
    await openList();
    await press(/^All projects/, sheet()!);
    expect([ui.project, sheet()]).toEqual(["", null]);
    expect(screen.getByRole("button", { name: "Projects: All projects" })).toBeTruthy();
  });

  test("a group closes it too; folding a group and the order do not", async () => {
    const { ui } = await open();
    await openList();
    await fireEvent.change(within(sheet()!).getByLabelText("Project order"), { target: { value: "newest" } });
    await pick(".group .toggle");
    expect(ui.projectSort).toBe("newest");
    expect(sheet()).not.toBeNull();
    await pick(".group .pick");
    expect(ui.group).toBeTruthy();
    expect(sheet()).toBeNull();
  });

  test("the buttons of a row close it: their windows would open under it", async () => {
    await open();
    await openList();
    await fireEvent.click(within(sheet()!).getAllByRole("button", { name: /^Project settings / })[0]!);
    await settle();
    expect(screen.queryByLabelText("Project order")).toBeNull();
    expect(screen.getByRole("dialog", { name: /^Project settings/ })).toBeTruthy();
    cleanup();
    const { ui } = await open();
    await openList();
    await fireEvent.click(within(sheet()!).getAllByRole("button", { name: /^Give a task to/ })[0]!);
    await settle();
    expect([sheet(), ui.chatPage]).toEqual([null, true]);
  });
});

describe("back", () => {
  test("it closes one layer at a time, the last one first, then it is the browser's again", async () => {
    const back = backButton();
    const { ui } = await open();
    expect(back()).toBe(false);
    await go(/Steps/);
    await go(/^More/);
    expect(back()).toBe(true);
    await settle();
    expect([sheet(), ui.drawer]).toEqual([null, true]);
    expect(back()).toBe(true);
    await settle();
    expect(ui.drawer).toBe(false);
    expect(back()).toBe(false);
  });

  test("on a computer it is not touched", async () => {
    const back = backButton();
    resizeTo(1200);
    const { ui } = await open();
    ui.drawer = true;
    await settle();
    expect(back()).toBe(false);
    expect(ui.drawer).toBe(true);
  });
});
