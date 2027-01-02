import { test } from "node:test";
import assert from "node:assert/strict";
import { createServer, type Server } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  hashKey,
  homeKey,
  nextStep,
  PanelLoader,
  parseLink,
  parsePing,
  parseReply,
  pipePath,
  plainAddress,
  ReadyLink,
  request,
  signInLink,
  type Ping,
} from "./channel";

// the same vector is in ServiceInstanceTests of the takt service: both sides find one pipe
test("the key is the start of sha256 of the home path, shared with the service", () => {
  assert.equal(hashKey("c:\\users\\u\\.aiflow"), "d2005583265c2f72");
  assert.equal(homeKey("C:\\Users\\U\\.aiflow\\", "win32"), "d2005583265c2f72");
  assert.equal(pipePath("C:\\Users\\U\\.aiflow", "win32"), "\\\\.\\pipe\\takt-d2005583265c2f72");
});

test("a reply is one JSON object", () => {
  assert.deepEqual(parseReply('{"ok":true,"how":"x"}'), { ok: true, how: "x" });
  assert.equal(parseReply("not json"), undefined);
  assert.equal(parseReply("[1]"), undefined);
  assert.equal(parseReply(undefined), undefined);
});

test("ping keeps a local panel address only", () => {
  assert.deepEqual(parsePing({ ok: true, pid: 7, version: "2.1.0", url: "http://127.0.0.1:8765/" }), {
    pid: 7,
    version: "2.1.0",
    url: "http://127.0.0.1:8765/",
  });
  assert.equal(parsePing({ ok: true, pid: 7, version: "2.1.0", url: "" })?.url, undefined);
  assert.equal(parsePing({ ok: true, url: "http://example.com/" })?.url, undefined);
  assert.equal(parsePing({ ok: false, error: "x" }), undefined);
});

test("the next step loads the panel, keeps an address of the same service, or waits", () => {
  const up = { pid: 1, version: "2.1.0", url: "http://127.0.0.1:8765/" };
  assert.deepEqual(nextStep(up, undefined, true), { kind: "load", url: "http://127.0.0.1:8765/" });
  assert.deepEqual(nextStep(up, "http://127.0.0.1:8765/#open=p/t", true), { kind: "load", url: "http://127.0.0.1:8765/#open=p/t" });
  assert.deepEqual(nextStep(up, "http://127.0.0.1:9000/#open=p/t", true), { kind: "load", url: "http://127.0.0.1:8765/" });
  assert.deepEqual(nextStep(undefined, undefined, true), { kind: "wait", startUp: true });
  assert.deepEqual(nextStep(undefined, undefined, false), { kind: "wait", startUp: false });
  // the service answers without its panel: nothing to start
  assert.deepEqual(nextStep({ pid: 1, version: "2.1.0" }, undefined, true), { kind: "wait", startUp: false });
});

test("panel_link gives the sign-in link of the same panel, else the plain address", () => {
  const url = "http://127.0.0.1:8765/#open=p/t";
  const link = "http://127.0.0.1:8765/signin?code=1.a.b#open=p/t";
  assert.equal(parseLink({ ok: true, url: link }, url), link);
  assert.equal(parseLink({ ok: true, url }, url), url);
  // no answer, an older service, another panel, an address that is not local
  assert.equal(parseLink(undefined, url), url);
  assert.equal(parseLink({ ok: false, error: "unknown command: panel_link" }, url), url);
  assert.equal(parseLink({ ok: true }, url), url);
  assert.equal(parseLink({ ok: true, url: "http://127.0.0.1:9000/signin?code=1.a.b" }, url), url);
  assert.equal(parseLink({ ok: true, url: "http://example.com/signin?code=1.a.b" }, url), url);
});

test("without a service the sign-in link is the plain address", async () => {
  const home = join(tmpdir(), `takt-test-none-${process.pid}`);
  assert.equal(await signInLink(home, "http://127.0.0.1:8765/", 1000), "http://127.0.0.1:8765/");
});

