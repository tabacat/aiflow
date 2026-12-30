import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
  type AdapterOut,
  ClaudeAdapter,
  contextOf,
  MIN_CLAUDE_VERSION,
  stripBunBeBun,
  Withdrawn,
  withConnection,
} from "../src/claude-adapter.ts";

const __dirname = dirname(fileURLToPath(import.meta.url));

function makeMockSdk() {
  const pushed: unknown[] = [];
  let onMessage!: (msg: unknown) => void;
  let closeStream!: () => void;
  let capturedOptions: Record<string, unknown> = {};
  let contextResult: unknown = null;
  let sessionMessages: unknown[] = [];
  const stoppedTasks: string[] = [];

  const query = ({ prompt, options }: { prompt: AsyncIterable<unknown>; options: Record<string, unknown> }) => {
    capturedOptions = options;
    void (async () => {
      for await (const item of prompt) {
        pushed.push(item);
      }
    })();

    const buffer: unknown[] = [];
    let waiter: ((r: IteratorResult<unknown>) => void) | null = null;
    let done = false;

    onMessage = (msg: unknown) => {
      if (waiter) {
        const w = waiter;
        waiter = null;
        w({ value: msg, done: false });
      } else {
        buffer.push(msg);
      }
    };
    closeStream = () => {
      done = true;
      if (waiter) {
        const w = waiter;
        waiter = null;
        w({ value: undefined, done: true });
      }
    };

    const q = {
      [Symbol.asyncIterator]() {
        return {
          next() {
            if (buffer.length > 0) return Promise.resolve({ value: buffer.shift(), done: false });
            if (done) return Promise.resolve({ value: undefined, done: true });
            return new Promise((r) => {
              waiter = r;
            });
          },
        };
      },
      interrupt: async () => {},
      stopTask: async (id: string) => {
        stoppedTasks.push(id);
      },
      getContextUsage: async () => contextResult,
      close: () => closeStream(),
    };
    return q as never;
  };

  const getSessionMessages = async () => sessionMessages as never;

  return {
    deps: { query: query as never, getSessionMessages: getSessionMessages as never },
    emit: (msg: unknown) => onMessage(msg),
    endStream: () => closeStream(),
    getOptions: () => capturedOptions,
    setContext: (c: unknown) => {
      contextResult = c;
    },
    setMessages: (m: unknown[]) => {
      sessionMessages = m;
    },
    pushed,
    stoppedTasks,
  };
}

function makeOut(freeResult = false) {
  const sent: Record<string, unknown>[] = [];
  let freeCalls = 0;
  const out: AdapterOut = {
    send: (m) => sent.push(m),
    free: async () => {
      freeCalls += 1;
      return freeResult;
    },
  };
  return { out, sent, getFreeCalls: () => freeCalls };
}

test("stripBunBeBun removes BUN_BE_BUN case-insensitively", () => {
  const cleaned = stripBunBeBun({ PATH: "/bin", BUN_BE_BUN: "1", bun_be_bun: "1", KEEP: "yes" });
  assert.equal(cleaned.PATH, "/bin");
  assert.equal(cleaned.KEEP, "yes");
  assert.equal("BUN_BE_BUN" in cleaned, false);
  assert.equal("bun_be_bun" in cleaned, false);
});

test("withConnection merges user settings connection keys without overriding launch env", () => {
  const merged = withConnection(
    { settings: { permissions: { deny: ["Edit"] }, env: { OWN: "1" } } },
    { LAUNCH_ONLY: "x" },
    { CLAUDE_CONFIG_DIR: "/cfg" },
    () =>
      JSON.stringify({
        apiKeyHelper: "/bin/key",
        model: "sonnet",
        ignoredField: "nope",
        env: { LAUNCH_ONLY: "from-user", USER_VAR: "2", OWN: "old" },
      }),
  ) as Record<string, unknown>;
  assert.equal(merged.apiKeyHelper, "/bin/key");
  assert.equal(merged.model, "sonnet");
  assert.equal("ignoredField" in merged, false);
  assert.deepEqual(merged.env, { USER_VAR: "2", OWN: "1" });
});

