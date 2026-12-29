import { fireEvent, render, screen } from "@testing-library/svelte";
import { flushSync, tick } from "svelte";
import { beforeEach, describe, expect, test, vi } from "vitest";
import { setLang } from "../lib/lang.svelte.ts";
import Choices from "./Choices.svelte";
import ContextMenu from "./ContextMenu.svelte";
import Dialog from "./Dialog.svelte";
import ListBox from "./ListBox.svelte";
import Menu, { type MenuItem } from "./Menu.svelte";
import OptionCards from "./OptionCards.svelte";
import Segments from "./Segments.svelte";
import Toast from "./Toast.svelte";
import { toast, toastError, toasts } from "./toast.svelte.ts";

const press = (key: string, more: object = {}) => fireEvent.keyDown(document.activeElement!, { key, ...more });

beforeEach(() => {
  setLang("en");
  Element.prototype.scrollIntoView = () => undefined; // jsdom has no layout
});

describe("menu", () => {
  const run = vi.fn();
  const open = async () => {
    run.mockClear();
    render(Menu, { label: "Actions", items: [{ label: "First", run }, { label: "Off", disabled: true, run }, "separator", { label: "Last", run }] });
    await fireEvent.click(screen.getByRole("button", { name: "Actions" }));
    await tick();
  };
  const focused = () => document.activeElement?.textContent?.trim();

  test("opens on the first item, the arrows skip a disabled one and go around", async () => {
    await open();
    expect(focused()).toBe("First");
    await press("ArrowDown");
    expect(focused()).toBe("Last");
    await press("ArrowDown");
    expect(focused()).toBe("First");
    await press("End");
    expect(focused()).toBe("Last");
    await press("Home");
    expect(focused()).toBe("First");
  });

  test("Escape closes it and gives the focus back", async () => {
    await open();
    await press("Escape");
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Actions" }));
  });

  test("a press outside closes it, an item runs and closes it", async () => {
    await open();
    await fireEvent.mouseDown(document.body);
    expect(screen.queryByRole("menu")).toBeNull();

    await fireEvent.click(screen.getByRole("button", { name: "Actions" }));
    await fireEvent.click(screen.getByRole("menuitem", { name: "Last" }));
    expect(run).toHaveBeenCalledOnce();
    expect(screen.queryByRole("menu")).toBeNull();
  });
});