test("a sign-in link of --url is loaded once and only the plain address is remembered", () => {
  const link = "http://127.0.0.1:9100/signin?code=1.a.b#open=p/t";
  const plain = "http://127.0.0.1:9100/#open=p/t";
  const ready = new ReadyLink();
  assert.equal(ready.accept(link), plain);
  assert.equal(ready.waits, true);
  assert.equal(ready.take(plain), link);
  assert.equal(ready.waits, false);
  assert.equal(ready.take(plain), undefined);
  // a plain address needs the service, and it drops a link that was not loaded
  ready.accept(link);
  assert.equal(ready.accept("http://127.0.0.1:8765/"), "http://127.0.0.1:8765/");
  assert.equal(ready.waits, false);
  // a link of another panel than the one that loads is not used
  ready.accept(link);
  assert.equal(ready.take("http://127.0.0.1:8765/"), undefined);
  assert.equal(plainAddress("http://127.0.0.1:9100/signin?code=1.a.b"), "http://127.0.0.1:9100/");
});

function serve(onLine: (line: string, reply: (text: string) => void) => void): Promise<{ server: Server; path: string }> {
  const name = `takt-test-${process.pid}-${Math.random().toString(16).slice(2)}`;
  const path = process.platform === "win32" ? `\\\\.\\pipe\\${name}` : join(tmpdir(), `${name}.sock`);
  const server = createServer((socket) => {
    let text = "";
    socket.on("data", (chunk) => {
      text += chunk.toString("utf8");
      const end = text.indexOf("\n");
      if (end >= 0) onLine(text.slice(0, end), (answer) => socket.end(`${answer}\n`));
    });
  });
  return new Promise((done) => server.listen(path, () => done({ server, path })));
}

function closeServer(server: Server): Promise<void> {
  return new Promise((resolve) => server.close(() => resolve()));
}

test("request sends one line and reads the reply", async () => {
  const { server, path } = await serve((line, reply) => {
    const message = JSON.parse(line) as { cmd: string };
    reply(JSON.stringify({ ok: true, pid: 7, version: "2.1.0", url: "http://127.0.0.1:8765/", got: message.cmd }));
  });
  try {
    const answer = await request(path, { cmd: "ping" });
    assert.equal(answer?.got, "ping");
    assert.equal(parsePing(answer)?.url, "http://127.0.0.1:8765/");
  } finally {
    await closeServer(server);
  }
});

test("a silent service is no answer after the timeout", async () => {
  const { server, path } = await serve(() => {
    // never replies
  });
  try {
    assert.equal(await request(path, { cmd: "ping" }, 200), undefined);
  } finally {
    await closeServer(server);
  }
});

test("no service is no answer", async () => {
  const name = `takt-test-none-${process.pid}-${Math.random().toString(16).slice(2)}`;
  const path = process.platform === "win32" ? `\\\\.\\pipe\\${name}` : join(tmpdir(), `${name}.sock`);
  assert.equal(await request(path, { cmd: "ping" }, 1000), undefined);
});

test("request finishes promptly when server destroys socket without newline", async () => {
  const name = `takt-test-abrupt-${process.pid}-${Math.random().toString(16).slice(2)}`;
  const path = process.platform === "win32" ? `\\\\.\\pipe\\${name}` : join(tmpdir(), `${name}.sock`);
  const server = createServer((socket) => {
    socket.once("data", () => {
      socket.destroy();
    });
  });
  await new Promise<void>((done) => server.listen(path, () => done()));
  try {
    const start = Date.now();
    const answer = await request(path, { cmd: "ping" }, 5000);
    const elapsed = Date.now() - start;
    assert.equal(answer, undefined);
    assert.ok(elapsed < 3500, `expected prompt resolution on abrupt close, got ${elapsed}ms`);
  } finally {
    await closeServer(server);
  }
});

