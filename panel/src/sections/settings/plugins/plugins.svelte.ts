// The plugins of the app (not the aiflow plugin of an agent CLI): the list, the sources and the way of an install.
import { SvelteSet } from "svelte/reactivity";
import { toastError } from "../../../kit/toast.svelte.ts";
import { isSilent, type Api } from "../../../lib/api.ts";
import { T } from "../../../lib/lang.svelte.ts";
import { perPanel } from "../../../lib/panel.svelte.ts";
import type { AnyActionRequest } from "../../../lib/types.ts";
import type { CliChoice } from "./agentCli.ts";
import type { PluginPackage, PluginsAnswer } from "./types.ts";

const message = (error: unknown): string => (error as Error).message;

export class AppPlugins {
  answer = $state.raw<PluginsAnswer | null>(null);
  /** Why there is no list, or why it is old. */
  error = $state("");
  /** The plugins with an action in progress. */
  readonly busy = new SvelteSet<string>();
  /** The package that waits for the consent of the user. */
  consent = $state.raw<PluginPackage | null>(null);
  log = $state.raw<{ id: string; name: string; text: string } | null>(null);

  readonly #api: Api;
  /** An answer of an older request must not take the place of a newer one. */
  #asked = 0;
  #again: ReturnType<typeof setTimeout> | undefined;

  constructor(api: Api) {
    this.#api = api;
  }

  async #ask(request: AnyActionRequest): Promise<void> {
    const number = ++this.#asked;
    const answer = await this.#api.action<PluginsAnswer>(request);
    if (number !== this.#asked || !Array.isArray(answer.plugins)) return;
    this.answer = answer;
    this.error = "";
    // A slow source: the service waits for it in each `get_app_plugins`, so this is no fast loop.
    clearTimeout(this.#again);
    if (answer.sources.some(({ reading }) => reading)) this.#again = setTimeout(() => void this.load(), 2000);
  }

  readonly load = async (): Promise<void> => {
    try {
      await this.#ask({ action: "get_app_plugins" });
    } catch (error) {
      if (!isSilent(error)) this.error = T("Не удалось прочитать список плагинов: ", "Could not read the list of plugins: ") + message(error);
    }
  };

  /** `id`: its row waits. */
  async #run(work: () => Promise<void>, id?: string): Promise<void> {
    if (id) this.busy.add(id);
    try {
      await work();
    } catch (error) {
      if (!isSilent(error)) toastError(message(error));
    } finally {
      if (id) this.busy.delete(id);
    }
  }

  readonly refresh = (): Promise<void> => this.#run(() => this.#ask({ action: "refresh_app_plugins" }));
  readonly enable = (id: string, enabled: boolean): Promise<void> => this.#run(() => this.#ask({ action: "enable_app_plugin", id, enabled }), id);
  readonly restart = (id: string): Promise<void> => this.#run(() => this.#ask({ action: "restart_app_plugin", id }), id);
  readonly remove = (id: string, data: boolean): Promise<void> => this.#run(() => this.#ask({ action: "remove_app_plugin", id, data }), id);
  readonly removeSource = (value: string): Promise<void> => this.#run(() => this.#ask({ action: "remove_app_plugin_source", value }));

  /** A text: why the limit is not changed. */
  readonly setTaskLimit = async (id: string, value: number | null): Promise<string | void> => {
    try {
      await this.#ask({ action: "set_app_plugin_task_limit", id, value });
    } catch (error) {
      return message(error);
    }
  };

  /** Null gives the decision back to the plugin. A text: why the choice is not saved. */
  readonly setAgentCli = async (id: string, agent: string, value: CliChoice | null): Promise<string | void> => {
    try {
      await this.#ask({ action: "set_app_plugin_agent", id, agent, value });
    } catch (error) {
      return message(error);
    }
  };

  /** A text: why the source is not added. */
  readonly addSource = async (value: string): Promise<string | void> => {
    try {
      await this.#ask({ action: "add_app_plugin_source", value });
    } catch (error) {
      return message(error);
    }
  };

  /** Downloads and checks a package. An update with nothing new to agree to goes on by itself. */
  readonly prepare = (id: string, source: string): Promise<void> =>
    this.#run(async () => {
      const { package: found } = await this.#api.action<{ package: PluginPackage }>({ action: "prepare_app_plugin", id, source });
      if (found.ask) this.consent = found;
      else await this.#install(found);
    }, id);

  #install({ token, critical = [] }: PluginPackage): Promise<void> {
    return this.#ask({ action: "install_app_plugin", token, critical });
  }

  /** The window of the consent shows a failure itself. */
  readonly agree = async (): Promise<string | void> => {
    try {
      if (this.consent) await this.#install(this.consent);
    } catch (error) {
      return message(error);
    }
  };

  /** Closes the window, also after the consent. A declined update waits in its row. */
  readonly close = (): void => {
    const update = this.consent?.from;
    this.consent = null;
    if (update) void this.load();
  };

  readonly openLog = (id: string): Promise<void> =>
    this.#run(async () => {
      const { log } = await this.#api.action<{ log: string }>({ action: "get_app_plugin_log", id });
      this.log = { id, name: this.answer?.plugins.find((plugin) => plugin.id === id)?.name ?? id, text: log };
    });
}

export const appPlugins = perPanel(({ api }) => new AppPlugins(api));
