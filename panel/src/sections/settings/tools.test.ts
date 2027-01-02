import { fireEvent, screen, within } from "@testing-library/svelte";
import { beforeEach, describe, expect, test, vi } from "vitest";
import { answer, json } from "../../fixtures/index.ts";
import { enrichTool, settingsRoutes } from "../../fixtures/settings.ts";
import { button, field, nextState, openSection, press, settle, testPage, type } from "../../fixtures/testing.ts";
import { toasts } from "../../kit/toast.svelte.ts";
import { setLang } from "../../lib/lang.svelte.ts";
import { SettingsPage, SettingsWindows, type Tool, type ToolsAnswer } from "./index.ts";

testPage();
let sent: Record<string, unknown>[];
beforeEach(() => void (sent = []));
const actions = (...names: string[]) => sent.filter(({ action }) => names.includes(String(action)));
const states = (): ToolsAnswer => {
  const raw = answer("toolsStates") as ToolsAnswer;
  return { ...raw, tools: raw.tools.map(enrichTool) };
};
const change = (id: string, more: Partial<Tool>): ToolsAnswer => ({ ...states(), tools: states().tools.map((tool) => (tool.id === id ? { ...tool, ...more } : tool)) });
const open = (handlers: Parameters<typeof settingsRoutes>[0] = {}) => openSection(SettingsPage, settingsRoutes({ get_tools: states, ...handlers }, sent), { tab: "settings" });
const row = (name: string) => screen.getByRole("group", { name });
const buttons = (name: string) => within(row(name)).queryAllByRole("button").map((one) => one.textContent!.trim());

describe("the rows", () => {
  test("each state has its buttons", async () => {
    await open();
    expect(buttons("opencode")).toEqual(["Refresh the model list", "Check", "Disable"]);
    expect(buttons("Codex")).toEqual(["Enable"]);
    expect(buttons("Qwen Code")).toEqual(["Check again", "Copy"]);
    expect(buttons("Antigravity CLI")).toEqual(["Sign in", "Check again"]);
    expect(buttons("Cursor CLI")).toEqual(["Retry", "Disable"]);
    expect(buttons("Aider")).toEqual(["Check", "Disable", "Remove"]);
  });

  test("the buttons send the tool, and the row shows the answer", async () => {
    await open({ set_tool: () => change("codex", { state: "ok" }), check_tool: () => change("qwen", { state: "error", error: "cannot start" }) });
    await press("Enable", row("Codex"));
    expect(buttons("Codex")).toContain("Disable");
    await press("Check again", row("Qwen Code"));
    expect(row("Qwen Code").textContent).toContain("cannot start");
    await press("Refresh the model list", row("opencode"));
    expect(actions("set_tool", "check_tool", "refresh_tool_models")).toEqual([
      { action: "set_tool", id: "codex", enabled: true }, { action: "check_tool", id: "qwen" }, { action: "refresh_tool_models", id: "opencode" },
    ]);
  });

  test("only the row that is checked waits, and a failure is said", async () => {
    let fail = () => {};
    await open({ check_tool: () => new Promise((resolve) => (fail = () => resolve(json({ error: "timed out" }, 500)))) });
    await press("Check", row("opencode"));
    expect(buttons("opencode")).toEqual(["Checking…"]);
    expect(buttons("Codex")).toEqual(["Enable"]);
    fail();
    await settle();
    expect(toasts.text).toBe("timed out");
    expect(buttons("opencode")).toContain("Check");
  });

  test("after a sign-in the next focus of the window checks that tool once", async () => {
    await open();
    window.dispatchEvent(new Event("focus"));
    await settle();
    expect(actions("check_tool")).toEqual([]);
    await press("Sign in", row("Antigravity CLI"));
    expect(actions("tool_login")).toEqual([{ action: "tool_login", id: "antigravity" }]);
    window.dispatchEvent(new Event("focus"));
    window.dispatchEvent(new Event("focus"));
    await settle();
    expect(actions("check_tool")).toEqual([{ action: "check_tool", id: "antigravity" }]);
  });

  test("a tool of the user is removed after a question", async () => {
    await open({ remove_tool: () => ({ ...states(), tools: states().tools.filter(({ custom }) => !custom) }) });
    await press("Remove", row("Aider"));
    await press("Cancel");
    expect(actions("remove_tool")).toEqual([]);
    await press("Remove", row("Aider"));
    await press("Remove", screen.getByRole("dialog"));
    expect(screen.queryByRole("group", { name: "Aider" })).toBeNull();
  });

  test("the install command is copied; without access to the clipboard that is said", async () => {
    const writeText = vi.fn(async () => {});
    vi.stubGlobal("navigator", { clipboard: { writeText } });
    await open();
    await press("Copy", row("Qwen Code"));
    expect(writeText).toHaveBeenCalledWith(states().tools.find(({ id }) => id === "qwen")!.install);
    expect(button("Copied")).toBeTruthy();
    await settle(1500);
    writeText.mockRejectedValueOnce(new Error("denied"));
    await press("Copy", row("Qwen Code"));
    expect(toasts.text).toBe("Could not copy");
  });

  test("long model lists can be expanded and collapsed", async () => {
    const models = ["m1", "m2", "m3", "m4", "m5", "m6", "m7", "m8"];
    await open({ get_tools: () => change("opencode", { models }) });
    const card = row("opencode");
    expect(card.textContent).toContain("8 models");
    expect(card.textContent).toContain("m6");
    expect(card.textContent).not.toContain("m7");
    const more = within(card).getByRole("button", { name: "2 more" });
    expect(more.getAttribute("aria-expanded")).toBe("false");
    await press("2 more", card);
    expect(card.textContent).toContain("m7");
    expect(card.textContent).toContain("m8");
    const less = within(card).getByRole("button", { name: "Show less" });
    expect(less.getAttribute("aria-expanded")).toBe("true");
    await press("Show less", card);
    expect(card.textContent).not.toContain("m7");
    expect(within(card).getByRole("button", { name: "2 more" }).getAttribute("aria-expanded")).toBe("false");
  });
});

