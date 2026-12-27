// A browser whose notifications a test or a story drives by hand.
import type { BrowserPush, CloseResult, PushLog, Subscription } from "../lib/push.ts";

export const SERVER_KEY = "server-key";

export class FakePush implements BrowserPush {
  works = true;
  allowed: NotificationPermission = "default";
  /** What the user answers to the question of the browser. */
  answer: NotificationPermission = "granted";
  subscription: Subscription | null = null;
  /** The browser cannot end the subscription. */
  sticks = false;
  /** What the worker has written down. */
  shown: number | null = null;
  closed: CloseResult | null = null;
  /** How many times the page has asked for the worker of the server. */
  updates = 0;
  readonly #listeners = new Set<(query: string) => void>();

  static subscribed(key = SERVER_KEY): FakePush {
    const push = new FakePush();
    push.allowed = "granted";
    push.subscription = { endpoint: "https://push.example.com/1", p256dh: "p", auth: "a", key };
    return push;
  }

  /** The user presses a notification. */
  open(query: string): void {
    for (const listener of this.#listeners) listener(query);
  }

  supported = (): boolean => this.works;
  permission = (): NotificationPermission => this.allowed;
  ask = async (): Promise<NotificationPermission> => (this.allowed = this.answer);
  find = async (): Promise<Subscription | null> => this.subscription;
  subscribe = async (key: string): Promise<Subscription> => (this.subscription = { endpoint: "https://push.example.com/1", p256dh: "p", auth: "a", key });
  unsubscribe = async (): Promise<void> => {
    if (this.sticks) throw new Error("no connection to the push service");
    this.subscription = null;
  };
  update = async (): Promise<void> => { this.updates++; };
  log = async (): Promise<PushLog> => ({ test: this.shown, close: this.closed, read: Date.now() });
  onopen = (listener: (query: string) => void): (() => void) => {
    this.#listeners.add(listener);
    return () => this.#listeners.delete(listener);
  };
}
