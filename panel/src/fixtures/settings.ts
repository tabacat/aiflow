// The actions of the settings page and of the window of the project settings, as a service without real files answers them.
import type { CliChoice } from "../sections/settings/plugins/agentCli.ts";
import type { AppPlugin, PluginsAnswer } from "../sections/settings/plugins/types.ts";
import type { ToolsAnswer } from "../sections/settings/types.ts";
import { answer, fakeActions, type Routes } from "./index.ts";

type Handlers = Parameters<typeof fakeActions>[0];

export const settingsRoutes = (handlers: Handlers = {}, sent?: Record<string, unknown>[]): Routes => ({
  "GET /api/version": () => ({ version: answer("version") }),
  // the server has no /api/version: there a project gives it
  "GET /api/settings": () => ({ version: answer("version") }),
  ...fakeActions({ ...settingsActions(), ...handlers }, sent),
});

const SOURCE = "github:acme/takt-plugins";
export const pluginsAnswer = (): PluginsAnswer => ({
  plugins: [
    { id: "acme-board", name: "Acme Board", description: "Доска идей с приоритетами", version: "1.2.0", source: SOURCE, enabled: true, state: "running", rights: ["secrets", "tasks.create"], task_limit: 10 },
  ],
  offered: [{ id: "time-report", name: "Time Report", description: "Отчёт по времени задач за неделю", version: "2.0.1", source: SOURCE }],
  sources: [{ address: SOURCE, kind: "github", count: 2 }],
});

const DEFAULT_LIMITS_PROVIDERS = [
  { id: "claude", name: "Claude", windows: [{ id: "five_hour", label: "5 hours" }, { id: "week", label: "week" }] },
  { id: "opencode", name: "opencode", windows: [{ id: "five_hour", label: "5 hours" }, { id: "week", label: "week" }, { id: "month", label: "month" }] },
  { id: "codex", name: "Codex", windows: [{ id: "five_hour", label: "5 hours" }, { id: "week", label: "week" }] },
  { id: "antigravity", name: "Antigravity (Gemini)", windows: [{ id: "five_hour", label: "5 hours" }, { id: "week", label: "week" }] },
  { id: "antigravity_3p", name: "Antigravity (Claude/GPT)", windows: [{ id: "five_hour", label: "5 hours" }, { id: "week", label: "week" }] },
];

export const enrichTool = (tool: ToolsAnswer["tools"][number]): ToolsAnswer["tools"][number] => {
  if (tool.harnesses !== undefined) return tool;
  if (tool.id === "claude") {
    return {
      ...tool,
      model_format: "alias",
      models_fixed: true,
      model_labels: { opus: "Opus", sonnet: "Sonnet", haiku: "Haiku", fable: "Fable" },
      harnesses: [{ id: "claude-code", name: "Claude Code", plugin_install: false, plugin_update: true, mcp_install: false, install_command: "claude plugin install takt@takt-local" }],
    };
  }
  if (tool.id === "opencode") {
    return {
      ...tool,
      model_format: "provider/model",
      login_raw: true,
      harnesses: [{ id: "opencode", name: "opencode", plugin_install: true, plugin_update: true, mcp_install: false }],
    };
  }
  if (!tool.custom && ["codex", "qwen", "antigravity"].includes(tool.id)) {
    return { ...tool, harnesses: [{ id: tool.id, name: tool.name, plugin_install: true, plugin_update: true, mcp_install: false }] };
  }
  return { ...tool, harnesses: [] };
};