describe("submenu", () => {
  const leaf = vi.fn();
  const onclose = vi.fn();
  const onpoint = vi.fn();
  const subFirst: MenuItem = { label: "Dock left", run: leaf };
  const subSecond: MenuItem = { label: "Dock right", run: leaf };
  const subItems: MenuItem[] = [subFirst, { label: "Disabled sub", disabled: true, run: leaf }, "separator", subSecond];

  const open = (extra: MenuItem[] = []) => {
    leaf.mockClear();
    onclose.mockClear();
    onpoint.mockClear();
    return render(ContextMenu, {
      label: "Tab", x: 100, y: 100, onclose, onpoint,
      items: [{ label: "Pin", run: leaf }, "separator", { label: "Move", items: subItems }, ...extra],
    });
  };
  const focused = () => document.activeElement?.textContent?.trim();

  test("opens with ArrowRight, Enter, and Space; navigates inside; ArrowLeft and Escape close only the submenu; Tab closes all", async () => {
    open();
    const trigger = screen.getByRole("menuitem", { name: "Move" });
    expect(trigger.getAttribute("aria-haspopup")).toBe("menu");
    expect(trigger.getAttribute("aria-expanded")).toBe("false");

    await press("ArrowDown");
    expect(document.activeElement).toBe(trigger);

    for (const key of ["ArrowRight", "Enter", " "] as const) {
      await press(key);
      await tick();
      expect(trigger.getAttribute("aria-expanded")).toBe("true");
      expect(screen.getByRole("menu", { name: "Move" })).toBeTruthy();
      expect(focused()).toBe("Dock left");

      await press("ArrowDown");
      expect(focused()).toBe("Dock right");
      expect(onpoint).toHaveBeenLastCalledWith(subSecond);
      await press("ArrowUp");
      expect(focused()).toBe("Dock left");
      await press("End");
      expect(focused()).toBe("Dock right");
      await press("Home");
      expect(focused()).toBe("Dock left");

      await press(key === "ArrowRight" ? "ArrowLeft" : "Escape");
      await tick();
      expect(trigger.getAttribute("aria-expanded")).toBe("false");
      expect(screen.queryByRole("menu", { name: "Move" })).toBeNull();
      expect(document.activeElement).toBe(trigger);
      expect(onclose).not.toHaveBeenCalled();
      expect(onpoint).toHaveBeenLastCalledWith(null);
    }

    await press("ArrowRight");
    await tick();
    await press("Tab");
    expect(onclose).toHaveBeenCalledExactlyOnceWith(false);
  });

  test("opens on hover after pointer movement, respects grace delay, forwards onpoint, and runs leaf action", async () => {
    vi.useFakeTimers();
    try {
      open();
      const trigger = screen.getByRole("menuitem", { name: "Move" });
      await fireEvent.pointerEnter(trigger); // stationary pointer on open
      expect(screen.queryByRole("menu", { name: "Move" })).toBeNull();

      await fireEvent.pointerMove(trigger);
      await tick();
      const sub = screen.getByRole("menu", { name: "Move" });
      expect(sub).toBeTruthy();

      await fireEvent.pointerLeave(trigger);
      vi.advanceTimersByTime(50);
      await fireEvent.pointerEnter(sub.parentElement!);
      vi.advanceTimersByTime(200);
      expect(screen.getByRole("menu", { name: "Move" })).toBeTruthy();

      await fireEvent.pointerMove(screen.getByRole("menuitem", { name: "Dock left" }));
      expect(onpoint).toHaveBeenLastCalledWith(subFirst);

      await fireEvent.pointerLeave(sub.parentElement!);
      vi.advanceTimersByTime(200);
      await tick();
      expect(screen.queryByRole("menu", { name: "Move" })).toBeNull();
      expect(onpoint).toHaveBeenLastCalledWith(null);

      await fireEvent.click(trigger);
      await tick();
      await fireEvent.click(screen.getByRole("menuitem", { name: "Dock right" }));
      expect(leaf).toHaveBeenCalledOnce();
      expect(onclose).toHaveBeenCalledExactlyOnceWith(true);
    } finally {
      vi.useRealTimers();
    }
  });

  test("ignores disabled submenu triggers on hover, click, and keyboard", async () => {
    open([{ label: "Locked", disabled: true, items: subItems }]);
    const locked = screen.getByRole("menuitem", { name: "Locked" });
    expect(locked.getAttribute("aria-haspopup")).toBe("menu");
    expect(locked.getAttribute("aria-expanded")).toBe("false");
    await fireEvent.pointerMove(locked);
    await fireEvent.click(locked);
    await fireEvent.keyDown(locked, { key: "ArrowRight" });
    expect(screen.queryByRole("menu", { name: "Locked" })).toBeNull();
  });

  test("flips to the left when the right viewport edge lacks space", async () => {
    vi.stubGlobal("innerWidth", 1000);
    vi.stubGlobal("innerHeight", 800);
    const widthSpy = vi.spyOn(HTMLElement.prototype, "offsetWidth", "get").mockReturnValue(230);
    const heightSpy = vi.spyOn(HTMLElement.prototype, "offsetHeight", "get").mockReturnValue(200);
    try {
      open();
      const trigger = screen.getByRole("menuitem", { name: "Move" });
      vi.spyOn(trigger, "getBoundingClientRect").mockReturnValue({
        left: 760, right: 990, top: 100, bottom: 136, width: 230, height: 36, x: 760, y: 100, toJSON: () => ({}),
      });
      await fireEvent.click(trigger);
      await tick();
      const place = screen.getByRole("menu", { name: "Move" }).parentElement!;
      expect(place.style.left).toBe("532px");
    } finally {
      widthSpy.mockRestore();
      heightSpy.mockRestore();
      vi.unstubAllGlobals();
    }
  });
});

