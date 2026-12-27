// The buttons of a system notification, the tray menu and the taskbar menu of the desktop app open the panel with an address
// like #open=<task>&project=<key>, #chat=1&project=<key> or #add-project=1. A notification of the server opens its panel with
// ?open=<task>&project=<key> (the chat) or ?task=<task>&project=<key> (the board): a query outlives the sign-in, a fragment may not.
import { toast } from "../kit/toast.svelte.ts";
import type { Actions } from "./actions.svelte.ts";
import { T } from "./lang.svelte.ts";
import type { BrowserPush } from "./push.ts";
import type { Store } from "./store.svelte.ts";
import { currentSession, findProject, findTask, isClosed } from "./tasks.ts";
import type { Mode } from "./types.ts";
import type { Ui } from "./ui.svelte.ts";

const WAIT_MS = 15 * 60_000;

export interface LinkDeps {
  mode: Mode;
  token: string;
  store: Store;
  actions: Actions;
  ui: Ui;
  push: BrowserPush;
  openSession: (project: string, task: string) => void;
  goToTask: (project: string, task: string) => void;
  openProjectChat: (project: string) => void;
  openAddProject: () => void;
}

export class Links {
  readonly #deps: LinkDeps;
  /** A link to a task without a session yet: the session opens when it starts. One at a time, only in this page. */
  #waiting: { project: string; task: string; since: number } | null = null;
  /** On the server: the notification that the user pressed before the first state came. */
  #pressed: string | null = null;

  constructor(deps: LinkDeps) {
    this.#deps = deps;
  }

  /** Follows the address and the snapshots, until the returned function stops it. */
  start(): () => void {
    const { mode, store, ui, push } = this.#deps;
    const unsubscribe = store.subscribe((_, before) => {
      if (!before) { // a link that waits for the first state
        this.open();
        if (this.#pressed) this.#follow(this.#pressed);
      }
      this.#check();
    });
    const changed = () => {
      if (!this.open()) ui.showTab(location.hash.slice(1));
    };
    addEventListener("hashchange", changed);
    let stopped = false;
    void store.first.then(() => stopped || this.open());
    // A page in the background can have an old state, without the task or its session.
    const unlisten = mode === "server" ? push.onopen((query) => void store.load().then(() => stopped || this.#follow(query))) : undefined;
    return () => {
      stopped = true;
      unlisten?.();
      unsubscribe();
      removeEventListener("hashchange", changed);
    };
  }

  /** Does what the address asks and removes it from the address bar. False: the address asks nothing. */
  open(): boolean {
    const { mode, token, store, actions, ui, openSession } = this.#deps;
    if (mode === "server" && this.#follow(location.search)) {
      // until then it stays: when the page has to sign in again, it comes back with this address
      if (store.state) history.replaceState(null, "", location.pathname + location.hash);
      return true;
    }
    const asked = new URLSearchParams(location.hash.slice(1));
    const project = asked.get("project") ?? "";
    const session = asked.get("open");
    const id = asked.get("approve") || asked.get("retry");
    const queueAction = asked.get("fixbase") ? "fix_base" : asked.get("acceptred") ? "accept_red" : null;
    const chat = asked.has("chat");
    const add = asked.has("add-project");
    if (!session && !id && !queueAction && !chat && !add) return false;
    if ((chat || add) && !store.state) return true; // the state says whether there is such a project and a service
    history.replaceState(null, "", location.pathname);
    ui.showTab("tasks");
    if (chat || add) {
      if (mode === "server") return true;
      if (add) {
        if (store.state?.service) this.#deps.openAddProject();
      } else if (findProject(store.state, project)) this.#deps.openProjectChat(project);
      else toast(T("Этого проекта в панели больше нет", "This project is no longer in the panel"));
      return true;
    }
    if (session) {
      if (mode === "server") return true; // its links are in the query
      const task = findTask(store.state, project, session);
      if (task && !task.session?.id) {
        this.#waiting = { project, task: session, since: Date.now() };
        toast(T("Сессия задачи ещё не запущена — откроется, как только запустится", "The task session has not started yet — it opens as soon as it starts"));
      } else {
        this.#waiting = null;
        openSession(project, session);
      }
      return true;
    }
    // Without the token any page could approve a plan by opening such an address.
    if (asked.get("k") !== token)
      toast(T("Кнопка уведомления устарела — действие не выполнено, сделайте его здесь", "The notification button is out of date — nothing was done; do it here"));
    else if (queueAction) void actions.act({ action: queueAction, project });
    else void actions.act({ action: asked.get("approve") ? "approve" : "retry", project, id: id!, later: true });
    return true;
  }

  /** The link of a notification of the server. It only shows something: any page can open such an address. False: it is none. */
  #follow(query: string): boolean {
    const { store, ui, openSession, goToTask } = this.#deps;
    const asked = new URLSearchParams(query);
    const chat = asked.get("open");
    const id = chat || asked.get("task");
    const key = asked.get("project") ?? "";
    if (!id) return false;
    if (!store.state) {
      if (query !== location.search) this.#pressed = query;
      return true;
    }
    this.#pressed = null;
    ui.showTab("tasks");
    const task = findTask(store.state, key, id);
    if (!task) toast(T("Этой задачи в панели больше нет", "This task is no longer in the panel"));
    else if (chat && findProject(store.state, key)?.chats && currentSession(task)?.chat) openSession(key, id);
    else goToTask(key, id);
    return true;
  }

  #check(): void {
    if (!this.#waiting) return;
    const { project, task: id, since } = this.#waiting;
    const task = findTask(this.#deps.store.state, project, id);
    if (task?.session?.id) {
      this.#waiting = null;
      this.#deps.openSession(project, id);
    } else if (!task || isClosed(task) || task.state === "answered" || Date.now() - since > WAIT_MS) {
      this.#waiting = null;
      toast(T(`Сессия задачи ${id} так и не запустилась — ссылка больше не ждёт`, `The session of task ${id} never started — the link no longer waits`));
    }
  }
}