interface FakeTimers {
  intervals: Map<number, () => void>;
  timeouts: Map<number, () => void>;
  setIntervalFn: (fn: () => void, ms: number) => unknown;
  clearIntervalFn: (id: unknown) => void;
  setTimeoutFn: (fn: () => void, ms: number) => unknown;
  clearTimeoutFn: (id: unknown) => void;
  runIntervals: () => void;
  runTimeouts: () => void;
}

function fakeTimers(): FakeTimers {
  let nextId = 1;
  const intervals = new Map<number, () => void>();
  const timeouts = new Map<number, () => void>();
  return {
    intervals,
    timeouts,
    setIntervalFn: (fn) => {
      const id = nextId++;
      intervals.set(id, fn);
      return id;
    },
    clearIntervalFn: (id) => {
      intervals.delete(id as number);
    },
    setTimeoutFn: (fn) => {
      const id = nextId++;
      timeouts.set(id, fn);
      return id;
    },
    clearTimeoutFn: (id) => {
      timeouts.delete(id as number);
    },
    runIntervals: () => {
      for (const fn of [...intervals.values()]) fn();
    },
    runTimeouts: () => {
      for (const [id, fn] of [...timeouts.entries()]) {
        timeouts.delete(id);
        fn();
      }
    },
  };
}

function flush(): Promise<void> {
  return new Promise((resolve) => setImmediate(resolve));
}

const PANEL_URL = "http://127.0.0.1:8765/";
const WAITING_URL = "file:///C:/app/static/waiting.html?lang=ru";

function createHarness(overrides?: {
  initialTarget?: string;
  currentUrl?: string;
  ping?: (timeoutMs: number) => Promise<Ping | undefined>;
  signInLink?: (url: string, timeoutMs: number) => Promise<string>;
  loadURL?: (address: string) => Promise<void>;
  loadWaiting?: (error?: string) => Promise<void>;
}) {
  const timers = fakeTimers();
  let currentUrl = overrides?.currentUrl ?? WAITING_URL;
  const loadedUrls: string[] = [];
  const waitingErrors: (string | undefined)[] = [];
  let waitingLoads = 0;
  let reloads = 0;
  let startUps = 0;
  let openLinks = 0;
  const ready = new ReadyLink();
  const loader = new PanelLoader({
    ready,
    initialTarget: overrides?.initialTarget ?? PANEL_URL,
    ping: overrides?.ping ?? (async () => ({ pid: 1, version: "2.1.0", url: PANEL_URL })),
    signInLink: overrides?.signInLink ?? (async (url) => `${new URL(url).origin}/signin?code=1.a.b${new URL(url).hash}`),
    hasWindow: () => true,
    createWindow: () => {},
    currentUrl: () => currentUrl,
    loadURL: async (address) => {
      loadedUrls.push(address);
      if (overrides?.loadURL) return overrides.loadURL(address);
    },
    loadWaiting: async (error) => {
      waitingLoads += 1;
      waitingErrors.push(error);
      currentUrl = WAITING_URL;
      if (overrides?.loadWaiting) return overrides.loadWaiting(error);
    },
    reloadContents: () => {
      reloads += 1;
    },
    startUp: () => {
      startUps += 1;
    },
    openLink: () => {
      openLinks += 1;
    },
    setIntervalFn: timers.setIntervalFn,
    clearIntervalFn: timers.clearIntervalFn,
    setTimeoutFn: timers.setTimeoutFn,
    clearTimeoutFn: timers.clearTimeoutFn,
  });
  return {
    loader,
    timers,
    loadedUrls,
    waitingErrors,
    setCurrentUrl: (url: string) => {
      currentUrl = url;
    },
    get waitingLoads() {
      return waitingLoads;
    },
    get reloads() {
      return reloads;
    },
    get startUps() {
      return startUps;
    },
    get openLinks() {
      return openLinks;
    },
  };
}

