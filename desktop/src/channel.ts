// The channel of the aiflow service (ServiceInstance in the aiflow sources): the named pipe `aiflow-<key>` of the
// home, one JSON line in, one line out. The key is the first 16 hex digits of SHA-256 (UTF-8) of the full home path,
// in lower case on Windows: the shell finds the service of its home with the same name as aiflow does.
import { createHash } from "node:crypto";
import { connect } from "node:net";
import { tmpdir } from "node:os";
import { join, posix, win32 } from "node:path";
import { panelUrl } from "./args";
import { isPanel, isWaitingPage, needsPanelLoad, type PageState } from "./nav";

/** The longest line, in bytes (as the service). */
export const MAX_LINE = 64 * 1024;

/** The key of a home path that is already full and in its case. */
export function hashKey(path: string): string {
  return createHash("sha256").update(path, "utf8").digest("hex").slice(0, 16);
}

/** The key of a home: the full path without a trailing separator, in lower case on Windows. */
export function homeKey(home: string, platform: NodeJS.Platform = process.platform): string {
  const full = platform === "win32" ? win32.resolve(home).toLowerCase() : posix.resolve(home);
  return hashKey(full);
}

/** The path of the pipe of the service of a home (`\\.\pipe\…`; the socket file of .NET elsewhere). */
export function pipePath(home: string, platform: NodeJS.Platform = process.platform): string {
  const name = `takt-${homeKey(home, platform)}`;
  return platform === "win32" ? `\\\\.\\pipe\\${name}` : join(tmpdir(), `CoreFxPipe_${name}`);
}

/** A reply line as an object, else undefined. */
export function parseReply(line: string | undefined): Record<string, unknown> | undefined {
  if (!line) return undefined;
  try {
    const value: unknown = JSON.parse(line);
    return value && typeof value === "object" && !Array.isArray(value) ? (value as Record<string, unknown>) : undefined;
  } catch {
    return undefined;
  }
}

/** The answer of `ping`. */
export interface Ping {
  pid: number;
  version: string;
  /** The panel address; undefined when the panel is off or the address is not local. */
  url?: string;
}

/** The answer of `ping` when it is a good one, else undefined. */
export function parsePing(reply: Record<string, unknown> | undefined): Ping | undefined {
  if (!reply || reply.ok !== true) return undefined;
  return {
    pid: typeof reply.pid === "number" ? reply.pid : 0,
    version: typeof reply.version === "string" ? reply.version : "",
    url: panelUrl(typeof reply.url === "string" ? reply.url : undefined),
  };
}

/** Sends one message; → the reply, or undefined (no service, no answer in time, a broken reply). */
export function request(path: string, message: object, timeoutMs = 5000): Promise<Record<string, unknown> | undefined> {
  return new Promise((done) => {
    let buffer = Buffer.alloc(0);
    let finished = false;
    const socket = connect(path);
    const finish = (reply: Record<string, unknown> | undefined) => {
      if (finished) return;
      finished = true;
      clearTimeout(timer);
      socket.destroy();
      done(reply);
    };
    const timer = setTimeout(() => finish(undefined), timeoutMs);
    socket.on("connect", () => socket.write(`${JSON.stringify(message)}\n`));
    socket.on("data", (chunk: Buffer) => {
      buffer = Buffer.concat([buffer, chunk]);
      const end = buffer.indexOf(0x0a);
      if (end >= 0) finish(parseReply(buffer.subarray(0, end).toString("utf8")));
      else if (buffer.length > MAX_LINE) finish(undefined);
    });
    socket.on("end", () => finish(parseReply(buffer.toString("utf8"))));
    socket.on("close", () => finish(parseReply(buffer.toString("utf8"))));
    socket.on("error", () => finish(undefined));
  });
}

/** `ping` to the service of a home. */
export async function ping(home: string, timeoutMs = 5000): Promise<Ping | undefined> {
  return parsePing(await request(pipePath(home), { cmd: "ping" }, timeoutMs));
}

