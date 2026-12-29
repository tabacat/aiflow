import { fireEvent, screen, within } from "@testing-library/svelte";
import { beforeEach, describe, expect, test } from "vitest";
import { fixture, json } from "../../../fixtures/index.ts";
import { pluginsAnswer, settingsRoutes } from "../../../fixtures/settings.ts";
import { button, field, nextState, openSection, press, settle, testPage, type } from "../../../fixtures/testing.ts";
import { toasts } from "../../../kit/toast.svelte.ts";
import { SettingsPage } from "../index.ts";
import type { Tool } from "../types.ts";
import type { CliChoice } from "./agentCli.ts";
import type { AppPlugin, PluginPackage } from "./types.ts";

testPage();
let sent: Record<string, unknown>[];
beforeEach(() => void (sent = []));
const actions = (...names: string[]) => sent.filter(({ action }) => names.includes(String(action)));
const open = (handlers: Parameters<typeof settingsRoutes>[0] = {}, options: Parameters<typeof openSection>[2] = {}) =>
  openSection(SettingsPage, settingsRoutes(handlers, sent), { tab: "settings", ...options });
const card = () => screen.getByRole("region", { name: /^Plugins/ });
const row = (name = "Acme Board") => within(card()).getByRole("group", { name });
const buttons = (name?: string) => within(row(name)).getAllByRole("button").map((one) => one.textContent!.trim()).filter(Boolean);
const board = pluginsAnswer().plugins[0]!;
const withBoard = (changes: Partial<AppPlugin>) => () => ({ ...pluginsAnswer(), plugins: [{ ...board, ...changes }] });
const update = (more: Partial<PluginPackage>) => () => ({
  package: { ask: false, token: "t2", id: board.id, name: board.name, version: "1.3.0", from: "1.2.0", source: board.source, rights: ["secrets"], critical: [], added: [], touches: [], ...more },
});