test("loadURL rejection without did-fail-load re-enters waiting, restarts retry, and recovers", async () => {
  let failOnce = true;
  const h = createHarness({
    currentUrl: WAITING_URL,
    loadURL: async (address) => {
      if (failOnce) {
        failOnce = false;
        throw Object.assign(new Error("ERR_ABORTED"), { errno: -3 });
      }
      h.setCurrentUrl(PANEL_URL);
      h.loader.onNavigate(address, 200);
    },
  });

  h.loader.load(PANEL_URL);
  await flush();

  assert.equal(h.loader.waiting, true);
  assert.equal(h.loader.page, "none");
  assert.equal(h.timers.intervals.size, 1);
  // already on waiting.html: no redundant loadFile
  assert.equal(h.waitingLoads, 0);

  // retry ticks and service answers: recovers to panel
  h.timers.runIntervals();
  await flush();
  await flush();

  assert.equal(h.loader.waiting, false);
  assert.equal(h.loader.page, "panel");
  assert.equal(h.timers.intervals.size, 0);
  assert.equal(h.loadedUrls.length, 2);
});

test("loadURL resolving without navigating to panel re-enters waiting", async () => {
  const h = createHarness({
    currentUrl: WAITING_URL,
    loadURL: async () => {
      // resolves without calling onNavigate to the panel
    },
  });

  h.loader.load(PANEL_URL);
  await flush();

  assert.equal(h.loader.waiting, true);
  assert.equal(h.loader.page, "none");
  assert.equal(h.timers.intervals.size, 1);
});

test("loadURL hanging past loadTimeoutMs triggers waiting via watchdog and restarts retry", async () => {
  const h = createHarness({
    currentUrl: WAITING_URL,
    loadURL: () => new Promise(() => {
      // hangs forever
    }),
  });

  h.loader.load(PANEL_URL);
  await flush();

  assert.equal(h.loader.waiting, false);
  assert.equal(h.timers.timeouts.size, 1);
  assert.equal(h.timers.intervals.size, 0);

  h.timers.runTimeouts();

  assert.equal(h.loader.waiting, true);
  assert.equal(h.loader.page, "none");
  assert.equal(h.timers.intervals.size, 1);
});

test("reopen with same-origin URL while stuck on waiting.html with waiting=false triggers load", async () => {
  const h = createHarness({
    currentUrl: WAITING_URL,
    loadURL: async (address) => {
      h.setCurrentUrl(PANEL_URL);
      h.loader.onNavigate(address, 200);
    },
  });
  h.loader.waiting = false;
  h.loader.page = "none";

  h.loader.reopen(PANEL_URL);
  await flush();

  assert.equal(h.loadedUrls.length, 1);
  assert.equal(h.loader.page, "panel");
});

test("reopen with same-origin no-hash URL while panel is healthy does not reload", async () => {
  const h = createHarness({ currentUrl: PANEL_URL });
  h.loader.onNavigate(PANEL_URL, 200);

  h.loader.reopen(PANEL_URL);
  await flush();

  assert.equal(h.loadedUrls.length, 0);
  assert.equal(h.loader.page, "panel");
});

test("reopen with same-origin hash URL while panel is healthy does hash-only navigation", async () => {
  let signInCalls = 0;
  const h = createHarness({
    currentUrl: PANEL_URL,
    signInLink: async (url) => {
      signInCalls += 1;
      return url;
    },
  });
  h.loader.onNavigate(PANEL_URL, 200);

  h.loader.reopen(`${PANEL_URL}#open=p/t`);
  await flush();

  assert.equal(signInCalls, 0);
  assert.deepEqual(h.loadedUrls, [`${PANEL_URL}#open=p/t`]);
  assert.equal(h.timers.timeouts.size, 0);
  assert.equal(h.loader.page, "panel");
});

