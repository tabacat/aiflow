// The agent CLIs that aiflow starts sessions with. The card and the wizard of the first run share this list.
import { SvelteMap, SvelteSet } from "svelte/reactivity";
import { toast, toastError } from "../../kit/toast.svelte.ts";
import { ApiError, isSilent, type Api } from "../../lib/api.ts";
import { T } from "../../lib/lang.svelte.ts";
import { perPanel } from "../../lib/panel.svelte.ts";
import type { AnyActionRequest } from "../../lib/types.ts";
import type { PluginPackage } from "./plugins/types.ts";
import type { InstallablePlugin, Tool, ToolsAnswer } from "./types.ts";

export interface NewTool {
  name: string;
  run: string;
  models: string;
  resume: string;
  session_re: string;
}

/** What goes on, or has happened, with the aiflow plugin of a tool. */
export type PluginNews = { kind: "busy" } | { kind: "installed" | "updated" } | { kind: "error"; message: string };

const message = (error: unknown): string => (error as Error).message;

export class Tools {
  list = $state.raw<Tool[] | null>(null);
  installable = $state.raw<InstallablePlugin[]>([]);
  /** Why there is no list. */
  error = $state("");
  preparingPlugin = $state("");
  pluginInstallError = $state("");
  consentPackage = $state.raw<PluginPackage | null>(null);
  readonly checking = new SvelteSet<string>();
  readonly plugins = new SvelteMap<string, PluginNews>();

  readonly #api: Api;
  #loading: Promise<ToolsAnswer> | null = null;
  /** The user went to a terminal to sign in there. */
  #signingIn = "";

  constructor(api: Api) {
    this.#api = api;
  }

  async #ask(request: AnyActionRequest): Promise<ToolsAnswer> {
    const answer = await this.#api.action<ToolsAnswer>(request);
    if (Array.isArray(answer.tools)) {
      this.list = answer.tools;
      this.installable = answer.installable_plugins ?? [];
      this.error = "";
    }
    return answer;
  }

  /** Two askers at the same moment get one answer. */
  get(): Promise<ToolsAnswer> {
    this.#loading ??= this.#ask({ action: "get_tools", refresh: false }).finally(() => (this.#loading = null));
    return this.#loading;
  }

  readonly load = async (): Promise<void> => {
    try {
      await this.get();
    } catch (error) {
      if (!isSilent(error) && !this.list) this.error = T("Не удалось проверить инструменты: ", "Could not check the tools: ") + message(error);
    }
  };

  /** `id`: its row shows that a check goes on. Returns whether the request succeeded. */
  async #run(request: AnyActionRequest, id?: string): Promise<boolean> {
    if (id) this.checking.add(id);
    try {
      await this.#ask(request);
      return true;
    } catch (error) {
      if (!isSilent(error)) toastError(message(error));
      return false;
    } finally {
      if (id) this.checking.delete(id);
    }
  }

  readonly check = (id: string): Promise<boolean> => this.#run({ action: "check_tool", id }, id);
  readonly refreshModels = (id: string): Promise<void> => this.#run({ action: "refresh_tool_models", id }, id).then(() => {});
  readonly enable = (id: string, enabled: boolean): Promise<void> => this.#run({ action: "set_tool", id, enabled }).then(() => {});
  readonly remove = (id: string): Promise<void> => this.#run({ action: "remove_tool", id }).then(() => {});

  async signIn({ id, name }: Tool): Promise<void> {
    try {
      const res = await this.#api.action<{ where?: string; message?: string; url?: string }>({ action: "tool_login", id });
      this.#signingIn = id;
      if (res.where) {
        toast(T(`Открыл терминал входа ${name}`, `Opened the sign-in terminal of ${name}`));
      } else if (res.message || res.url) {
        toast([res.message, res.url].filter(Boolean).join(" — "));
      } else {
        toast(T(`Открыл терминал входа ${name}`, `Opened the sign-in terminal of ${name}`));
      }
    } catch (error) {
      if (!isSilent(error)) toastError(message(error));
    }
  }

  async prepareCatalogPlugin(id: string, source: string): Promise<void> {
    if (this.preparingPlugin) return;
    this.preparingPlugin = id;
    this.pluginInstallError = "";
    try {
      const res = await this.#api.action<{ package: PluginPackage }>({ action: "prepare_app_plugin", id, source });
      this.consentPackage = res.package;
    } catch (error) {
      if (!isSilent(error)) this.pluginInstallError = message(error);
    } finally {
      this.preparingPlugin = "";
    }
  }

  async confirmCatalogPlugin(pkg: PluginPackage): Promise<void> {
    await this.#api.action({ action: "install_app_plugin", token: pkg.token, critical: pkg.critical ?? [] });
    this.consentPackage = null;
    toast(T(`Плагин ${pkg.name} установлен`, `Plugin ${pkg.name} installed`));
    await this.#ask({ action: "get_tools", refresh: true }).catch(() => null);
  }

  /** The user is back from the terminal. */
  readonly focused = (): void => {
    const id = this.#signingIn;
    this.#signingIn = "";
    if (id) void this.check(id);
  };

  async installPlugin(id: string, update: boolean): Promise<void> {
    if (this.plugins.get(id)?.kind === "busy") return;
    this.plugins.set(id, { kind: "busy" });
    try {
      const harness = this.list?.find((tool) => tool.id === id)?.harnesses?.[0]?.id ?? id;
      await this.#api.action<{ output?: string }>({ action: update ? "update_plugin" : "install_plugin", harness });
    } catch (error) {
      if (isSilent(error)) this.plugins.delete(id);
      else this.plugins.set(id, { kind: "error", message: message(error) });
      return;
    }
    const checked = await this.check(id); // for its new state and version
    const plugin = this.list?.find((tool) => tool.id === id)?.plugin;
    if (checked && plugin && !plugin.installed) {
      this.plugins.set(id, {
        kind: "error",
        message: T("установка завершилась, но плагин не обнаружен — подробности в логах службы", "install finished, but the plugin was not detected — see the service log for details"),
      });
      return;
    }
    this.plugins.set(id, { kind: update ? "updated" : "installed" });
  }

  /** Null: the tool is in the list. */
  async add(tool: NewTool): Promise<{ message: string; field: string | undefined } | null> {
    try {
      await this.#ask({ action: "add_tool", ...tool });
      return null;
    } catch (error) {
      return { message: isSilent(error) ? "" : message(error), field: error instanceof ApiError ? error.data.field : undefined };
    }
  }

  /** The wizard is done. Without `enable` the tools keep their defaults. */
  async finishSetup(enable?: string[]): Promise<void> {
    await this.#ask({ action: "finish_tools_setup", ...(enable && { enable }) });
  }
}

export const tools = perPanel(({ api }) => new Tools(api));