describe("an installed plugin", () => {
  test("each state says what it is and gives its buttons", async () => {
    const states: [Partial<AppPlugin>, string, string[]][] = [
      [{ state: "running", latest: "1.3.0" }, "running", ["Update to 1.3.0", "Log", "Remove"]],
      [{ state: "failed", error: "the board is closed" }, "the board is closed", ["Start again", "Log", "Remove"]],
      [{ state: "consent", latest: "1.3.0" }, "The old one runs until then", ["See what is new", "Log", "Remove"]],
      [{ state: "incompatible", error: "Update aiflow." }, "Update aiflow.", ["Log", "Remove"]],
    ];
    let now: Partial<AppPlugin> = {};
    await open({ get_app_plugins: () => withBoard(now)(), refresh_app_plugins: () => withBoard(now)() });
    for (const [changes, text, expected] of states) {
      now = changes;
      await press("Check for updates", card());
      expect(row().textContent).toContain(text);
      expect(buttons()).toEqual(expected);
    }
  });

  test("the switch, the restart and the removal with the data", async () => {
    await open({ restart_app_plugin: withBoard({}) });
    await fireEvent.click(within(row()).getByRole("switch"));
    await settle();
    expect(row().textContent).toContain("off");
    await press("Remove", row());
    await fireEvent.click(field(/Delete its data and keys too/));
    await press("Remove", screen.getByRole("dialog"));
    expect(within(card()).queryByRole("group")).toBeNull();
    expect(actions("enable_app_plugin", "remove_app_plugin")).toEqual([
      { action: "enable_app_plugin", id: "acme-board", enabled: false }, { action: "remove_app_plugin", id: "acme-board", data: true },
    ]);
  });

  const limit = () => field(/^Unfinished tasks at the same time/);
  const setLimit = async (value: string) => {
    await type(limit(), value);
    await fireEvent.change(limit());
    await settle();
  };

  test("the largest number of its tasks is saved on change; a refusal stays by the field with the number", async () => {
    let works = false;
    await open({ set_app_plugin_task_limit: ({ value }) => (works ? withBoard({ task_limit: Number(value) })() : json({ error: "a whole number from 1 to 100 is needed" }, 400)) });
    expect(limit().value).toBe("10");
    await setLimit("0");
    expect(within(row()).getByRole("alert").textContent).toBe("a whole number from 1 to 100 is needed");
    expect(limit().value).toBe("0");
    works = true;
    await setLimit("3");
    expect(within(row()).queryByRole("alert")).toBeNull();
    expect(limit().value).toBe("3");
    expect(actions("set_app_plugin_task_limit")).toEqual([0, 3].map((value) => ({ action: "set_app_plugin_task_limit", id: "acme-board", value })));
  });

  test("a plugin that cannot queue tasks has no such field", async () => {
    await open({ get_app_plugins: withBoard({ rights: ["secrets"], task_limit: undefined }) });
    expect(row().textContent).toContain("keep its own keys");
    expect(within(row()).queryByRole("spinbutton")).toBeNull();
  });

  test("the log opens in a window", async () => {
    await open();
    await press("Log", row());
    expect(within(screen.getByRole("dialog", { name: "Log of Acme Board" })).getByText(/hello/)).toBeTruthy();
    await press("Close", screen.getByRole("dialog"));
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  test("a new state of a plugin in the snapshot reads the list again, the same one does not", async () => {
    let now: AppPlugin["state"] = "starting";
    const state = () => ({ ...fixture("board"), app_plugins: [{ id: "acme-board", name: "Acme Board", version: "1.2.0", state: now }] });
    const panel = await open({ get_app_plugins: () => withBoard({ state: now })() }, { state });
    const before = actions("get_app_plugins").length;
    await nextState(panel);
    expect(actions("get_app_plugins")).toHaveLength(before);
    now = "running";
    await nextState(panel);
    await settle();
    expect(actions("get_app_plugins")).toHaveLength(before + 1);
    expect(row().textContent).toContain("running");
  });

  test("another language reads the list again: it has the names and descriptions in it", async () => {
    let language: "en" | "ru" = "en";
    const state = () => ({ ...fixture("board"), lang: language });
    const panel = await open({}, { state });
    const before = actions("get_app_plugins").length;
    language = "ru";
    await nextState(panel);
    await settle();
    expect(actions("get_app_plugins")).toHaveLength(before + 1);
  });
});

describe("the consent", () => {
  test("an install shows the rights and what the code reaches; nothing is installed before it", async () => {
    await open();
    await press("Install…", card());
    const dialog = screen.getByRole("dialog", { name: "Install Time Report 2.0.1?" });
    expect(dialog.textContent).toContain("keep its own keys and passwords");
    expect(dialog.textContent).toContain("the network, files");
    expect(actions("install_app_plugin")).toEqual([]);
    await press("I trust it, install", dialog);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(actions("prepare_app_plugin", "install_app_plugin")).toEqual([
      { action: "prepare_app_plugin", id: "time-report", source: "github:acme/aiflow-plugins" }, { action: "install_app_plugin", token: "token-time-report", critical: [] },
    ]);
    expect(row("Time Report").textContent).toContain("starting");
  });

  test("an update with nothing new asks nothing", async () => {
    await open({ get_app_plugins: withBoard({ latest: "1.3.0" }), prepare_app_plugin: update({}), install_app_plugin: withBoard({ version: "1.3.0" }) });
    await press("Update to 1.3.0", row());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(actions("install_app_plugin")).toEqual([{ action: "install_app_plugin", token: "t2", critical: [] }]);
    expect(row().textContent).toContain("version 1.3.0");
  });

  test("an update with a new right waits; declined, it stays in the row", async () => {
    let state: AppPlugin["state"] = "running";
    await open({
      get_app_plugins: () => withBoard({ latest: "1.3.0", state })(),
      prepare_app_plugin: () => ((state = "consent"), update({ ask: true, rights: ["secrets", "events"], added: ["events"] })()),
    });
    await press("Update to 1.3.0", row());
    expect(within(screen.getByRole("dialog")).getByText("new").parentElement!.textContent).toContain("get the events of the queue");
    await press("Cancel", screen.getByRole("dialog"));
    expect(actions("install_app_plugin")).toEqual([]);
    expect(buttons()).toContain("See what is new");
  });

  test("a critical right needs its own tick, and it is sent; a refusal keeps the window", async () => {
    await open({ prepare_app_plugin: update({ ask: true, rights: ["secrets", "merge"], added: ["merge"], critical: ["merge"] }), get_app_plugins: withBoard({ latest: "1.3.0" }), install_app_plugin: () => json({ error: "the disk is full" }, 400) });
    await press("Update to 1.3.0", row());
    const dialog = screen.getByRole("dialog");
    expect(button("I agree, update", dialog).disabled).toBe(true);
    await fireEvent.click(field(/I understand and allow this/));
    await press("I agree, update", dialog);
    expect(actions("install_app_plugin")).toEqual([{ action: "install_app_plugin", token: "t2", critical: ["merge"] }]);
    expect(within(dialog).getByRole("alert").textContent).toBe("the disk is full");
  });

  test("a package that does not pass the check is told, and the row works again", async () => {
    await open({ prepare_app_plugin: () => json({ error: "the SHA-256 differs" }, 400) });
    await press("Install…", card());
    expect(toasts.text).toBe("the SHA-256 differs");
    expect(button("Install…", card()).disabled).toBe(false);
  });
});

describe("the tools for agents", () => {
  const tools: AppPlugin["tools"] = [
    { name: "find_idea", description: "Finds an idea", access: "read", shared: true },
    { name: "publish", description: "Publishes an idea", access: "write", shared: false },
  ];

  test("the row and the consent mark the one that changes data", async () => {
    await open({ get_app_plugins: withBoard({ latest: "1.3.0", tools }), prepare_app_plugin: update({ ask: true, rights: ["agents.tools"], added: ["agents.tools"], tools }) });
    expect(row().textContent).toContain("Tools for plugin agents: find_idea, publish (changes data)");
    await press("Update to 1.3.0", row());
    const dialog = screen.getByRole("dialog");
    expect(dialog.textContent).toContain("give tools to plugin agents");
    const item = (text: string) => within(dialog).getByText(text).closest("li")!.textContent;
    expect(item("find_idea")).toContain("Finds an idea");
    expect(item("find_idea")).toContain("open to other plugins");
    expect(item("find_idea")).not.toContain("changes data");
    expect(item("publish")).toContain("changes data");
    expect(item("publish")).not.toContain("open to other plugins");
  });

  test("a plugin without tools says nothing about them", async () => {
    await open({ get_app_plugins: withBoard({ latest: "1.3.0" }), prepare_app_plugin: update({ ask: true, added: ["secrets"] }) });
    expect(row().textContent).not.toContain("Tools for plugin agents");
    await press("Update to 1.3.0", row());
    expect(screen.getByRole("dialog").textContent).not.toContain("Tools for plugin agents");
  });
});

describe("the agents of a plugin", () => {
  const agents: AppPlugin["agents"] = [
    { name: "sorter", title: "Idea sorter", description: "Puts ideas in order", access: "read", shared: true, foreign_tools: [] },
    { name: "writer", title: "Idea writer", description: "Writes about an idea", access: "write", shared: false, foreign_tools: ["search/find", "search/open"] },
  ];
  const checks: AppPlugin["checks"] = [{ name: "has_links", description: "The text has links" }];
  const item = (inside: HTMLElement, text: string) => within(inside).getByText(text).closest("li")!.textContent;

  test("the row tells what each may do, and the limit is there without the right to queue tasks", async () => {
    await open({ get_app_plugins: withBoard({ rights: ["agents"], task_limit: 4, agents, checks }) });
    expect(row().textContent).toContain("run its own agents");
    expect(item(row(), "Idea sorter")).toContain("Puts ideas in order");
    expect(item(row(), "Idea sorter")).toContain("only reads");
    expect(item(row(), "Idea sorter")).not.toContain("tools of other plugins");
    expect(item(row(), "Idea writer")).toContain("can write and run programs");
    expect(item(row(), "Idea writer")).toContain("uses tools of other plugins: search/find, search/open");
    expect(item(row(), "has_links")).toContain("The text has links");
    expect(within(row()).queryByText("new")).toBeNull();
    expect(field(/^Unfinished tasks at the same time/).value).toBe("4");
  });

  test("the consent marks the agent that other plugins may start", async () => {
    await open({ get_app_plugins: withBoard({ latest: "1.3.0" }), prepare_app_plugin: update({ ask: true, rights: ["agents"], added: ["agents"], agents }) });
    await press("Update to 1.3.0", row());
    const dialog = screen.getByRole("dialog");
    expect(item(dialog, "Idea sorter")).toContain("other plugins may start it");
    expect(item(dialog, "Idea writer")).not.toContain("other plugins may start it");
  });

  test("a plugin that only starts agents of others says that they can write, and has the limit", async () => {
    await open({ get_app_plugins: withBoard({ rights: ["agents.shared"], task_limit: 4 }) });
    expect(row().textContent).toContain("start agents of other plugins that allow it, also those that can write and run programs");
    expect(field(/^Unfinished tasks at the same time/).value).toBe("4");
  });

  test("an update that lets an agent do more asks without a new right and marks only that", async () => {
    const more = agents.map((agent) => (agent.name === "writer" ? { ...agent, added: { access: false, foreign_tools: ["search/open"] } } : agent));
    await open({ get_app_plugins: withBoard({ latest: "1.3.0", agents }), prepare_app_plugin: update({ ask: true, rights: ["agents"], agents: more, checks }) });
    await press("Update to 1.3.0", row());
    const dialog = screen.getByRole("dialog");
    expect(actions("install_app_plugin")).toEqual([]);
    expect(within(dialog).getAllByText("new")).toHaveLength(1);
    expect(item(dialog, "Idea writer")).toContain("search/find, search/opennew");
    expect(item(dialog, "has_links")).toContain("The text has links");
    await press("I agree, update", dialog);
    expect(actions("install_app_plugin")).toHaveLength(1);
  });

  test("an agent that may write now is marked at its access", async () => {
    const writer = { ...agents[1]!, foreign_tools: [], added: { access: true, foreign_tools: [] } };
    await open({ get_app_plugins: withBoard({ latest: "1.3.0" }), prepare_app_plugin: update({ ask: true, agents: [writer] }) });
    await press("Update to 1.3.0", row());
    expect(within(screen.getByRole("dialog")).getByText("new").parentElement!.textContent).toContain("can write and run programs");
  });
});

describe("what an agent runs on", () => {
  const both = { read: null, write: null };
  const tool = (id: string, name: string, more: Partial<Tool> = {}): Tool =>
    ({ id, name, abbr: name.slice(0, 2), custom: false, enabled: true, state: "ok", why: "", models: [], session: true, used_by: [], agents: both, ...more });
  const tools = [
    tool("claude", "Claude Code", { models: ["opus", "haiku"], efforts: ["low", "high"], model_format: "alias" }),
    tool("opencode", "opencode", { models: ["acme/large"], state: "login", why: "sign-in needed" }),
    tool("codex", "Codex", { agents: { read: "Codex cannot keep it from writing", write: null } }),
  ];
  const plugin = [{ cli: "opencode", model: "acme/large", effort: "" }, { cli: "claude", model: "haiku", effort: "low" }];
  const sorter = { name: "sorter", title: "Idea sorter", description: "Puts ideas in order", access: "read" as const, shared: false, foreign_tools: [], runs_on: plugin };
  const withAgent = (chosen?: CliChoice) => withBoard({ agents: [{ ...sorter, ...(chosen && { chosen }) }] });
  const openAgent = async (handlers: Parameters<typeof settingsRoutes>[0] = {}) => {
    await open({ get_tools: () => ({ ok: true, setup_done: true, tools }), get_app_plugins: withAgent(), set_app_plugin_agent: ({ value }) => withAgent(value as CliChoice)(), ...handlers });
    await settle();
  };
  const cli = (name: string | RegExp) => within(within(row()).getByRole("radiogroup", { name: "Idea sorter — CLI" })).getByRole<HTMLButtonElement>("radio", { name });
  const pick = async (name: string) => {
    await fireEvent.click(cli(name));
    await settle();
  };

  test("the entry of the plugin that works now is shown, not the first one", async () => {
    await openAgent();
    expect(row().textContent).toMatch(/Runs on: Claude Code · Haiku · low as the plugin decided/);
  });

  test("a CLI that cannot run the agent is there with its reason, but off", async () => {
    await openAgent();
    await press("Change the CLI: Idea sorter", row());
    expect(cli(/^opencode/).textContent).toContain("sign-in needed");
    for (const [name, reason] of [[/^opencode/, "sign-in needed"], [/^Codex/, "Codex cannot keep it from writing"]] as const) {
      expect(cli(name).title).toContain(reason);
      expect(cli(name).disabled).toBe(true);
    }
  });

  test("a CLI starts with the values of the plugin, each change is saved whole, and the way back is one press", async () => {
    await openAgent();
    await press("Change the CLI: Idea sorter", row());
    await pick("Claude Code");
    expect(row().textContent).toContain("your choice");
    await fireEvent.click(within(within(row()).getByRole("radiogroup", { name: "Idea sorter — effort" })).getByRole("radio", { name: "high" }));
    await settle();
    expect(row().textContent).toContain("Claude Code · Haiku · high");
    await pick("as the plugin decided");
    expect(actions("set_app_plugin_agent").map(({ id, agent, value }) => [id, agent, value])).toEqual([
      ["acme-board", "sorter", { cli: "claude", model: "haiku", effort: "low" }],
      ["acme-board", "sorter", { cli: "claude", model: "haiku", effort: "high" }],
      ["acme-board", "sorter", null],
    ]);
    expect(row().textContent).toContain("as the plugin decided");
  });

  test("a refused change says why and shows the old value again", async () => {
    await openAgent({ set_app_plugin_agent: () => json({ error: "the disk is full" }, 400) });
    await press("Change the CLI: Idea sorter", row());
    await pick("Claude Code");
    expect(within(row()).getByRole("alert").textContent).toBe("the disk is full");
    expect(cli("as the plugin decided").getAttribute("aria-checked")).toBe("true");
  });

  test("a choice that cannot work now is told: no run will start", async () => {
    await openAgent({ get_app_plugins: withAgent({ cli: "opencode", model: "", effort: "" }) });
    expect(row().textContent).toMatch(/New runs will not start\. opencode: sign-in needed/);
  });

  test("the list of the CLIs that cannot be read is told; the plugin of an older service has no choice", async () => {
    await openAgent({ get_tools: () => json({ error: "the settings are damaged" }, 500) });
    expect(row().textContent).toContain("the settings are damaged");
    expect(within(row()).queryByRole("button", { name: /^Change the CLI/ })).toBeNull();
  });

  test("a choice stays in sight when the CLIs cannot be read, with the reason", async () => {
    await openAgent({ get_app_plugins: withAgent({ cli: "claude", model: "haiku", effort: "low" }), get_tools: () => json({ error: "the settings are damaged" }, 500) });
    expect(row().textContent).toContain("your choice");
    expect(row().textContent).toContain("the settings are damaged");
  });

  test("the window of the consent does not ask for it", async () => {
    await openAgent({ get_app_plugins: withBoard({ latest: "1.3.0" }), prepare_app_plugin: update({ ask: true, agents: [{ ...sorter, runs_on: undefined }] }) });
    await press("Update to 1.3.0", row());
    expect(screen.getByRole("dialog").textContent).toContain("Idea sorter");
    expect(screen.getByRole("dialog").textContent).not.toContain("Runs on");
  });
});

describe("the sources", () => {
  const input = () => field(/^A GitHub repository/);

  test("one is added and removed; a refusal stays by the field with its text", async () => {
    let works = false;
    await open({ add_app_plugin_source: ({ value }) => (works ? { ...pluginsAnswer(), sources: [{ address: String(value), kind: "folder", count: 1, skipped: ["acme: a wrong sha256"] }] } : json({ error: "there is no file index.json" }, 400)) });
    await type(input(), "C:\\plugins");
    await press("Add", card());
    expect(within(card()).getByRole("alert").textContent).toBe("there is no file index.json");
    expect(input().value).toBe("C:\\plugins");
    works = true;
    await press("Add", card());
    expect(input().value).toBe("");
    expect(card().textContent).toContain("skipped: acme: a wrong sha256");
    await press("Remove the source C:\\plugins", card());
    expect(actions("remove_app_plugin_source")).toEqual([{ action: "remove_app_plugin_source", value: "C:\\plugins" }]);
  });

  test("a source that is still being read is asked for again until it is there", async () => {
    let reading = true;
    await open({ get_app_plugins: () => ({ ...pluginsAnswer(), sources: [{ ...pluginsAnswer().sources[0]!, count: reading ? 0 : 2, reading }] }) });
    expect(card().textContent).toContain("reading the source…");
    reading = false;
    await settle(2000);
    expect(card().textContent).toContain("2 plugins");
    const before = actions("get_app_plugins").length;
    await settle(10_000);
    expect(actions("get_app_plugins")).toHaveLength(before);
  });

  test("a panel without the service has no plugins", async () => {
    await open({}, { state: () => ({ ...fixture("board"), service: false }) });
    expect(screen.queryByRole("region", { name: /^Plugins/ })).toBeNull();
    expect(actions("get_app_plugins")).toEqual([]);
  });

  test("a list that cannot be read says why", async () => {
    await open({ get_app_plugins: () => json({ error: "plugins.json is damaged" }, 400) });
    expect(within(card()).getByRole("alert").textContent).toBe("Could not read the list of plugins: plugins.json is damaged");
  });

  test("the panel on the server has no plugins", async () => {
    await open({}, { mode: "server" });
    expect(screen.queryByRole("region", { name: /^Plugins/ })).toBeNull();
    expect(actions("get_app_plugins")).toEqual([]);
  });
});
