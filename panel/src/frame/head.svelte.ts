// What the header of the page says and does. The header of a wide window and the header with the bar of a phone share it, so the offer to
// install the app is still there after the window has changed from one to the other.
import { on } from "svelte/events";
import { toast, toastError } from "../kit/toast.svelte.ts";
import { isSilent } from "../lib/api.ts";
import { clock } from "../lib/format.ts";
import { T } from "../lib/lang.svelte.ts";
import type { Panel } from "../lib/panel.svelte.ts";
import type { PanelState } from "../lib/types.ts";
import { type FixedTab, isPluginTab, pluginOf, type TabName } from "../lib/ui.svelte.ts";

interface InstallPrompt extends Event {
  prompt: () => void;
  userChoice: Promise<unknown>;
}

const NAMES: Record<FixedTab, () => string> = {
  tasks: () => T("Задачи", "Tasks"),
  usage: () => T("Расход", "Usage"),
  stats: () => T("Статистика", "Statistics"),
  events: () => T("События", "Events"),
  nodes: () => T("Ноды", "Nodes"),
  audit: () => T("Журнал", "Audit log"),
  settings: () => T("Настройки", "Settings"),
};
/** A plugin has its own name, in `state`. */
export function tabName(tab: TabName, state: PanelState | null): string {
  if (!isPluginTab(tab)) return NAMES[tab]();
  const id = pluginOf(tab);
  return state?.app_plugins?.find((plugin) => plugin.id === id)?.name ?? id;
}

export interface Status {
  text: string;
  tone: "ok" | "bad" | "idle";
}

export class Head {
  readonly #panel: Panel;
  /** The browser offers to install the page as an app: only then there is a button. */
  offer = $state.raw<InstallPrompt | null>(null);

  constructor(panel: Panel) {
    this.#panel = panel;
  }

  /** The panel of one project, without the service. */
  get single(): boolean {
    const { store, server } = this.#panel;
    return !!store.state && !server && !store.state.service;
  }

  /** The state of the connection in one line. Null: the backend answers and there is nothing else to say. */
  get status(): Status | null {
    const { store, server } = this.#panel;
    const { state, trouble, dataAt } = store;
    if (trouble)
      return {
        tone: "bad",
        text: (server ? T("сервер не отвечает", "the server does not respond") : T("служба не отвечает", "the service does not respond"))
          + (dataAt ? T(` · данные на ${clock(dataAt)}`, ` · data as of ${clock(dataAt)}`) : ""),
      };
    if (!state) return { tone: "idle", text: server ? T("подключение к серверу…", "connecting to the server…") : T("подключение к службе…", "connecting to the service…") };
    if (this.single)
      return {
        tone: "bad",
        text: T("панель одного проекта, служба не запущена — aiflow up запустит её для всех проектов",
          "single-project panel, the service is not running — aiflow up starts it for all projects"),
      };
    const node = server ? null : state.node;
    if (!node?.origin) return null;
    const bad = node.error || (node.status ?? "approved") !== "approved";
    const host = node.origin.replace(/^https?:\/\//, "");
    const said = bad ? (node.state ?? T("ошибка", "error")) : T("подключён", "connected");
    return { tone: bad ? "bad" : "ok", text: T(`сервер ${host} · ${said}`, `server ${host} · ${said}`) };
  }

  /** Follows the offer of the browser. Returns the end of it. */
  listen(): () => void {
    const stops = [
      on(window, "beforeinstallprompt", (event) => {
        event.preventDefault();
        if (!this.#panel.desktop) this.offer = event as InstallPrompt;
      }),
      on(window, "appinstalled", () => {
        this.offer = null;
        toast(this.#panel.ui.phone
          ? T("aiflow установлен: значок на главном экране", "aiflow is installed: its icon is on the home screen")
          : T("aiflow установлен: ищите его в меню «Пуск»", "aiflow is installed: find it in the Start menu"));
      }),
    ];
    return () => stops.forEach((stop) => stop());
  }

  install = async (): Promise<void> => {
    this.offer?.prompt();
    await this.offer?.userChoice;
    this.offer = null;
  };

  logOut = async (): Promise<void> => {
    try {
      await this.#panel.api.post("/api/logout");
    } catch (error) {
      if (!isSilent(error)) toastError(T(`Не вышло: ${(error as Error).message}`, `Failed: ${(error as Error).message}`));
      return;
    }
    await this.#panel.push.unsubscribe().catch(() => undefined); // the server has already forgotten it
    this.#panel.reload();
  };
}