/** The address is a ready sign-in link of a panel (`/signin?code=…`). */
export function isSignIn(url: string): boolean {
  return new URL(url).pathname === "/signin";
}

/** The panel address of a sign-in link (its `#…` stays); any other address as it is. */
export function plainAddress(url: string): string {
  const parsed = new URL(url);
  return isSignIn(url) ? `${parsed.origin}/${parsed.hash}` : url;
}

/**
 * The address to load for `url` after the answer of `panel_link`: the sign-in link of the same panel, else `url` itself
 * (no answer, a service that does not know the command, an address that is not local).
 */
export function parseLink(reply: Record<string, unknown> | undefined, url: string): string {
  const link = reply?.ok === true && typeof reply.url === "string" ? panelUrl(reply.url) : undefined;
  return link && new URL(link).origin === new URL(url).origin ? link : url;
}

/** Asks the service of a home for the one-time sign-in link of its panel address. */
export async function signInLink(home: string, url: string, timeoutMs = 5000): Promise<string> {
  return parseLink(await request(pipePath(home), { cmd: "panel_link", url }, timeoutMs), url);
}

/**
 * The sign-in link that aiflow gave with `--url`: the panel of one project (`aiflow ui --port`) has no service to ask.
 * It works once, so it is given out once, and the shell remembers only the plain address.
 */
export class ReadyLink {
  private link: string | undefined;

  /** Takes an address of the command line; → the plain address. */
  accept(url: string): string {
    this.link = isSignIn(url) ? url : undefined;
    return plainAddress(url);
  }

  /** A link waits to be loaded. */
  get waits(): boolean {
    return this.link !== undefined;
  }

  /** The link for a load of `url`, one time; undefined: ask the service. */
  take(url: string): string | undefined {
    const link = this.link;
    this.link = undefined;
    return link && plainAddress(link) === url ? link : undefined;
  }
}

/** What the shell does after a ping. */
export type Step = { kind: "load"; url: string } | { kind: "wait"; startUp: boolean };

/**
 * The next step after a ping: the panel of the running service (the address the shell was given when it is of the
 * same service, it may carry `#…`), else the waiting page; `startUp`: start `aiflow up` (no service answers and the
 * shell may still start it).
 */
export function nextStep(answer: Ping | undefined, target: string | undefined, canStart: boolean): Step {
  if (answer?.url) {
    const same = target !== undefined && new URL(target).origin === new URL(answer.url).origin;
    return { kind: "load", url: same ? target : answer.url };
  }
  return { kind: "wait", startUp: answer === undefined && canStart };
}

export const LOAD_TIMEOUT_MS = 15_000;

export interface PanelLoaderDeps {
  ready: ReadyLink;
  ping: (timeoutMs: number) => Promise<Ping | undefined>;
  signInLink: (url: string, timeoutMs: number) => Promise<string>;
  hasWindow: () => boolean;
  createWindow: (url: string | undefined) => void;
  currentUrl: () => string;
  loadURL: (address: string) => Promise<void>;
  loadWaiting: (error?: string) => Promise<void>;
  reloadContents: () => void;
  startUp: () => void;
  openLink: () => void;
  initialTarget?: string;
  retryMs?: number;
  loadTimeoutMs?: number;
  setIntervalFn?: (fn: () => void, ms: number) => unknown;
  clearIntervalFn?: (id: unknown) => void;
  setTimeoutFn?: (fn: () => void, ms: number) => unknown;
  clearTimeoutFn?: (id: unknown) => void;
}

/**
 * Coordinates loading the panel, showing the waiting page, retrying via ping, and recovering from failed,
 * aborted, hung, or crashed navigations.
 */