/** Every change is accepted and shown in the next answer. */
export function settingsActions(): Handlers {
  const machine: Record<string, unknown> = { limits_providers: DEFAULT_LIMITS_PROVIDERS, ...answer("machine") };
  const set = (key: string) => ({ value }: Record<string, unknown>) => ((machine[key] = value), { ok: true });
  const rawTools = answer("tools") as ToolsAnswer;
  let tools: ToolsAnswer = { ...rawTools, tools: rawTools.tools.map(enrichTool) };
  const change = (id: unknown, changes: object) => (tools = { ...tools, tools: tools.tools.map((tool) => (tool.id === id ? { ...tool, ...changes } : tool)) });
  let plugins = pluginsAnswer();
  const plugin = (id: unknown, changes: Partial<AppPlugin>) => (plugins = { ...plugins, plugins: plugins.plugins.map((one) => (one.id === id ? { ...one, ...changes } : one)) });
  return {
    get_app_plugins: () => plugins,
    refresh_app_plugins: () => plugins,
    add_app_plugin_source: ({ value }) => (plugins = { ...plugins, sources: [...plugins.sources, { address: String(value), kind: "folder", count: 0 }] }),
    remove_app_plugin_source: ({ value }) => (plugins = { ...plugins, sources: plugins.sources.filter(({ address }) => address !== value) }),
    prepare_app_plugin: ({ id, source }) => {
      const { name, version } = plugins.offered.find((one) => one.id === id)!;
      return { package: { ask: true, token: `token-${id}`, id, name, version, source, rights: ["secrets"], critical: [], touches: ["network", "files"] } };
    },
    install_app_plugin: ({ token }) => {
      const installed = plugins.offered.find(({ id }) => token === `token-${id}`)!;
      return (plugins = { ...plugins, offered: plugins.offered.filter((one) => one !== installed), plugins: [...plugins.plugins, { ...installed, enabled: true, state: "starting", rights: ["secrets"] }] });
    },
    enable_app_plugin: ({ id, enabled }) => plugin(id, { enabled: !!enabled, state: enabled ? "starting" : "off" }),
    restart_app_plugin: ({ id }) => plugin(id, { state: "starting" }),
    set_app_plugin_task_limit: ({ id, value }) => plugin(id, { task_limit: Number(value) }),
    set_app_plugin_agent: ({ id, agent, value }) => plugin(id, {
      agents: plugins.plugins.find((one) => one.id === id)?.agents?.map((one) => (one.name === agent ? { ...one, chosen: (value as CliChoice | null) ?? undefined } : one)),
    }),
    remove_app_plugin: ({ id }) => (plugins = { ...plugins, plugins: plugins.plugins.filter((one) => one.id !== id) }),
    get_app_plugin_log: () => ({ log: "2026-01-01T10:00:00+00:00 hello\n" }),
    get_machine_settings: () => machine,
    ...Object.fromEntries(["tick_seconds", "update_channel", "session_open", "console_keep_tabs", "console_close_finished", "limits_warn_percent", "limits_pace_notify", "claude_usage_poll", "limits_on_exhausted", "remote_chats"].map((key) => [`set_${key}`, set(key)])),
    set_limits_approval: ({ provider, window, percent }) => {
      const all = machine.limits_approval as Record<string, Record<string, unknown>> | undefined;
      machine.limits_approval = { ...all, [String(provider)]: { ...all?.[String(provider)], [String(window)]: percent } };
      return { ok: true };
    },
    set_ui_port: ({ value }) => ((machine.ui_port = value), { ui_port: value }),
    set_opencode_key: () => ((machine.opencode_key_set = true), { ok: true }),
    set_lang: ({ value }) => ({ lang: value }),
    check_update: () => ({ update: true, latest: "9.9.9", latest_url: "https://example.com/releases/9.9.9" }),
    update_app: () => ({ output: "" }),
    node_join: () => ({ status: "approved" }),
    node_leave: () => ({ ok: true }),
    get_tools: () => tools,
    check_tool: () => tools,
    refresh_tool_models: () => tools,
    set_tool: ({ id, enabled }) => change(id, { enabled, state: enabled ? "ok" : "off" }),
    add_tool: ({ name, run }) => (tools = { ...tools, tools: [...tools.tools, {
      id: String(name), name: String(name), abbr: String(name).slice(0, 2), custom: true, enabled: true, state: "ok", why: "", run: String(run), models: [], session: false, used_by: [],
    }] }),
    remove_tool:({ id }) => (tools = { ...tools, tools: tools.tools.filter((tool) => tool.id !== id) }),
    tool_login: () => ({ ok: true }),
    install_plugin: () => ({ output: "" }),
    update_plugin: () => ({ output: "" }),
    finish_tools_setup: () => (tools = { ...tools, setup_done: true }),
    get_project_config: () => answer("projectConfig"),
    get_default_config: () => answer("defaultConfig"),
    set_project_config: (request) => {
      const base = answer("projectConfig");
      const value = (request.value ?? request) as { set?: Record<string, unknown>; reset?: string[] };
      const next = typeof value.set?.name === "string" ? value.set.name.trim() : "";
      const reset = Array.isArray(value.reset) && value.reset.includes("name");
      return { ...base, project_name: reset || !next ? base.project_name : next };
    },
    set_default_config: () => answer("defaultConfig"),
    open_attached_folder: () => ({ ok: true }),
  };
}