describe("the plugin", () => {
  test("Claude Code: an update under the name of the harness, then a check for the version", async () => {
    await open({
      get_tools: () => change("claude", { plugin: { installed: true, version: "1", latest: "2" } }),
      update_plugin: () => ({ output: "2 files" }),
      check_tool: () => change("claude", { plugin: { installed: true, version: "2", latest: "2" } }),
    });
    expect(row("Claude Code").textContent).toContain("installed · 1 · outdated");
    const updateBtn = within(row("Claude Code")).getByRole<HTMLButtonElement>("button", { name: "Update plugin" });
    expect(updateBtn.disabled).toBe(false);
    expect(updateBtn.classList.contains("primary")).toBe(true);
    await press("Update plugin", row("Claude Code"));
    expect(actions("update_plugin", "check_tool")).toEqual([{ action: "update_plugin", harness: "claude-code" }, { action: "check_tool", id: "claude" }]);
    expect(row("Claude Code").textContent).toContain("updated · 2");
    expect(row("Claude Code").textContent).not.toContain("2 files");
    expect(updateBtn.disabled).toBe(true);
    expect(updateBtn.classList.contains("primary")).toBe(false);
  });

  test("Codex install hides raw command output and switches the button to Update plugin after re-check", async () => {
    await open({
      get_tools: () => change("codex", { state: "ok", plugin: { installed: false, latest: "2.5.7" } }),
      install_plugin: () => ({ output: "codex plugin add takt@takt-local: {\"pluginId\":\"takt@takt-local\"}" }),
      check_tool: () => change("codex", { state: "ok", plugin: { installed: true, version: "2.5.7", latest: "2.5.7" } }),
    });
    await press("Install", row("Codex"));
    expect(actions("install_plugin", "check_tool")).toEqual([{ action: "install_plugin", harness: "codex" }, { action: "check_tool", id: "codex" }]);
    expect(row("Codex").textContent).toContain("installed · 2.5.7");
    expect(row("Codex").textContent).not.toContain("pluginId");
    expect(buttons("Codex")).toContain("Update plugin");
    expect(buttons("Codex")).not.toContain("Install");
    const updateBtn = within(row("Codex")).getByRole<HTMLButtonElement>("button", { name: "Update plugin" });
    expect(updateBtn.disabled).toBe(true);
    expect(updateBtn.classList.contains("primary")).toBe(false);
  });

  test("Update plugin stays enabled with default variant when latest version is unknown", async () => {
    await open({
      get_tools: () => change("claude", { plugin: { installed: true, version: "1.0.0" } }),
    });
    const updateBtn = within(row("Claude Code")).getByRole<HTMLButtonElement>("button", { name: "Update plugin" });
    expect(updateBtn.disabled).toBe(false);
    expect(updateBtn.classList.contains("primary")).toBe(false);
  });

  test("install reports an error when the re-check still finds no plugin", async () => {
    await open({
      get_tools: () => change("codex", { state: "ok", plugin: { installed: false, latest: "2.5.7" } }),
      install_plugin: () => ({ output: "ok" }),
      check_tool: () => change("codex", { state: "ok", plugin: { installed: false, latest: "2.5.7" } }),
    });
    await press("Install", row("Codex"));
    expect(row("Codex").textContent).toContain("plugin was not detected");
    expect(buttons("Codex")).toContain("Install");
  });

  test("Claude Code installs it itself: a command, no button", async () => {
    await open({ get_tools: () => change("claude", { plugin: { installed: false } }) });
    expect(row("Claude Code").textContent).toContain("claude plugin install takt@takt-local");
    expect(buttons("Claude Code")).not.toContain("Install");
  });

  test("another tool installs it with a button, and a failure stays in the row", async () => {
    await open({ get_tools: () => change("opencode", { plugin: { installed: false } }), install_plugin: () => json({ error: "no rights" }, 500) });
    await press("Install", row("opencode"));
    expect(actions("install_plugin")).toEqual([{ action: "install_plugin", harness: "opencode" }]);
    expect(within(row("opencode")).getByText("no rights")).toBeTruthy();
    expect(actions("check_tool")).toEqual([]);
  });
});