export class PanelLoader {
  target: string | undefined;
  waiting = false;
  page: PageState = "none";
  error: string | undefined;
  private loads = 0;
  private retry: unknown = null;
  private loadWatch: unknown = null;
  private mayStart = false;
  private startedUp = false;
  private checking = false;
  private readonly retryMs: number;
  private readonly loadTimeoutMs: number;
  private readonly setIntervalFn: (fn: () => void, ms: number) => unknown;
  private readonly clearIntervalFn: (id: unknown) => void;
  private readonly setTimeoutFn: (fn: () => void, ms: number) => unknown;
  private readonly clearTimeoutFn: (id: unknown) => void;

  constructor(private readonly deps: PanelLoaderDeps) {
    this.target = deps.initialTarget;
    this.retryMs = deps.retryMs ?? 3000;
    this.loadTimeoutMs = deps.loadTimeoutMs ?? LOAD_TIMEOUT_MS;
    this.setIntervalFn = deps.setIntervalFn ?? ((fn, ms) => setInterval(fn, ms));
    this.clearIntervalFn = deps.clearIntervalFn ?? ((id) => clearInterval(id as NodeJS.Timeout));
    this.setTimeoutFn = deps.setTimeoutFn ?? ((fn, ms) => setTimeout(fn, ms));
    this.clearTimeoutFn = deps.clearTimeoutFn ?? ((id) => clearTimeout(id as NodeJS.Timeout));
  }

  get origin(): string {
    return this.target ? new URL(this.target).origin : "";
  }

  stopRetry(): void {
    if (this.retry !== null) this.clearIntervalFn(this.retry);
    this.retry = null;
  }

  stopLoadWatch(): void {
    if (this.loadWatch !== null) this.clearTimeoutFn(this.loadWatch);
    this.loadWatch = null;
  }

  /** Navigates only the `#…` hash on an already-loaded panel without resetting state or starting a watchdog. */
  showHash(address: string): void {
    if (!this.deps.hasWindow()) return;
    void this.deps.loadURL(address).catch(() => {
      // hash navigation on a live panel; a dead panel is handled by did-fail-load or next check
    });
  }

  /** Loads the panel signed in: with the ready link of `--url`, else with a link that the service gives. */
  load(url: string): void {
    this.stopRetry();
    this.stopLoadWatch();
    this.waiting = false;
    this.error = undefined;
    this.page = "none";
    const turn = ++this.loads;

    const startLoad = (address: string) => {
      if (turn !== this.loads || !this.deps.hasWindow()) return;
      this.stopLoadWatch();
      this.loadWatch = this.setTimeoutFn(() => {
        this.loadWatch = null;
        if (turn === this.loads && this.page === "none") this.showWaiting();
      }, this.loadTimeoutMs);
      void this.deps.loadURL(address).then(
        () => {
          if (turn !== this.loads) return;
          this.stopLoadWatch();
          if (this.page === "none") this.showWaiting();
        },
        () => {
          if (turn !== this.loads) return;
          this.stopLoadWatch();
          if (this.page === "none") this.showWaiting();
        },
      );
    };

    const readyLink = this.deps.ready.take(url);
    if (readyLink) {
      startLoad(readyLink);
      return;
    }
    void this.deps.signInLink(url, this.retryMs).then(
      (address) => {
        if (turn === this.loads) startLoad(address);
      },
      () => {
        if (turn === this.loads && this.page === "none") this.showWaiting();
      },
    );
  }

  /** Shows a fatal startup or migration error on waiting.html and pauses automatic polling until the user retries. */
  setError(message: string): void {
    this.error = message;
    this.waiting = true;
    this.page = "none";
    this.loads += 1;
    this.stopLoadWatch();
    this.stopRetry();
    if (this.deps.hasWindow()) {
      void this.deps.loadWaiting(message).catch(() => {
        // best-effort error display
      });
    }
  }

  /** Clears any startup error and retries connecting to or starting the service. */
  retryStart(): void {
    this.error = undefined;
    this.mayStart = true;
    this.startedUp = false;
    if (this.deps.hasWindow()) {
      this.showWaiting(true);
    }
    void this.check();
  }