describe("dialog", () => {
  test("takes the focus, keeps Tab inside and gives the focus back", async () => {
    const before = document.body.appendChild(document.createElement("button"));
    before.focus();
    const { unmount } = render(Dialog, { title: "Sure?", submit: "Yes", onclose: () => undefined });
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Yes" }));
    await press("Tab");
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Close" }));
    await press("Tab", { shiftKey: true });
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Yes" }));
    unmount();
    expect(document.activeElement).toBe(before);
    before.remove();
  });

  test("closes on Escape and on a press outside, not on a press inside", async () => {
    const onclose = vi.fn();
    render(Dialog, { title: "Sure?", submit: "Yes", onclose });
    await fireEvent.mouseDown(screen.getByRole("dialog"));
    expect(onclose).not.toHaveBeenCalled();
    await fireEvent.mouseDown(screen.getByRole("dialog").parentElement!);
    await press("Escape");
    expect(onclose).toHaveBeenCalledTimes(2);
  });

  test("stays open with the error that the submit returned or threw, closes after a success", async () => {
    const onclose = vi.fn();
    const onsubmit = vi.fn<() => Promise<void | string>>();
    render(Dialog, { title: "Sure?", submit: "Yes", onclose, onsubmit });
    const yes = screen.getByRole("button", { name: "Yes" });

    onsubmit.mockResolvedValueOnce("Too late");
    await fireEvent.click(yes);
    expect((await screen.findByRole("alert")).textContent).toBe("Too late");

    onsubmit.mockRejectedValueOnce(new Error("no answer"));
    await fireEvent.click(yes);
    await vi.waitFor(() => expect(screen.getByRole("alert").textContent).toBe("no answer"));
    expect(onclose).not.toHaveBeenCalled();

    onsubmit.mockResolvedValueOnce();
    await press("Enter", { ctrlKey: true });
    await vi.waitFor(() => expect(onclose).toHaveBeenCalledOnce());
  });

  test("a second press while the submit runs does nothing", async () => {
    let finish = () => {};
    const onsubmit = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)));
    render(Dialog, { title: "Sure?", submit: "Yes", onclose: () => undefined, onsubmit });
    await fireEvent.click(screen.getByRole("button", { name: "Yes" }));
    await press("Enter", { ctrlKey: true });
    expect(onsubmit).toHaveBeenCalledOnce();
    finish();
  });
});

describe("toast", () => {
  const shown = () => toasts.shown;

  test("a plain one goes after 2.6 s, an error after 6 s, one with undo after 15 s", () => {
    vi.useFakeTimers();
    for (const [show, ms] of [[() => toast("a"), 2600], [() => toastError("b"), 6000], [() => toast("c", { label: "Undo", run: () => undefined }), 15_000]] as const) {
      show();
      vi.advanceTimersByTime(ms - 1);
      expect(shown()).toBe(true);
      vi.advanceTimersByTime(1);
      expect(shown()).toBe(false);
    }
    vi.useRealTimers();
  });

  test("a new one starts its own time and drops the old undo", () => {
    vi.useFakeTimers();
    toastError("old");
    vi.advanceTimersByTime(5000);
    toast("new");
    vi.advanceTimersByTime(2000);
    expect(toasts.text).toBe("new");
    expect(shown()).toBe(true);
    vi.useRealTimers();
  });

  test("undo runs once and hides it", async () => {
    render(Toast);
    const run = vi.fn();
    flushSync(() => toast("Paused", { label: "Undo", run }));
    await fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    expect(run).toHaveBeenCalledOnce();
    expect(shown()).toBe(false);
    expect(screen.queryByRole("button", { name: "Undo" })).toBeNull();
  });
});

test("choices: an arrow selects the next one that can be selected", async () => {
  const onchange = vi.fn();
  render(Choices, { label: "Level", value: "a", onchange, options: [{ value: "a", label: "A" }, { value: "b", label: "B", off: true }, { value: "c", label: "C" }] });
  screen.getByRole("radio", { name: "A" }).focus();
  await press("ArrowRight");
  expect(onchange).toHaveBeenCalledExactlyOnceWith("c");
});