describe("another CLI", () => {
  test("needs a name and a command; a refusal marks its field and keeps the text", async () => {
    let works = false;
    await open({ add_tool: () => (works ? states() : json({ error: "no group in the expression", field: "session_re" }, 400)) });
    await press("+ Add another CLI");
    expect(document.activeElement).toBe(field("Name"));
    expect(button("Add and check").disabled).toBe(true);
    await type(field("Name"), "My CLI");
    await type(field("Run command"), "mycli {prompt}");
    await press("Add and check");
    expect(screen.getByRole("alert").textContent).toBe("no group in the expression");
    expect(field(/^Session id/).getAttribute("aria-invalid")).toBe("true");
    expect(field("Name").value).toBe("My CLI");
    await type(field(/^Session id/), "id: (.+)");
    expect(screen.queryByRole("alert")).toBeNull();
    works = true;
    await press("Add and check");
    expect(actions("add_tool").at(-1)).toEqual({ action: "add_tool", name: "My CLI", run: "mycli {prompt}", models: "", resume: "", session_re: "id: (.+)" });
    expect(screen.queryByLabelText("Run command")).toBeNull();
  });

  test("the form survives a snapshot, a new list, another tab and another language", async () => {
    const panel = await open();
    await press("+ Add another CLI");
    const input = field("Name");
    await type(input, "My CLI");
    await nextState(panel);
    panel.ui.tab = "tasks";
    await settle();
    panel.ui.tab = "settings";
    setLang("ru");
    await settle();
    expect(field("Название")).toBe(input);
    expect(input.value).toBe("My CLI");
  });
});

describe("the wizard of the first run", () => {
  const wizard = (get_tools: () => object = () => answer("toolsSetup"), more: Parameters<typeof settingsRoutes>[0] = {}, options: Parameters<typeof openSection>[2] = {}) =>
    openSection(SettingsWindows, settingsRoutes({ get_tools, ...more }, sent), options);
  const box = (name: RegExp) => field(name);

  test("offers the found tools: those that work are chosen, those that a role needs cannot be taken away", async () => {
    await wizard();
    expect(screen.getAllByRole("checkbox")).toHaveLength(4);
    expect([box(/Claude Code/).checked, box(/Claude Code/).disabled]).toEqual([true, true]);
    expect([box(/Codex/).checked, box(/Codex/).disabled]).toEqual([false, false]);
    await fireEvent.click(box(/Codex/));
    await press("Enable the selected");
    expect(actions("finish_tools_setup")).toEqual([{ action: "finish_tools_setup", enable: ["claude", "opencode", "codex"] }]);
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  test("a failed save keeps the window; Later then finishes without a choice", async () => {
    let works = false;
    await wizard(undefined, { finish_tools_setup: () => (works ? answer("tools") : json({ error: "read-only" }, 500)) });
    await press("Enable the selected");
    expect(screen.getByRole("alert").textContent).toBe("read-only");
    works = true;
    await press("Later");
    expect(actions("finish_tools_setup").at(-1)).toEqual({ action: "finish_tools_setup" });
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  test("Escape is Later too", async () => {
    await wizard();
    await fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await settle();
    expect(actions("finish_tools_setup")).toEqual([{ action: "finish_tools_setup" }]);
  });

  test("no tools: two commands to install, nothing to enable", async () => {
    await wizard(() => ({ setup_done: false, tools: answer("toolsSetup").tools.map((tool) => ({ ...tool, state: "missing" })) }));
    expect(screen.queryAllByRole("checkbox")).toEqual([]);
    expect(screen.getByText("npm install -g @anthropic-ai/claude-code")).toBeTruthy();
    expect(button("Enable the selected").disabled).toBe(true);
  });

  test("does not open when it is done, in a console window and on the server", async () => {
    await wizard(() => answer("tools"));
    expect(screen.queryByRole("dialog")).toBeNull();
    sent.length = 0;
    await wizard(undefined, {}, { terminal: "1" });
    await wizard(undefined, {}, { mode: "server" });
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(sent).toEqual([]);
  });
});