  /** The service does not answer: the waiting page, and the panel again as soon as the service answers its ping. */
  showWaiting(force = false): void {
    if (!this.deps.hasWindow() || (this.waiting && !force)) return;
    this.waiting = true;
    this.page = "none";
    this.loads += 1;
    this.stopLoadWatch();
    if (force || !isWaitingPage(this.deps.currentUrl())) {
      void this.deps.loadWaiting(this.error).catch(() => {
        // retry loop still runs and will attempt panel load once the service responds
      });
    }
    this.stopRetry();
    if (!this.error) {
      this.retry = this.setIntervalFn(() => void this.check(), this.retryMs);
    }
  }

  /** Asks the service for its panel: loads it, or shows the waiting page (and starts the service when the user may). */
  async check(): Promise<void> {
    if (this.checking) return;
    this.checking = true;
    const turn = this.loads;
    try {
      const answer = await this.deps.ping(this.retryMs);
      if (turn !== this.loads) return;
      const step = nextStep(answer, this.target, this.mayStart && !this.startedUp);
      if (step.kind === "load") {
        const changed = step.url !== this.target;
        this.target = step.url;
        this.error = undefined;
        this.mayStart = false;
        this.startedUp = false;
        if (!this.deps.hasWindow()) this.deps.createWindow(step.url);
        else if (changed || needsPanelLoad(this.waiting, this.page, this.deps.currentUrl(), this.origin)) {
          this.load(step.url);
        } else {
          this.deps.openLink();
        }
        return;
      }
      if (step.startUp) {
        this.startedUp = true;
        this.deps.startUp();
      }
      if (!this.deps.hasWindow()) this.deps.createWindow(undefined);
      else this.showWaiting();
    } finally {
      this.checking = false;
    }
  }

  /** The user opened the shell without an address: the panel of the running service, else the service is started. */
  userStart(): void {
    this.mayStart = true;
    this.startedUp = false;
    void this.check();
  }

  onNavigate(url: string, code: number): void {
    if (isPanel(url, this.origin)) {
      this.stopLoadWatch();
      this.page = code === 401 ? "refused" : "panel";
    } else {
      this.page = "none";
    }
  }

  onFailLoad(code: number, failed: string, isMainFrame: boolean): void {
    // -3: aborted (a new navigation replaced this one; loadURL rejection still recovers if this load was current)
    if (isMainFrame && code !== -3 && isPanel(failed, this.origin)) this.showWaiting();
  }

  onRenderProcessGone(): void {
    this.page = "none";
    this.showWaiting(true);
  }

  /** Handles a second open on an existing window. */
  reopen(given: string | undefined): void {
    const url = given ? this.deps.ready.accept(given) : undefined;
    if (url) {
      const moved = new URL(url).origin !== this.origin;
      this.target = url;
      const hash = new URL(url).hash.length > 1;
      if (moved || this.deps.ready.waits || needsPanelLoad(this.waiting, this.page, this.deps.currentUrl(), this.origin)) {
        this.load(url);
      } else if (hash) {
        // the panel is there: only its #… changes, a sign-in would load the page again and close its consoles
        this.showHash(url);
      }
      return;
    }
    // the panel may be of a service that is gone (aiflow down): ask again; the same address is not reloaded
    this.userStart();
  }

  /** Handles F5 / Ctrl+R in the main window. */
  reload(): void {
    if (needsPanelLoad(this.waiting, this.page, this.deps.currentUrl(), this.origin)) {
      if (this.target) this.load(this.target);
      else void this.check();
      return;
    }
    this.deps.reloadContents();
  }

  /** Stops all timers and invalidates in-flight loads when the main window closes. */
  dispose(): void {
    this.stopRetry();
    this.stopLoadWatch();
    this.waiting = false;
    this.page = "none";
    this.loads += 1;
  }
}