test("PostToolBatch hook calls free() for main session and skips subagents", async () => {
  const mock = makeMockSdk();
  const { out, getFreeCalls } = makeOut(true);
  const adapter = new ClaudeAdapter(out, mock.deps, { taken: 1, followUp: 50 });
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });

  const hooks = mock.getOptions().hooks as { PostToolBatch: [{ hooks: [(input: unknown) => Promise<unknown>] }] };
  await hooks.PostToolBatch[0].hooks[0]({ agent_id: "sub-1" });
  assert.equal(getFreeCalls(), 0);

  await hooks.PostToolBatch[0].hooks[0]({});
  assert.equal(getFreeCalls(), 1);
  await adapter.close();
});

test("canUseTool handles permissions, AskUserQuestion, Withdrawn, and ExitPlanMode", async () => {
  const mock = makeMockSdk();
  const { out, sent } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps, { taken: 1, followUp: 50 });
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });
  const canUseTool = mock.getOptions().canUseTool as (
    name: string,
    input: Record<string, unknown>,
    details: { signal: AbortSignal; suggestions?: unknown[] },
  ) => Promise<Record<string, unknown>>;

  // ExitPlanMode emits plan part and asks permission
  const ac = new AbortController();
  const planPromise = canUseTool("ExitPlanMode", { plan: "Step 1: ship it" }, { signal: ac.signal, suggestions: [{ type: "addRules" }] });
  const planPart = sent.find((m) => m.type === "part" && (m.event as Record<string, unknown>).kind === "plan");
  assert.ok(planPart);
  const askMsg = sent.findLast((m) => m.type === "asked")!;
  await adapter.reply({ ask_id: (askMsg.ask as Record<string, unknown>).id, reply: "always" });
  const planRes = await planPromise;
  assert.equal(planRes.behavior, "allow");
  assert.ok(Array.isArray(planRes.updatedPermissions));

  // AskUserQuestion with Withdrawn
  const qPromise = canUseTool(
    "AskUserQuestion",
    { questions: [{ question: "Which?", header: "Q", options: [{ label: "A", description: "opt A" }] }] },
    { signal: ac.signal },
  );
  const qAsk = sent.findLast((m) => m.type === "asked")!;
  await adapter.reply({ ask_id: (qAsk.ask as Record<string, unknown>).id, reply: [], text: Withdrawn });
  const qRes = await qPromise;
  assert.equal(qRes.behavior, "deny");
  assert.equal(qRes.message, Withdrawn);

  await adapter.close();
});

test("background tasks emit waiting=true/false and hold turn_ended until followUp", async () => {
  const mock = makeMockSdk();
  const { out, sent } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps, { taken: 1, followUp: 25 });
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });
  await adapter.send({ text: "start bg" });

  mock.emit({ type: "system", subtype: "background_tasks_changed", tasks: [{ task_id: "bg-1" }] });
  mock.emit({ type: "result", subtype: "success", uuid: "r1", result: "started" });
  await new Promise((r) => setTimeout(r, 10));

  assert.ok(sent.some((m) => m.type === "waiting" && m.value === true));
  assert.equal(sent.some((m) => m.type === "turn_ended"), false);

  mock.emit({ type: "system", subtype: "background_tasks_changed", tasks: [] });
  await new Promise((r) => setTimeout(r, 40));

  assert.ok(sent.some((m) => m.type === "waiting" && m.value === false));
  assert.ok(sent.some((m) => m.type === "turn_ended" && m.reason === "stop"));
  await adapter.close();
});

test("compact pushes /compact and resolves post_tokens from compact_boundary", async () => {
  const mock = makeMockSdk();
  const { out } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps, { taken: 1, followUp: 10 });
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });

  const p = adapter.compact();
  mock.emit({ type: "system", subtype: "compact_boundary", compact_metadata: { post_tokens: 14200 } });
  mock.emit({ type: "result", subtype: "success", uuid: "r-c", result: "" });
  const res = await p;
  assert.deepEqual(res, { after: 14200 });
  await adapter.close();
});