test("stale check ping returning undefined after reopen does not clobber reopen load", async () => {
  let resolvePing!: (value: Ping | undefined) => void;
  const h = createHarness({
    currentUrl: WAITING_URL,
    ping: () =>
      new Promise<Ping | undefined>((resolve) => {
        resolvePing = resolve;
      }),
    loadURL: async (address) => {
      h.setCurrentUrl(PANEL_URL);
      h.loader.onNavigate(address, 200);
    },
  });

  const checking = h.loader.check();
  h.loader.reopen(PANEL_URL);
  resolvePing(undefined);
  await checking;
  await flush();

  assert.equal(h.loader.waiting, false);
  assert.equal(h.loader.page, "panel");
  assert.equal(h.waitingLoads, 0);
  assert.equal(h.loadedUrls.length, 1);
});

test("render-process-gone forces waiting reload and starts retry even when already on waiting.html", async () => {
  const h = createHarness({ currentUrl: PANEL_URL });
  h.loader.onNavigate(PANEL_URL, 200);

  // crash while on panel
  h.loader.onRenderProcessGone();
  assert.equal(h.loader.waiting, true);
  assert.equal(h.loader.page, "none");
  assert.equal(h.waitingLoads, 1);
  assert.equal(h.timers.intervals.size, 1);

  // crash again while already on waiting.html
  h.loader.onRenderProcessGone();
  assert.equal(h.waitingLoads, 2);
  assert.equal(h.timers.intervals.size, 1);
});

test("repeated showWaiting when already on waiting.html does not re-invoke loadWaiting", () => {
  const h = createHarness({ currentUrl: WAITING_URL });

  h.loader.showWaiting();
  assert.equal(h.waitingLoads, 0);
  assert.equal(h.loader.waiting, true);
  assert.equal(h.timers.intervals.size, 1);

  h.loader.showWaiting();
  assert.equal(h.waitingLoads, 0);
});

test("reload loads panel when stuck on waiting.html and reloads contents when panel is healthy", async () => {
  const h = createHarness({
    currentUrl: WAITING_URL,
    loadURL: async (address) => {
      h.setCurrentUrl(PANEL_URL);
      h.loader.onNavigate(address, 200);
    },
  });
  h.loader.waiting = false;
  h.loader.page = "none";

  h.loader.reload();
  await flush();
  assert.equal(h.loadedUrls.length, 1);
  assert.equal(h.reloads, 0);

  h.loader.reload();
  assert.equal(h.reloads, 1);
});

test("onNavigate away from panel resets page to none", () => {
  const h = createHarness({ currentUrl: PANEL_URL });
  h.loader.onNavigate(PANEL_URL, 200);
  assert.equal(h.loader.page, "panel");

  h.loader.onNavigate(WAITING_URL, 200);
  assert.equal(h.loader.page, "none");
});

test("setError shows error on waiting page, pauses polling, and retry clears error and restarts startup", async () => {
  let serviceUp = false;
  const h = createHarness({
    currentUrl: WAITING_URL,
    ping: async () => (serviceUp ? { pid: 1, version: "2.1.0", url: PANEL_URL } : undefined),
    loadURL: async (address) => {
      h.setCurrentUrl(PANEL_URL);
      h.loader.onNavigate(address, 200);
    },
  });

  h.loader.setError("migration blocked");
  assert.equal(h.loader.error, "migration blocked");
  assert.equal(h.loader.waiting, true);
  assert.equal(h.timers.intervals.size, 0);
  assert.deepEqual(h.waitingErrors, ["migration blocked"]);

  // retry while service is still down clears error and starts takt up
  h.loader.retryStart();
  await flush();
  assert.equal(h.loader.error, undefined);
  assert.equal(h.startUps, 1);
  assert.equal(h.timers.intervals.size, 1);
  assert.deepEqual(h.waitingErrors, ["migration blocked", undefined]);

  // once service answers, panel loads cleanly
  serviceUp = true;
  h.timers.runIntervals();
  await flush();
  await flush();
  assert.equal(h.loader.page, "panel");
  assert.equal(h.loader.error, undefined);
});