test("list box: typing filters, Enter takes the found option or the typed text", async () => {
  const onchange = vi.fn();
  render(ListBox, { label: "Model", search: "Find", free: true, value: "", onchange, options: [{ value: "large-4", label: "Large 4" }, { value: "small-4", label: "Small 4" }] });
  const open = async (text: string) => {
    await fireEvent.click(screen.getByRole("button"));
    await tick();
    await fireEvent.input(screen.getByRole("combobox"), { target: { value: text } });
  };
  await open("small");
  expect(screen.getAllByRole("option")).toHaveLength(1);
  await press("Enter");
  expect(onchange).toHaveBeenLastCalledWith("small-4");
  await open("custom-1");
  await press("Enter");
  expect(onchange).toHaveBeenLastCalledWith("custom-1");
});

test("list box: `free` decides which text can be taken, and the note stays under the list", async () => {
  const onchange = vi.fn();
  render(ListBox, { label: "Model", search: "Find", free: (text: string) => text.includes("/"), note: "Models of this computer", empty: (query: string) => `No ${query}`, value: "", onchange,
    options: [{ value: "a/large", label: "a/large" }] });
  await fireEvent.click(screen.getByRole("button"));
  await tick();
  const type = (value: string) => fireEvent.input(screen.getByRole("combobox"), { target: { value } });
  await type("new");
  expect(screen.getByText("No new")).toBeTruthy();
  expect(screen.getByText("Models of this computer")).toBeTruthy();
  expect(screen.queryByRole("option")).toBeNull();
  await press("Enter");
  expect(onchange).not.toHaveBeenCalled();
  await type("b/new");
  await fireEvent.click(screen.getByRole("option", { name: "Use “b/new”" }));
  expect(onchange).toHaveBeenCalledExactlyOnceWith("b/new");
});

test("option cards: a disabled group changes nothing, the arrows move in an enabled one", async () => {
  const onchange = vi.fn();
  const props = { label: "Channel", value: "a", row: true, onchange, options: [{ value: "a", label: "A" }, { value: "b", label: "B" }] };
  const { rerender } = render(OptionCards, { ...props, disabled: true });
  screen.getByRole("radio", { name: "B" }).click();
  expect(onchange).not.toHaveBeenCalled();
  await rerender({ ...props, disabled: false });
  screen.getByRole("radio", { name: "A" }).focus();
  await press("ArrowDown");
  expect(onchange).toHaveBeenCalledExactlyOnceWith("b");
});

test("segments: one stop for Tab, a press on the chosen one is no change", async () => {
  const onchange = vi.fn();
  render(Segments, { label: "Period", value: "7", onchange, options: [{ value: "7", label: "Week" }, { value: "30", label: "Month" }] });
  expect(screen.getAllByRole("radio").map((one) => one.tabIndex)).toEqual([0, -1]);
  await fireEvent.click(screen.getByRole("radio", { name: "Week" }));
  expect(onchange).not.toHaveBeenCalled();
  await fireEvent.click(screen.getByRole("radio", { name: "Month" }));
  expect(onchange).toHaveBeenCalledExactlyOnceWith("30");
});

test("windows over each other: a key goes to the upper one, also when nothing has the focus", async () => {
  const [lower, upper] = [vi.fn(), vi.fn()];
  render(Dialog, { title: "Settings", submit: "Save", onclose: lower });
  const { unmount } = render(Dialog, { title: "Sure?", submit: "Yes", onclose: upper });
  await press("Escape");
  (document.activeElement as HTMLElement).blur();
  await press("Escape");
  expect([lower.mock.calls.length, upper.mock.calls.length]).toEqual([0, 2]);
  await press("Tab");
  expect(screen.getByRole("dialog", { name: "Sure?" }).contains(document.activeElement)).toBe(true);
  unmount();
  expect(document.activeElement).toBe(screen.getByRole("button", { name: "Save" }));
  await press("Escape");
  expect(lower).toHaveBeenCalledOnce();
});
