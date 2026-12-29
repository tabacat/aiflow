import { type ChildProcess, spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { readFileSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import {
  type CanUseTool,
  getSessionMessages as sdkGetSessionMessages,
  type HookInput,
  type Options,
  type PermissionResult,
  type Query,
  query as sdkQuery,
  type SDKMessage,
  type SDKUserMessage,
  type SpawnedProcess,
  type SpawnOptions,
} from "@anthropic-ai/claude-agent-sdk";

export const MIN_CLAUDE_VERSION = "2.1.354";
const MinAutocompact = 100_000;
const Skipped = "(the user skipped this question)";
export const Withdrawn =
  "The question was withdrawn, the user did not answer it: a message came meanwhile and follows. Read it and act on it. " +
  "If you still need the answer after that, ask again.";
const CompactionStopped = "сжатие прервано";

const ConnectionKeys = [
  "env",
  "apiKeyHelper",
  "customHeadersHelper",
  "awsAuthRefresh",
  "awsCredentialExport",
  "gcpAuthRefresh",
  "forceLoginMethod",
  "forceLoginGatewayUrl",
  "model",
  "effortLevel",
] as const;

const KnownCategories = new Set([
  "system_prompt",
  "system_tools",
  "mcp_tools",
  "mcp_instructions",
  "memory_files",
  "skills",
  "custom_agents",
  "messages",
  "autocompact_buffer",
  "free_space",
]);

type Obj = Record<string, unknown>;

export interface AdapterTiming {
  taken: number;
  followUp: number;
}

export const DefaultTiming: AdapterTiming = {
  taken: 50,
  followUp: 10_000,
};

export interface ClaudeSdkDeps {
  query: typeof sdkQuery;
  getSessionMessages: typeof sdkGetSessionMessages;
  spawnProcess?: (argv: string[], options: SpawnOptions) => SpawnedProcess;
}

export interface AdapterOut {
  send(msg: Obj): void;
  free(): Promise<boolean>;
}

interface Totals {
  input: number;
  output: number;
  reasoning: number;
  cache_read: number;
  cache_write: number;
  cost: number;
}

interface PendingAsk {
  ask: Obj;
  settle: (result: PermissionResult) => void;
  onReply: (reply: string | string[], text?: string) => PermissionResult;
  cleanup: () => void;
}

interface CompactState {
  resolve: (res: { after?: number }) => void;
  reject: (err: Error) => void;
  done: { after?: number } | null;
  error: string;
  stopped: boolean;
  timer: ReturnType<typeof setTimeout> | null;
}

function obj(value: unknown): Obj {
  return value && typeof value === "object" && !Array.isArray(value) ? (value as Obj) : {};
}

function str(value: unknown): string {
  return typeof value === "string" ? value : "";
}

function num(value: unknown): number {
  return typeof value === "number" && Number.isFinite(value) ? value : 0;
}

function zeroTotals(): Totals {
  return { input: 0, output: 0, reasoning: 0, cache_read: 0, cache_write: 0, cost: 0 };
}

function totalsOf(raw: unknown): Totals {
  const o = obj(raw);
  return {
    input: num(o.input),
    output: num(o.output),
    reasoning: num(o.reasoning),
    cache_read: num(o.cache_read),
    cache_write: num(o.cache_write),
    cost: num(o.cost),
  };
}

/** Strips BUN_BE_BUN (case-insensitively on Windows) so a Bun-compiled claude CLI does not run as bun. */
export function stripBunBeBun(env: Record<string, string | undefined>): Record<string, string | undefined> {
  const result: Record<string, string | undefined> = {};
  for (const [k, v] of Object.entries(env)) {
    if (k.toUpperCase() === "BUN_BE_BUN") continue;
    if (v !== undefined) result[k] = v;
  }
  return result;
}

/** Merges base env with overrides; empty string deletes the key. */
export function mergeEnv(
  base: Record<string, string | undefined>,
  own?: Record<string, string | null | undefined>,
): Record<string, string | undefined> {
  const out: Record<string, string | undefined> = { ...base };
  if (!own) return out;
  for (const [k, v] of Object.entries(own)) {
    if (v === "" || v === null || v === undefined) {
      delete out[k];
    } else {
      out[k] = v;
    }
  }
  return out;
}

export function cliArgs(options: Pick<SpawnOptions, "command" | "args">, claudeArgv: string[]): string[] {
  const executable = claudeArgv[claudeArgv.length - 1];
  const at = options.args.indexOf(executable);
  if (options.command === executable || at < 0) {
    return options.args;
  }
  return options.args.slice(at + 1);
}

export function spawnClaudeProcess(claudeArgv: string[], options: SpawnOptions): SpawnedProcess {
  const [command, ...first] = claudeArgv;
  const args = [...first, ...cliArgs(options, claudeArgv)];
  const childEnv = stripBunBeBun((options.env ?? process.env) as Record<string, string | undefined>);
  const child: ChildProcess = spawn(command, args, {
    cwd: options.cwd,
    env: childEnv,
    stdio: ["pipe", "pipe", "pipe"],
    windowsHide: true,
  });

  if (options.signal) {
    const onAbort = () => {
      try {
        child.kill();
      } catch {
        // ignore
      }
    };
    if (options.signal.aborted) {
      onAbort();
    } else {
      options.signal.addEventListener("abort", onAbort, { once: true });
      child.once("exit", () => options.signal.removeEventListener("abort", onAbort));
    }
  }

  return child as unknown as SpawnedProcess;
}

export function withConnection(
  claudeConfig: Obj,
  launchEnv: Record<string, string | null | undefined> | undefined,
  env: Record<string, string | undefined>,
  readText: (path: string) => string = (p) => readFileSync(p, "utf8"),
): unknown {
  const ownSettings = claudeConfig.settings;
  if (typeof ownSettings === "string") {
    return ownSettings;
  }
  const configDir = env.CLAUDE_CONFIG_DIR || join(homedir(), ".claude");
  const settingsPath = join(configDir, "settings.json");
  let user: Obj = {};
  try {
    const raw = readText(settingsPath).replace(/^\uFEFF/, "");
    user = obj(JSON.parse(raw));
  } catch {
    // missing or unreadable
  }

  const merged: Obj = {};
  for (const key of ConnectionKeys) {
    if (key in user && user[key] !== undefined) {
      merged[key] = user[key];
    }
  }
  const ownObj = obj(ownSettings);
  Object.assign(merged, ownObj);

  const userEnv = obj(user.env);
  const ownEnv = obj(ownObj.env);
  const launchKeys = new Set(
    Object.keys(launchEnv ?? {}).map((k) => (process.platform === "win32" ? k.toLowerCase() : k)),
  );
  const rest: Obj = {};
  for (const [k, v] of Object.entries(userEnv)) {
    const lookup = process.platform === "win32" ? k.toLowerCase() : k;
    if (!launchKeys.has(lookup)) {
      rest[k] = v;
    }
  }
  if (Object.keys(rest).length > 0 || Object.keys(ownEnv).length > 0) {
    merged.env = { ...rest, ...ownEnv };
  }
  return merged;
}

export function toolTitle(name: string, input: unknown): string {
  const i = obj(input);
  for (const key of ["description", "command", "filePath", "file_path", "path", "pattern", "url", "query"]) {
    const value = i[key];
    if (typeof value === "string" && value.trim()) {
      const line = value.trim().split("\n")[0];
      return line.length > 120 ? `${line.slice(0, 117)}...` : line;
    }
  }
  return name;
}

export function diffOf(result: Obj): Obj | null {
  const path = str(result.filePath);
  if (!path) return null;
  if (Array.isArray(result.structuredPatch) && result.structuredPatch.length > 0) {
    let added = 0;
    let removed = 0;
    const lines: string[] = [];
    for (const h of result.structuredPatch) {
      const hunk = obj(h);
      lines.push(`@@ -${num(hunk.oldStart)},${num(hunk.oldLines)} +${num(hunk.newStart)},${num(hunk.newLines)} @@`);
      for (const l of Array.isArray(hunk.lines) ? hunk.lines : []) {
        const line = str(l);
        lines.push(line);
        if (line.startsWith("+")) added += 1;
        else if (line.startsWith("-")) removed += 1;
      }
    }
    return { path, added, removed, patch: lines.join("\n") };
  }
  if (result.type === "create" && typeof result.content === "string") {
    const contentLines = result.content.split("\n");
    const added = result.content.length ? contentLines.length : 0;
    return {
      path,
      added,
      removed: 0,
      patch: contentLines.map((l) => `+${l}`).join("\n"),
    };
  }
  return null;
}

export function contextOf(usage: unknown): Obj | null {
  const u = obj(usage);
  if (!Object.keys(u).length) return null;
  const used = num(u.totalTokens);
  const window = num(u.maxTokens);
  const categories: Obj[] = [];
  for (const raw of Array.isArray(u.categories) ? u.categories : []) {
    const c = obj(raw);
    let id = str(c.id || c.name);
    if (id === "compact_buffer") id = "autocompact_buffer";
    if (KnownCategories.has(id)) {
      categories.push({ key: id, tokens: num(c.tokens) });
    }
  }

  const groups: Obj = {};
  const mcpLoaded = new Map<string, { server: string; tools: number; tokens: number }>();
  const mcpDeferred = new Map<string, { server: string; tools: number }>();
  for (const raw of Array.isArray(u.mcpTools) ? u.mcpTools : []) {
    const t = obj(raw);
    const server = str(t.serverName) || "mcp";
    if (t.isLoaded === false) {
      const cur = mcpDeferred.get(server) ?? { server, tools: 0 };
      cur.tools += 1;
      mcpDeferred.set(server, cur);
    } else {
      const cur = mcpLoaded.get(server) ?? { server, tools: 0, tokens: 0 };
      cur.tools += 1;
      cur.tokens += num(t.tokens);
      mcpLoaded.set(server, cur);
    }
  }
  if (mcpLoaded.size) groups.mcp_tools = [...mcpLoaded.values()];
  if (mcpDeferred.size) groups.mcp_deferred = [...mcpDeferred.values()];

  const memFiles = (Array.isArray(u.memoryFiles) ? u.memoryFiles : [])
    .map((m) => obj(m))
    .map((m) => ({ path: str(m.path), tokens: num(m.tokens) }))
    .filter((m) => m.path);
  if (memFiles.length) groups.memory_files = memFiles;

  const agents = (Array.isArray(u.agents) ? u.agents : [])
    .map((a) => obj(a))
    .map((a) => ({ name: str(a.agentType || a.name), tokens: num(a.tokens) }))
    .filter((a) => a.name);
  if (agents.length) groups.agents = agents;

  const skillFrontmatter = obj(u.skills).skillFrontmatter;
  const skills = (Array.isArray(skillFrontmatter) ? skillFrontmatter : [])
    .map((s) => obj(s))
    .map((s) => ({ name: str(s.name), tokens: num(s.tokens) }))
    .filter((s) => s.name);
  if (skills.length) groups.skills = skills;

  const evt: Obj = {
    kind: "context",
    id: "context",
    used,
    window,
    categories,
  };
  if (u.isAutoCompactEnabled === true && num(u.autoCompactThreshold) > 0) {
    evt.threshold = num(u.autoCompactThreshold);
  }
  if (Object.keys(groups).length) {
    evt.groups = groups;
  }
  return evt;
}

class MessageQueue implements AsyncIterable<SDKUserMessage> {
  private readonly items: SDKUserMessage[] = [];
  private waiter: ((value: IteratorResult<SDKUserMessage>) => void) | null = null;
  private ended = false;

  push(text: string, sessionId: string, uuid?: string): void {
    if (this.ended) return;
    const msg: SDKUserMessage = {
      type: "user",
      session_id: sessionId,
      message: { role: "user", content: text },
      parent_tool_use_id: null,
      ...(uuid ? { uuid: uuid as `${string}-${string}-${string}-${string}-${string}` } : {}),
    };
    if (this.waiter) {
      const resolve = this.waiter;
      this.waiter = null;
      resolve({ value: msg, done: false });
    } else {
      this.items.push(msg);
    }
  }

  end(): void {
    if (this.ended) return;
    this.ended = true;
    if (this.waiter) {
      const resolve = this.waiter;
      this.waiter = null;
      resolve({ value: undefined as unknown as SDKUserMessage, done: true });
    }
  }

  [Symbol.asyncIterator](): AsyncIterator<SDKUserMessage> {
    return {
      next: () => {
        if (this.items.length > 0) {
          return Promise.resolve({ value: this.items.shift()!, done: false });
        }
        if (this.ended) {
          return Promise.resolve({ value: undefined as unknown as SDKUserMessage, done: true });
        }
        return new Promise((resolve) => {
          this.waiter = resolve;
        });
      },
    };
  }
}

export class ClaudeAdapter {
  private cli: Query | null = null;
  private input = new MessageQueue();
  private threadId = "";
  private cwd = "";
  private config: Obj = {};
  private launchEnv: Record<string, string | null | undefined> = {};
  private launchObj: Obj = {};
  private started = false;
  private resumeAt: string | null = null;
  private turn = 0;
  private inTurn = false;
  private interrupting = false;
  private closed = false;
  private gone = false;
  private ref: string | null = null;
  private model = "";
  private window = 0;
  private context = 0;
  private wroteText = false;
  private errorKind: string | null = null;
  private resetsAt = 0;
  private limits: Obj = {};
  private base: Totals = zeroTotals();
  private written: Totals = zeroTotals();
  private readonly counted = new Set<string>();
  private readonly tools = new Map<string, { name: string; title: string; input: unknown }>();
  private readonly tasks = new Set<string>();
  private taskEnded = false;
  private waiting = false;
  private followUpTimer: ReturnType<typeof setTimeout> | null = null;
  private askCount = 0;
  private readonly asks: PendingAsk[] = [];
  private raised: PendingAsk | null = null;
  private compacting: CompactState | null = null;

  private readonly out: AdapterOut;
  private readonly deps: ClaudeSdkDeps;
  private readonly timing: AdapterTiming;

  constructor(
    out: AdapterOut,
    deps: ClaudeSdkDeps = { query: sdkQuery, getSessionMessages: sdkGetSessionMessages },
    timing: AdapterTiming = DefaultTiming,
  ) {
    this.out = out;
    this.deps = deps;
    this.timing = timing;
  }

  async open(req: Obj): Promise<Obj> {
    this.cwd = str(req.cwd) || process.cwd();
    this.config = obj(req.config);
    this.launchObj = obj(req.launch);
    this.launchEnv = obj(req.env) as Record<string, string | null | undefined>;
    const st = obj(req.adapter_state);
    this.started = st.started === true;
    if (st.totals) this.base = totalsOf(st.totals);
    if (num(st.window) > 0) this.window = num(st.window);
    if (st.rate_limits && typeof st.rate_limits === "object") {
      this.limits = { ...obj(st.rate_limits) };
    }
    this.turn = num(req.turn);

    const id = str(req.thread_id) || randomUUID();
    this.threadId = id;
    this.startQuery(id);

    return {
      thread_id: this.threadId,
      mid_turn: "reported",
      supports_compact: true,
      supports_rewind: true,
      supports_context_usage: true,
      ...(this.ref ? { turn_ref: this.ref } : {}),
    };
  }

  private startQuery(id: string): void {
    this.input = new MessageQueue();
    this.gone = false;
    const claudeCfg = obj(this.config.claude);
    const {
      autocompact,
      systemPrompt,
      settingSources,
      settings: _ignoredSettings,
      ...own
    } = claudeCfg;

    const env = stripBunBeBun(mergeEnv(process.env, this.launchEnv));
    const sources = Array.isArray(settingSources) ? (settingSources as string[]) : ["user", "project", "local"];
    const settings = !sources.includes("user")
      ? withConnection(claudeCfg, this.launchEnv, env)
      : claudeCfg.settings;

    const claudeArgv = Array.isArray(this.config.claude_argv) && this.config.claude_argv.length > 0
      ? (this.config.claude_argv as string[])
      : ["claude"];
    const pathToExecutable = claudeArgv[claudeArgv.length - 1];

    const extraArgs: Record<string, string | null> = {};
    if (num(autocompact) > 0) {
      extraArgs.autocompact = String(Math.max(num(autocompact), MinAutocompact));
    }

    const opts: Options = {
      ...(own as Partial<Options>),
      cwd: this.cwd,
      env,
      model: str(this.launchObj.model) || undefined,
      effort: (str(this.launchObj.effort) || undefined) as Options["effort"],
      systemPrompt: (systemPrompt ?? { type: "preset", preset: "claude_code" }) as Options["systemPrompt"],
      settingSources: sources as Options["settingSources"],
      ...(settings !== undefined ? { settings: settings as Options["settings"] } : {}),
      ...(Object.keys(extraArgs).length > 0 ? { extraArgs } : {}),
      ...(own.permissionMode === "bypassPermissions" ? { allowDangerouslySkipPermissions: true } : {}),
      pathToClaudeCodeExecutable: pathToExecutable,
      executable: "node",
      spawnClaudeCodeProcess: (spawnOpts: SpawnOptions) =>
        this.deps.spawnProcess
          ? this.deps.spawnProcess(claudeArgv, spawnOpts)
          : spawnClaudeProcess(claudeArgv, spawnOpts),
      hooks: {
        PostToolBatch: [
          {
            hooks: [
              async (input: HookInput) => {
                await this.onStep(input as unknown as Obj);
                return {};
              },
            ],
          },
        ],
      },
      canUseTool: ((name, input, details) => this.onTool(name, input, details)) as CanUseTool,
      ...(this.started
        ? { resume: id, ...(this.resumeAt ? { resumeSessionAt: this.resumeAt } : {}) }
        : { sessionId: id }),
    };

    const q = this.deps.query({ prompt: this.input, options: opts });
    this.cli = q;
    void this.pump(q);
  }

  private async pump(q: Query): Promise<void> {
    try {
      for await (const message of q) {
        this.onMessage(message as unknown as Obj);
      }
      this.gone = true;
      if (this.compacting) {
        const c = this.compacting;
        this.compacting = null;
        if (c.timer) clearTimeout(c.timer);
        if (c.done) c.resolve(c.done);
        else c.reject(new Error(c.error || "Claude Code exited during compaction"));
      }
      if (this.inTurn) {
        this.finish("error", "Claude Code exited during the turn");
      }
    } catch (e) {
      this.gone = true;
      const err = e instanceof Error ? e.message : String(e);
      if (this.compacting) {
        const c = this.compacting;
        this.compacting = null;
        if (c.timer) clearTimeout(c.timer);
        c.reject(new Error(err));
      }
      if (this.inTurn) {
        this.finish("error", err);
      }
    }
  }

  async send(req: Obj): Promise<string> {
    const text = str(req.text);
    if (this.closed || this.gone) {
      throw new Error("Claude Code is not running");
    }
    if (this.waiting) {
      this.resumed();
    }
    let uuid: string | undefined;
    if (!this.inTurn) {
      uuid = randomUUID();
      this.ref = uuid;
      this.inTurn = true;
      this.turn += 1;
      this.wroteText = false;
      this.errorKind = null;
      this.taskEnded = false;
      this.out.send({ type: "turn_started", turn_ref: uuid });
    }
    this.input.push(text, this.threadId, uuid);
    return "sent";
  }

  async interrupt(): Promise<void> {
    if (this.compacting) {
      this.compacting.stopped = true;
      await this.cli?.interrupt().catch(() => {});
      return;
    }
    if (this.waiting) {
      const activeTasks = [...this.tasks];
      this.finish("interrupted");
      await Promise.all(activeTasks.map((id) => this.cli?.stopTask(id).catch(() => {})));
      return;
    }
    if (!this.inTurn) return;
    this.interrupting = true;
    this.cancelAsks();
    await this.cli?.interrupt().catch(() => {});
  }

  async reply(req: Obj): Promise<void> {
    const askId = str(req.ask_id);
    const reply = (req.reply ?? "") as string | string[];
    const text = typeof req.text === "string" ? req.text : undefined;
    if (this.raised && str(this.raised.ask.id) === askId) {
      const cur = this.raised;
      this.raised = null;
      cur.cleanup();
      cur.settle(cur.onReply(reply, text));
      if (text === Withdrawn) {
        const queuedQuestions = this.asks.filter((a) => a.ask.kind === "question");
        for (const q of queuedQuestions) {
          const idx = this.asks.indexOf(q);
          if (idx >= 0) this.asks.splice(idx, 1);
          q.cleanup();
          q.settle(q.onReply([], Withdrawn));
        }
      }
      this.raiseNext();
    }
  }

  async compact(): Promise<Obj> {
    if (this.closed || this.gone) {
      throw new Error("Claude Code is not running");
    }
    return await new Promise<Obj>((resolve, reject) => {
      this.compacting = {
        resolve,
        reject,
        done: null,
        error: "",
        stopped: false,
        timer: null,
      };
      this.input.push("/compact", this.threadId);
    }).finally(() => {
      if (this.compacting?.timer) {
        clearTimeout(this.compacting.timer);
      }
      this.compacting = null;
    });
  }

  async rewind(req: Obj): Promise<Obj> {
    const tid = str(req.thread_id) || this.threadId;
    const ref = str(req.ref);
    if (!this.started) {
      return await this.openNew();
    }

    const env = stripBunBeBun(mergeEnv(process.env, this.launchEnv));
    const prevConfigDir = process.env.CLAUDE_CONFIG_DIR;
    let ids: string[];
    try {
      if (env.CLAUDE_CONFIG_DIR !== undefined) {
        process.env.CLAUDE_CONFIG_DIR = env.CLAUDE_CONFIG_DIR;
      } else {
        delete process.env.CLAUDE_CONFIG_DIR;
      }
      const messages = await this.deps.getSessionMessages(tid, { dir: this.cwd });
      ids = messages.map((m) => str((m as unknown as Obj).uuid)).filter(Boolean);
    } catch (e) {
      const err = e instanceof Error ? e.message : String(e);
      return { thread_id: tid, rewound: false, error: err };
    } finally {
      if (prevConfigDir !== undefined) process.env.CLAUDE_CONFIG_DIR = prevConfigDir;
      else delete process.env.CLAUDE_CONFIG_DIR;
    }

    if (!ids.length) {
      return {
        thread_id: tid,
        rewound: false,
        error: `the conversation ${tid} is not found on the disk`,
      };
    }

    const at = ids.indexOf(ref);
    if (at === 0) {
      return await this.openNew();
    }

    this.resumeAt = at > 0 ? ids[at - 1] : null;
    await this.restartQuery(tid);
    return { thread_id: tid, rewound: true };
  }

  private async openNew(): Promise<Obj> {
    this.started = false;
    this.resumeAt = null;
    this.base = zeroTotals();
    const newId = randomUUID();
    this.threadId = newId;
    await this.restartQuery(newId);
    return {
      thread_id: newId,
      rewound: true,
      state: { started: this.started, totals: this.base },
    };
  }

  private async restartQuery(id: string): Promise<void> {
    this.input.end();
    try {
      this.cli?.close();
    } catch {
      // ignore
    }
    this.cli = null;
    this.startQuery(id);
  }

  async contextUsage(): Promise<Obj | null> {
    if (!this.cli || this.closed || this.gone) return null;
    const raw = await this.cli.getContextUsage();
    return contextOf(raw);
  }

  async close(): Promise<void> {
    if (this.closed) return;
    this.closed = true;
    this.clearFollowUp();
    this.cancelAsks();
    this.input.end();
    try {
      this.cli?.close();
    } catch {
      // ignore
    }
    this.cli = null;
  }

  private async onStep(input: Obj): Promise<void> {
    if (input.agent_id) return;
    if (await this.out.free()) {
      await new Promise((r) => setTimeout(r, this.timing.taken));
    }
  }

  private onTool(
    name: string,
    input: Record<string, unknown>,
    details: { signal: AbortSignal; suggestions?: unknown[]; suppressAlwaysAllowRule?: boolean; title?: string },
  ): Promise<PermissionResult> {
    if (this.closed || this.interrupting || details.signal.aborted) {
      return Promise.resolve({ behavior: "deny", message: "The user stopped the turn." });
    }
    this.begin();

    if (name === "AskUserQuestion") {
      const rawQuestions = Array.isArray(input.questions) ? input.questions : [];
      const questions = rawQuestions.map((rq) => {
        const q = obj(rq);
        const rawOpts = Array.isArray(q.options) ? q.options : [];
        const labels = rawOpts.map((o) => str(obj(o).label)).filter(Boolean);
        const explained = rawOpts
          .map((o) => obj(o))
          .filter((o) => str(o.label) && str(o.description))
          .map((o) => ({ label: str(o.label), description: str(o.description) }));
        return {
          key: str(q.question),
          header: str(q.header),
          text: str(q.question),
          options: labels,
          ...(explained.length ? { explained } : {}),
          multiple: q.multiSelect === true,
          custom: true,
        };
      });
      const ask: Obj = {
        kind: "question",
        text: questions.map((q) => q.text).join("\n"),
        options: questions.length === 1 ? questions[0].options : [],
        questions,
      };
      return this.enqueueAsk(ask, details.signal, (reply, text) => {
        if (text === Withdrawn) {
          return { behavior: "deny", message: Withdrawn };
        }
        const given = !text && reply === "reject" ? [] : this.perQuestion(questions, reply, text);
        if (!given.some((one) => one.length > 0)) {
          return { behavior: "deny", message: "The user declined to answer." };
        }
        const answers: Record<string, string> = {};
        for (let i = 0; i < questions.length; i++) {
          if (given[i]) {
            answers[questions[i].key] = given[i].join(", ") || Skipped;
          }
        }
        return { behavior: "allow", updatedInput: { ...input, answers } };
      });
    }

    let text = details.title || `${name}: ${toolTitle(name, input)}`;
    if (name === "ExitPlanMode") {
      const plan = str(input.plan).trim();
      if (plan) {
        this.out.send({ type: "part", event: { kind: "plan", id: "plan", entries: [], text: plan } });
        text = plan;
      }
    }

    const lasting = details.suppressAlwaysAllowRule ? [] : (details.suggestions ?? []);
    const options = lasting.length ? ["once", "always", "reject"] : ["once", "reject"];
    return this.enqueueAsk({ kind: "permission", text, options }, details.signal, (reply, customText) => {
      const choice = Array.isArray(reply) ? str(reply[0]) : str(reply);
      if (choice !== "once" && choice !== "always") {
        return { behavior: "deny", message: customText || "The user declined this call." };
      }
      return {
        behavior: "allow",
        updatedInput: input,
        ...(choice === "always" && lasting.length ? { updatedPermissions: lasting as never } : {}),
      };
    });
  }

  private perQuestion(questions: { options: string[] }[], reply: string | string[], text?: string): string[][] {
    if (text && questions.length === 1) {
      return [[text]];
    }
    if (Array.isArray(reply)) {
      if (questions.length === 1) {
        return [reply.map(String).filter(Boolean)];
      }
      return questions.map((_, i) => {
        const v = reply[i];
        return v ? [String(v)] : [];
      });
    }
    return reply ? [[String(reply)]] : [];
  }

  private enqueueAsk(
    askBody: Obj,
    signal: AbortSignal,
    onReply: (reply: string | string[], text?: string) => PermissionResult,
  ): Promise<PermissionResult> {
    return new Promise<PermissionResult>((resolve) => {
      const id = `ask-${this.turn}-${++this.askCount}`;
      const ask = { ...askBody, id };
      const onAbort = () => this.withdrawAsk(entry);
      const entry: PendingAsk = {
        ask,
        settle: resolve,
        onReply,
        cleanup: () => signal.removeEventListener("abort", onAbort),
      };
      signal.addEventListener("abort", onAbort, { once: true });
      this.asks.push(entry);
      this.raiseNext();
    });
  }

  private raiseNext(): void {
    if (this.raised || this.asks.length === 0) return;
    this.raised = this.asks.shift()!;
    this.out.send({ type: "asked", ask: this.raised.ask });
  }

  private withdrawAsk(entry: PendingAsk): void {
    entry.cleanup();
    const denied: PermissionResult = { behavior: "deny", message: "The user stopped the turn." };
    const idx = this.asks.indexOf(entry);
    if (idx >= 0) {
      this.asks.splice(idx, 1);
      entry.settle(denied);
      return;
    }
    if (this.raised === entry) {
      this.raised = null;
      entry.settle(denied);
      this.out.send({ type: "answered", ask_id: str(entry.ask.id), reply: "cancel" });
      this.raiseNext();
    }
  }

  private cancelAsks(): void {
    const denied: PermissionResult = { behavior: "deny", message: "The user stopped the turn." };
    if (this.raised) {
      const cur = this.raised;
      this.raised = null;
      cur.cleanup();
      cur.settle(denied);
      this.out.send({ type: "answered", ask_id: str(cur.ask.id), reply: "cancel" });
    }
    while (this.asks.length > 0) {
      const next = this.asks.shift()!;
      next.cleanup();
      next.settle(denied);
    }
  }

  private onMessage(message: Obj): void {
    const type = str(message.type);
    if (type === "rate_limit_event") {
      this.onLimits(obj(message.rate_limit_info));
      return;
    }
    if (type === "system" && str(message.subtype) === "init") {
      this.onInit(message);
      return;
    }
    if (this.compacting) {
      this.onCompacting(message);
      return;
    }
    switch (type) {
      case "system":
        this.onSystem(message);
        break;
      case "assistant":
        this.onAssistant(message);
        break;
      case "user":
        this.onUser(message);
        break;
      case "result":
        this.onResult(message);
        break;
    }
  }

  private onInit(message: Obj): void {
    this.model = str(message.model) || this.model;
    if (!this.started) {
      this.started = true;
      this.out.send({ type: "state", patch: { started: true } });
    }
    if (this.waiting) {
      this.resumed();
    }
    const wantAgent = str(obj(this.config.claude).agent);
    if (wantAgent && Array.isArray(message.agents) && !message.agents.includes(wantAgent)) {
      this.begin();
      this.finish("error", `agent "${wantAgent}" is not available in Claude Code`);
    }
  }

  private onSystem(message: Obj): void {
    const subtype = str(message.subtype);
    if (subtype === "background_tasks_changed") {
      const ids = (Array.isArray(message.tasks) ? message.tasks : [])
        .map((t) => str(obj(t).task_id))
        .filter(Boolean);
      this.onTasks(ids);
    } else if (subtype === "compact_boundary") {
      const post = num(obj(message.compact_metadata).post_tokens);
      if (post > 0) this.context = post;
      this.out.send({
        type: "part",
        event: {
          kind: "system",
          id: str(message.uuid) || `compact-${Date.now()}`,
          code: "context_compaction",
          text: "Claude Code compacted the context",
        },
      });
    } else if (subtype === "api_retry") {
      const err = str(message.error) || "api retry";
      const status = message.error_status ?? "-";
      const attempt = num(message.attempt);
      const max = num(message.max_retries);
      this.out.send({
        type: "reconnecting",
        error: `${err} (HTTP ${status}), attempt ${attempt} of ${max}`,
      });
    }
  }

  private onCompacting(message: Obj): void {
    const state = this.compacting!;
    const type = str(message.type);
    if (type === "system") {
      const subtype = str(message.subtype);
      if (subtype === "status" && str(message.compact_result) === "failed") {
        state.error = str(message.compact_error) || "the compaction failed";
      } else if (subtype === "compact_boundary") {
        const post = num(obj(message.compact_metadata).post_tokens);
        state.done = post > 0 ? { after: post } : {};
        if (post > 0) this.context = post;
        if (state.timer) clearTimeout(state.timer);
        state.timer = setTimeout(() => state.resolve(state.done ?? {}), this.timing.followUp);
      } else if (subtype === "background_tasks_changed") {
        const ids = (Array.isArray(message.tasks) ? message.tasks : [])
          .map((t) => str(obj(t).task_id))
          .filter(Boolean);
        this.onTasks(ids);
      }
      return;
    }
    if (type === "result") {
      if (state.timer) clearTimeout(state.timer);
      if (state.done) {
        state.resolve(state.done);
      } else if (state.stopped) {
        state.reject(new Error(CompactionStopped));
      } else {
        const errText =
          state.error ||
          this.failureOf(message) ||
          (str(message.subtype) === "success" ? str(message.result).trim() : "") ||
          "Claude Code did not compact the context";
        state.reject(new Error(errText));
      }
    }
  }

  private onAssistant(message: Obj): void {
    if (message.parent_tool_use_id) return;
    const inner = obj(message.message);
    if (message.error && str(inner.model) === "<synthetic>") {
      this.errorKind = str(message.error);
      return;
    }
    if (this.waiting) {
      this.resumed();
    }
    this.begin();
    this.taskEnded = false;

    const uuid = str(message.uuid) || `msg-${Date.now()}`;
    const content = Array.isArray(inner.content) ? inner.content : [];
    for (let i = 0; i < content.length; i++) {
      const block = obj(content[i]);
      const id = `${uuid}:${i}`;
      const bType = str(block.type);
      if (bType === "text") {
        const text = str(block.text).trim();
        if (text) {
          this.wroteText = true;
          this.out.send({ type: "part", event: { kind: "text", id, text } });
        }
      } else if (bType === "thinking") {
        const text = str(block.thinking).trim();
        if (text) {
          this.out.send({ type: "part", event: { kind: "reasoning", id, text } });
        }
      } else if (bType === "tool_use") {
        const tid = str(block.id);
        const name = str(block.name) || "tool";
        const input = block.input ?? {};
        const title = toolTitle(name, input);
        if (tid) {
          this.tools.set(tid, { name, title, input });
        }
        this.out.send({
          type: "part",
          event: { kind: "tool", id: tid || id, name, title, input, status: "running", output: "" },
        });
      }
    }

    const msgId = str(inner.id);
    if (msgId && inner.usage) {
      this.onUsage(msgId, obj(inner.usage));
    }
  }

  private onUser(message: Obj): void {
    if (message.parent_tool_use_id) return;
    const inner = obj(message.message);
    const content = Array.isArray(inner.content) ? inner.content : [];
    const diff = diffOf(obj(message.tool_use_result));
    for (const raw of content) {
      const block = obj(raw);
      if (str(block.type) !== "tool_result") continue;
      const tid = str(block.tool_use_id);
      const tool = this.tools.get(tid);
      if (!tool) continue;
      this.tools.delete(tid);
      const failed = block.is_error === true;
      let output = "";
      if (typeof block.content === "string") {
        output = block.content;
      } else if (Array.isArray(block.content)) {
        output = block.content.map((c) => str(obj(c).text)).filter(Boolean).join("\n");
      }
      this.out.send({
        type: "part",
        event: {
          kind: "tool",
          id: tid,
          ...tool,
          status: failed ? "error" : "done",
          output,
          ...(!failed && diff ? { diff: [diff] } : {}),
        },
      });
    }
  }

  private onUsage(msgId: string, usage: Obj): void {
    if (this.counted.has(msgId)) return;
    this.counted.add(msgId);
    const cacheRead = num(usage.cache_read_input_tokens);
    const cacheWrite = num(usage.cache_creation_input_tokens);
    const input = num(usage.input_tokens) + cacheRead;
    const output = num(usage.output_tokens);
    const context = input + cacheWrite;
    this.context = context;
    this.written.input += input;
    this.written.output += output;
    this.written.cache_read += cacheRead;
    this.written.cache_write += cacheWrite;
    this.out.send({
      type: "part",
      event: {
        kind: "usage",
        id: msgId,
        input,
        output,
        reasoning: 0,
        cache_read: cacheRead,
        cache_write: cacheWrite,
        cost: 0,
        context,
        ...(this.window > 0 ? { window: this.window } : {}),
      },
    });
  }

  private onTotals(result: Obj): void {
    const modelUsage = obj(result.modelUsage);
    const now: Totals = zeroTotals();
    now.cost = num(result.total_cost_usd);
    for (const [m, raw] of Object.entries(modelUsage)) {
      const u = obj(raw);
      const cacheRead = num(u.cacheReadInputTokens);
      const cacheWrite = num(u.cacheCreationInputTokens);
      const thinking = num(u.thinkingTokens);
      now.input += num(u.inputTokens) + cacheRead;
      now.output += Math.max(0, num(u.outputTokens) - thinking);
      now.reasoning += thinking;
      now.cache_read += cacheRead;
      now.cache_write += cacheWrite;
      if ((!this.model || m === this.model) && num(u.contextWindow) > 0) {
        this.window = num(u.contextWindow);
      }
    }
    if (now.cost < this.base.cost || now.input < this.base.input) {
      this.base = zeroTotals();
    }
    const rest: Totals = {
      input: Math.max(0, now.input - this.base.input - this.written.input),
      output: Math.max(0, now.output - this.base.output - this.written.output),
      reasoning: Math.max(0, now.reasoning - this.base.reasoning - this.written.reasoning),
      cache_read: Math.max(0, now.cache_read - this.base.cache_read - this.written.cache_read),
      cache_write: Math.max(0, now.cache_write - this.base.cache_write - this.written.cache_write),
      cost: Math.max(0, now.cost - this.base.cost - this.written.cost),
    };
    this.base = now;
    this.written = zeroTotals();
    this.counted.clear();
    this.out.send({
      type: "state",
      patch: { totals: now, ...(this.window > 0 ? { window: this.window } : {}) },
    });
    if (
      this.inTurn &&
      (rest.input > 0 || rest.output > 0 || rest.reasoning > 0 || rest.cache_read > 0 || rest.cache_write > 0 || rest.cost > 0)
    ) {
      this.out.send({
        type: "part",
        event: {
          kind: "usage",
          id: str(result.uuid) || `result-${Date.now()}`,
          ...rest,
          context: this.context,
          ...(this.window > 0 ? { window: this.window } : {}),
        },
      });
    }
  }

  private onResult(message: Obj): void {
    this.onTotals(message);
    if (!this.inTurn) return;
    if (this.interrupting) {
      this.finish("interrupted");
      return;
    }
    const error = this.failureOf(message);
    if (num(message.queued_turn_count) > 0) {
      if (error) {
        this.out.send({
          type: "part",
          event: { kind: "system", id: str(message.uuid) || `err-${Date.now()}`, code: "turn_error", text: error },
        });
      }
      return;
    }
    if (error) {
      this.finish("error", error, this.usageLimit());
      return;
    }
    const resultText = str(message.result).trim();
    if (!this.wroteText && str(message.subtype) === "success" && resultText) {
      this.out.send({
        type: "part",
        event: { kind: "text", id: str(message.uuid) || `res-${Date.now()}`, text: resultText },
      });
    }
    if (this.tasks.size > 0 || this.taskEnded) {
      this.setWaiting(true);
      this.awaitFollowUp();
      void this.out.free();
      return;
    }
    this.finish("stop");
  }

  private onTasks(ids: string[]): void {
    const ended = [...this.tasks].some((id) => !ids.includes(id));
    this.tasks.clear();
    for (const id of ids) this.tasks.add(id);
    if (ended) this.taskEnded = true;
    if (this.waiting) {
      this.awaitFollowUp();
    }
  }

  private onLimits(info: Obj): void {
    if (typeof info.status === "string") {
      this.resetsAt = info.status === "rejected" ? num(info.resetsAt) : 0;
    }
    const unified = obj(info.unifiedWindows);
    const windows: Obj = {};
    for (const [name, raw] of Object.entries(unified)) {
      const w = obj(raw);
      if (typeof w.utilization === "number") {
        windows[name] = {
          used_percentage: Math.round(w.utilization * 1000) / 10,
          resets_at: num(w.resetsAt),
        };
      }
    }
    if (Object.keys(windows).length > 0) {
      this.limits = { ...this.limits, ...windows };
      this.out.send({
        type: "state",
        patch: { rate_limits: this.limits, rate_limits_at: new Date().toISOString() },
      });
    }
  }

  private usageLimit(): Obj | null | undefined {
    if (!this.errorKind || this.errorKind === "unknown") return undefined;
    if (this.errorKind !== "rate_limit") return null;
    const usedUp = Object.values(this.limits)
      .map((w) => obj(w))
      .filter((w) => num(w.used_percentage) >= 100);
    const at = this.resetsAt || Math.max(0, ...usedUp.map((w) => num(w.resets_at)));
    return at > 0 ? { resets_at: at } : {};
  }

  private failureOf(message: Obj): string | null {
    if (message.is_error === true || (str(message.subtype) && str(message.subtype) !== "success")) {
      const errors = Array.isArray(message.errors) ? message.errors.map(String).filter(Boolean) : [];
      return errors.join("; ") || str(message.result).trim() || str(message.subtype) || "Claude Code turn failed";
    }
    return null;
  }

  private begin(): void {
    if (!this.inTurn) {
      this.inTurn = true;
      this.turn += 1;
      this.ref = null;
      this.wroteText = false;
      this.errorKind = null;
      this.out.send({ type: "turn_started" });
    }
  }

  private setWaiting(value: boolean): void {
    if (this.waiting === value) return;
    this.waiting = value;
    this.out.send({ type: "waiting", value });
  }

  private resumed(): void {
    this.setWaiting(false);
    this.clearFollowUp();
  }

  private awaitFollowUp(): void {
    this.clearFollowUp();
    if (this.tasks.size === 0) {
      this.followUpTimer = setTimeout(() => this.finish("stop"), this.timing.followUp);
    }
  }

  private clearFollowUp(): void {
    if (this.followUpTimer) {
      clearTimeout(this.followUpTimer);
      this.followUpTimer = null;
    }
  }

  private finish(reason: "stop" | "interrupted" | "error", error?: string, limit?: Obj | null): void {
    this.clearFollowUp();
    this.setWaiting(false);
    this.inTurn = false;
    this.interrupting = false;
    this.taskEnded = false;
    for (const [tid, tool] of this.tools) {
      this.out.send({
        type: "part",
        event: {
          kind: "tool",
          id: tid,
          ...tool,
          status: reason === "stop" ? "done" : "error",
          output: "",
        },
      });
    }
    this.tools.clear();
    this.cancelAsks();
    const msg: Obj = { type: "turn_ended", reason };
    if (error !== undefined) msg.error = error;
    if (limit !== undefined) msg.limit = limit;
    if (this.ref) msg.turn_ref = this.ref;
    this.out.send(msg);
  }
}

function runStdio(): void {
  const pendingQueries = new Map<string, (ok: boolean) => void>();
  let reqSeq = 0;

  const writeLine = (msg: Obj) => {
    process.stdout.write(`${JSON.stringify(msg)}\n`);
  };

  const out: AdapterOut = {
    send: writeLine,
    free: () =>
      new Promise<boolean>((resolve) => {
        const req = `r${++reqSeq}`;
        const timer = setTimeout(() => {
          pendingQueries.delete(req);
          resolve(false);
        }, 30_000);
        pendingQueries.set(req, (ok) => {
          clearTimeout(timer);
          resolve(ok);
        });
        writeLine({ type: "free", req });
      }),
  };

  const adapter = new ClaudeAdapter(out);
  const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });

  rl.on("line", (line) => {
    if (!line.trim()) return;
    let msg: Obj;
    try {
      msg = JSON.parse(line) as Obj;
    } catch {
      return;
    }
    const type = str(msg.type);
    if (type === "res") {
      const req = str(msg.req);
      const cb = pendingQueries.get(req);
      if (cb) {
        pendingQueries.delete(req);
        cb(msg.ok === true);
      }
      return;
    }

    const id = str(msg.id);
    const respond = (payload: Obj) => writeLine(id ? { ...payload, id } : payload);
    const fail = (err: unknown) =>
      respond({ type: "error", error: err instanceof Error ? err.message : String(err) });

    switch (type) {
      case "open":
        adapter.open(msg).then((res) => respond({ type: "opened", ...res }), fail);
        break;
      case "send":
        adapter.send(msg).then((result) => respond({ type: "sent", result }), fail);
        break;
      case "interrupt":
        adapter.interrupt().then(() => respond({ type: "ok" }), fail);
        break;
      case "reply":
        adapter.reply(msg).then(() => respond({ type: "ok" }), fail);
        break;
      case "compact":
        adapter.compact().then((res) => respond({ type: "compacted", ...res }), fail);
        break;
      case "rewind":
        adapter.rewind(msg).then((res) => respond({ type: "rewound", ...res }), fail);
        break;
      case "context_usage":
        adapter.contextUsage().then((context) => respond({ type: "context", context }), fail);
        break;
      case "close":
        adapter
          .close()
          .then(() => {
            respond({ type: "exited" });
            rl.close();
          }, fail);
        break;
      default:
        fail(`unknown command: ${type}`);
        break;
    }
  });

  rl.on("close", () => {
    void adapter.close().finally(() => process.exit(0));
  });
}

const isMain = process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1];
if (isMain) {
  runStdio();
}