test("rewind uses getSessionMessages and resumes at previous uuid", async () => {
  const mock = makeMockSdk();
  mock.setMessages([{ uuid: "u1" }, { uuid: "u2" }, { uuid: "u3" }]);
  const { out } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps, { taken: 1, followUp: 10 });
  await adapter.open({
    thread_id: "thr-1",
    cwd: "/repo",
    adapter_state: { started: true },
    config: { claude_argv: ["claude"] },
  });

  const rew = await adapter.rewind({ thread_id: "thr-1", ref: "u3" });
  assert.deepEqual(rew, { thread_id: "thr-1", rewound: true });
  assert.equal(mock.getOptions().resumeSessionAt, "u2");
  await adapter.close();
});

test("contextUsage maps SDK getContextUsage into ContextEvent", async () => {
  const mock = makeMockSdk();
  mock.setContext({
    totalTokens: 50000,
    maxTokens: 200000,
    isAutoCompactEnabled: true,
    autoCompactThreshold: 180000,
    categories: [
      { id: "system_prompt", tokens: 3000 },
      { id: "compact_buffer", tokens: 10000 },
    ],
    mcpTools: [
      { serverName: "aiflow", tokens: 500, isLoaded: true },
      { serverName: "lazy", tokens: 0, isLoaded: false },
    ],
  });
  const { out } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps);
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });

  const ctx = await adapter.contextUsage();
  assert.equal(ctx?.used, 50000);
  assert.equal(ctx?.window, 200000);
  assert.equal(ctx?.threshold, 180000);
  assert.deepEqual(ctx?.categories, [
    { key: "system_prompt", tokens: 3000 },
    { key: "autocompact_buffer", tokens: 10000 },
  ]);
  assert.deepEqual((ctx?.groups as Record<string, unknown>).mcp_tools, [{ server: "aiflow", tools: 1, tokens: 500 }]);
  assert.deepEqual((ctx?.groups as Record<string, unknown>).mcp_deferred, [{ server: "lazy", tools: 1 }]);
  assert.equal(contextOf(null), null);
  await adapter.close();
});

test("rate_limit_event updates state and sets resets_at on rate_limit error, null on non-limit error", async () => {
  const mock = makeMockSdk();
  const { out, sent } = makeOut();
  const adapter = new ClaudeAdapter(out, mock.deps);
  await adapter.open({ cwd: "/repo", config: { claude_argv: ["claude"] } });
  await adapter.send({ text: "hi" });

  mock.emit({
    type: "rate_limit_event",
    rate_limit_info: {
      status: "rejected",
      resetsAt: 1700000000,
      unifiedWindows: { five_hour: { utilization: 1.0, resetsAt: 1700000000 } },
    },
  });
  mock.emit({ type: "assistant", error: "rate_limit", message: { model: "<synthetic>" } });
  mock.emit({ type: "result", is_error: true, errors: ["limit reached"] });
  await new Promise((r) => setTimeout(r, 10));

  const stateMsg = sent.find((m) => m.type === "state" && (m.patch as Record<string, unknown>).rate_limits);
  assert.ok(stateMsg);
  const endMsg = sent.findLast((m) => m.type === "turn_ended")!;
  assert.deepEqual(endMsg.limit, { resets_at: 1700000000 });

  // non-limit error emits explicit limit: null
  await adapter.send({ text: "hi2" });
  mock.emit({ type: "assistant", error: "authentication_failed", message: { model: "<synthetic>" } });
  mock.emit({ type: "result", is_error: true, errors: ["bad auth"] });
  await new Promise((r) => setTimeout(r, 10));
  const endMsg2 = sent.findLast((m) => m.type === "turn_ended")!;
  assert.equal("limit" in endMsg2, true);
  assert.equal(endMsg2.limit, null);

  await adapter.close();
});

test("SDK MinVersion stays in sync with CliClaudePlugin.MinVersion and package.json", () => {
  const pkg = JSON.parse(readFileSync(join(__dirname, "..", "package.json"), "utf8")) as {
    dependencies: Record<string, string>;
  };
  const sdkVer = pkg.dependencies["@anthropic-ai/claude-agent-sdk"];
  assert.ok(sdkVer);
  const pluginCs = readFileSync(join(__dirname, "..", "..", "CliClaudePlugin.cs"), "utf8");
  assert.ok(pluginCs.includes(`MinVersion = "${MIN_CLAUDE_VERSION}"`));
  assert.equal(sdkVer.split(".").at(-1), MIN_CLAUDE_VERSION.split(".").at(-1));
});
