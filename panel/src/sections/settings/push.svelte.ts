// The notifications of this browser: its subscription and what the server keeps for it.
import { ApiError, isSilent } from "../../lib/api.ts";
import { T } from "../../lib/lang.svelte.ts";
import { perPanel, type Panel } from "../../lib/panel.svelte.ts";
import type { PushChoice, PushState } from "./PushSettings.svelte";

interface Device extends PushChoice {
  id: string;
  last_error: string | null;
}

const isGone = (error: unknown): boolean => error instanceof ApiError && error.status === 404;

export class Push {
  state = $state<PushState>("loading");
  choice = $state.raw<PushChoice>({ events: [], projects: null });
  busy = $state<"on" | "off" | "test" | null>(null);
  error = $state("");
  note = $state("");

  readonly #panel: Panel;
  #id = "";
  /** What the server has: a change that it refuses goes back to this. */
  #saved: PushChoice = this.choice;
  #saving: Promise<void> = Promise.resolve();
  #loading: Promise<void> | null = null;

  constructor(panel: Panel) {
    this.#panel = panel;
  }

  /** Finds out how it is, once; again only when the last time failed. The server learns that the browser is in use and signed in. */
  readonly start = (): Promise<void> => {
    if (this.state !== "loading") return Promise.resolve();
    return (this.#loading ??= this.#try(this.#sync).finally(() => { this.#loading = null; }));
  };

  /** Updates the worker each time the page shows: an older one does not know the newer messages. Returns the end of it. */
  readonly watch = (): (() => void) => {
    const { push } = this.#panel;
    const seen = () => {
      if (!document.hidden) void push.update().catch(() => undefined); // without a connection the old one stays
    };
    document.addEventListener("visibilitychange", seen);
    seen();
    return () => document.removeEventListener("visibilitychange", seen);
  };

  readonly #sync = async (): Promise<void> => {
    const { push, api } = this.#panel;
    if (!push.supported()) return this.#set("unsupported");
    if (push.permission() === "denied") return this.#set("blocked");
    const subscription = await push.find();
    if (!subscription) return this.#set("off");
    const { public_key } = await api.get<{ public_key: string }>("/api/push");
    if (subscription.key !== public_key) return this.#lost();
    try {
      this.#take(await api.post<Device>("/api/push/devices/sync", { endpoint: subscription.endpoint }));
    } catch (error) {
      if (!isGone(error)) throw error;
      await this.#lost();
    }
  };

  readonly enable = (): Promise<void> => this.#work("on", async () => {
    const { push, api } = this.#panel;
    const permission = await push.ask();
    if (permission === "denied") return this.#set("blocked");
    if (permission !== "granted") return; // the user has closed the question
    const { public_key } = await api.get<{ public_key: string }>("/api/push");
    const { endpoint, p256dh, auth } = await push.subscribe(public_key);
    try {
      this.#take(await api.post<Device>("/api/push/devices", { endpoint, p256dh, auth }));
    } catch (error) {
      await push.unsubscribe().catch(() => undefined);
      throw error;
    }
  });

  readonly disable = (): Promise<void> => this.#work("off", async () => {
    try {
      await this.#panel.api.request("DELETE", `/api/push/devices/${this.#id}`);
    } catch (error) {
      if (!isGone(error)) throw error;
    }
    await this.#lost();
  });

  readonly test = (): Promise<void> => this.#work("test", async () => {
    try {
      await this.#panel.api.post(`/api/push/devices/${this.#id}/test`);
    } catch (error) {
      await this.#sync().catch(() => undefined); // the push service can say that the subscription has ended
      throw error;
    }
    this.note = T("Отправлено. Нажмите в уведомлении «Проверить кнопку». Если не нажимать, через минуту оно без звука сменится на «Проверка закончена».",
      "Sent. Press “Check the button” in the notification. If you do not, it changes without a sound to “The test is over” in a minute.");
  });

  /** The change shows at once. The changes go one after another, each with the last choice. */
  readonly choose = (choice: PushChoice): void => {
    this.choice = choice;
    this.#saving = this.#saving.then(() => this.#try(this.#save));
  };

  readonly #save = async (): Promise<void> => {
    const { events, projects } = this.choice;
    if (this.choice === this.#saved || this.state !== "on") return;
    const sent = this.choice;
    try {
      await this.#panel.api.request("PATCH", `/api/push/devices/${this.#id}`, { events, projects });
      this.#saved = sent;
    } catch (error) {
      if (isGone(error)) await this.#lost();
      else this.choice = this.#saved;
      throw error;
    }
  };

  /** The server does not know this subscription, or not any more. */
  async #lost(): Promise<void> {
    await this.#panel.push.unsubscribe().catch(() => undefined);
    this.#set("off");
  }

  #take({ id, events, projects, last_error }: Device): void {
    this.#id = id;
    this.choice = this.#saved = { events, projects };
    this.#set("on");
    if (last_error) this.error = T("Последнее уведомление не ушло: ", "The last notification was not sent: ") + last_error;
  }

  #set(state: PushState): void {
    this.state = state;
  }

  async #work(busy: "on" | "off" | "test", run: () => Promise<void>): Promise<void> {
    if (this.busy) return;
    this.busy = busy;
    await this.#try(run);
    this.busy = null;
  }

  async #try(run: () => Promise<void>): Promise<void> {
    this.error = this.note = "";
    try {
      await run();
    } catch (error) {
      if (!isSilent(error)) this.error = T("Не получилось: ", "Failed: ") + (error as Error).message;
    }
  }
}

export const push = perPanel((panel) => new Push(panel));
