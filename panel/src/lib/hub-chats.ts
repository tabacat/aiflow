// The one WebSocket of the page to the server: the new events of all open chats. It opens with the first chat and closes with
// the last one; the state of the board does not come here, the store polls it.
import { isSilent, type Api } from "./api.ts";
import type { Connection, Connections, Socket } from "./connections.ts";
import type { ChatChannel, ChatListener } from "./live.ts";
import { parseJson } from "./storage.ts";
import type { LiveMessage } from "./types.ts";

/** Before the first, the second and each later attempt to connect again. */
const RETRY_MS = [1_000, 2_000, 5_000];
/** The proxy lets no WebSocket through: only a change of its settings helps. */
const BLOCKED_RETRY_MS = 30_000;
const CHECK_MS = 10_000;
/** So many sockets in a row did not open while the server answered: one can meet a restart of the server. */
const BLOCKED_AFTER = 2;

interface Sub {
  sid: string;
  project: string;
  after: () => number;
  listener: ChatListener;
}

export class HubChats implements ChatChannel {
  readonly #connections: Connections;
  readonly #api: Api;
  #socket: Socket | null = null;
  #open = false;
  /** Grows with each attempt: what an older one finds out is of no use. */
  #attempt = 0;
  /** The attempts since the last open socket. */
  #tries = 0;
  /** The sockets in a row that did not open although the server answered. */
  #refused = 0;
  #retry: ReturnType<typeof setTimeout> | undefined;
  readonly #chats = new Map<number, Sub>();
  #last = 0;

  constructor(connections: Connections, api: Api) {
    this.#connections = connections;
    this.#api = api;
  }

  chat(sid: string, after: () => number, listener: ChatListener, project: string): Connection {
    const sub = ++this.#last;
    const chat = { sid, project, after, listener };
    this.#chats.set(sub, chat);
    if (this.#open) this.#ask(sub, chat);
    else if (this.#chats.size === 1) this.#connect();
    else if (this.#blocked) listener.trouble?.("blocked");
    return {
      close: () => {
        if (!this.#chats.delete(sub)) return;
        if (this.#chats.size) this.#send({ type: "chat_end", sub });
        else this.stop();
      },
    };
  }

  stop(): void {
    this.#cut();
    this.#tries = this.#refused = 0;
  }

  get #blocked(): boolean {
    return this.#refused >= BLOCKED_AFTER;
  }

  #send(message: object): void {
    if (this.#open) this.#socket?.send(JSON.stringify(message));
  }

  #ask(sub: number, { sid, project, after }: Sub): void {
    this.#send({ type: "chat", sub, project, sid, after: after() });
  }

  #connect(): void {
    this.#cut();
    this.#socket = this.#connections.socket("/api/live", {
      opened: () => {
        this.#open = true;
        this.#tries = this.#refused = 0;
        for (const [sub, chat] of this.#chats) {
          chat.listener.trouble?.("");
          this.#ask(sub, chat);
        }
      },
      message: (data) => {
        const message = typeof data === "string" ? parseJson(data) : null;
        if (message) this.#take(message as LiveMessage);
      },
      closed: () => {
        const refused = !this.#open;
        this.#cut();
        if (refused) void this.#check();
        else this.#again();
      },
    });
  }

  /** Ends the connection and everything that waits to open one. */
  #cut(): void {
    this.#attempt++;
    this.#socket?.close();
    this.#socket = null;
    this.#open = false;
    clearTimeout(this.#retry);
  }

  #again(): void {
    const ms = this.#blocked ? BLOCKED_RETRY_MS : RETRY_MS[Math.min(this.#tries, RETRY_MS.length - 1)]!;
    this.#tries++;
    this.#retry = setTimeout(() => this.#connect(), ms);
  }

  /** The browser does not tell why a socket did not open. A request to the same server finds it out; without a sign-in it reloads the page. */
  async #check(): Promise<void> {
    const attempt = this.#attempt;
    const answers = await this.#api.request("GET", "/api/session", undefined, AbortSignal.timeout(CHECK_MS)).then(() => true, (error) => (isSilent(error) ? null : false));
    if (this.#attempt !== attempt || answers === null) return;
    this.#refused = answers ? this.#refused + 1 : 0;
    for (const { listener } of [...this.#chats.values()]) listener.trouble?.(this.#blocked ? "blocked" : "");
    this.#again();
  }

  #take(message: LiveMessage): void {
    if (!("sub" in message)) return;
    const { sub } = message;
    const listener = this.#chats.get(sub)?.listener;
    if (!listener) return;
    switch (message.type) {
      case "events":
        return listener.events(message.events);
      case "session":
        listener.trouble?.(""); // the first message after the computer is back
        return listener.session(message.status);
      case "offline":
        return listener.trouble?.("offline");
      case "gone":
        return listener.gone();
      case "closed":
        return listener.closed?.(message.reason);
    }
  }
}
