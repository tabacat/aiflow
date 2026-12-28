import { afterEach, expect, test } from "bun:test";
import type { Launch, SessionRecord } from "../src/record";
import { type AcpRig, acpRig, Refusal, type Turn } from "./fake-acp";
import { until } from "./fake";

const rigs: AcpRig[] = [];

afterEach(async () => {
  for (const r of rigs.splice(0)) {
    await r.holder.end("test");
  }
});

function rig(launch: Partial<Launch> = {}, record: Partial<SessionRecord> = {}): AcpRig {
  const r = acpRig({ dialect: "antigravity", mode: "default", ...launch }, record);
  r.fake.capabilities = { loadSession: true, sessionCapabilities: { resume: {} } };
  r.fake.opened = {
    modes: { currentModeId: "default", availableModes: ["default", "accept-edits", "plan"].map((id) => ({ id, name: id })) },
  };
  rigs.push(r);
  return r;
}

async function play(turn: Turn, launch: Partial<Launch> = {}): Promise<AcpRig> {
  const r = rig(launch, { pending_prompt: "do it" });
  r.fake.turn = turn;
  await r.holder.start();
  return r;
}

const ended = (r: AcpRig, count = 1) => until(() => r.of("turn_end").length >= count);
const settled = (r: AcpRig, status: string) => until(() => r.record().status === status);

const all: [string, string][] = [
  ["yes", "allow_once"],
  ["ever", "allow_always"],
  ["no", "reject_once"],
];

/** Something that a turn of the fake waits for. */
function gate(): { wait: Promise<void>; open: () => void } {
  let open: () => void = () => {};
  const wait = new Promise<void>((resolve) => {
    open = resolve;
  });
  return { wait, open };
}

const select = (id: string, currentValue: string, options: unknown[]) => ({ id, name: id, category: id, type: "select", currentValue, options });
const values = (...names: string[]) => names.map((value) => ({ value, name: value }));

// --- asks ---

test("an ask keeps the session waiting past the idle time; the answer goes on with the same turn", async () => {
  let answer: unknown;
  const r = await play(
    async (agent) => {
      answer = (await agent.permission(all)).result;
      return "end_turn";
    },
    { idle_minutes: 0.001 },
  );
  await settled(r, "waiting");
  await new Promise((resolve) => setTimeout(resolve, 200));
  expect(r.exits).toEqual([]);
  const ask = r.of("ask")[0];
  expect(r.record().waiting_for).toMatchObject({ id: ask.id, kind: "permission" });
  await r.holder.answer(String(ask.id), "once");
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "selected", optionId: "yes" } });
  expect(r.of("turn_start").length).toBe(1);
});

test("a message to a waiting permission rejects it and joins the same turn", async () => {
  const told = gate();
  let answer: unknown;
  const r = await play(async (agent, prompt) => {
    if (prompt === "do it") {
      answer = (await agent.permission(all)).result;
      await told.wait;
    } else {
      told.open();
    }
    return "end_turn";
  });
  await settled(r, "waiting");
  await r.holder.send("use another folder", "panel");
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "selected", optionId: "no" } });
  expect(r.fake.prompts()).toEqual(["do it", "use another folder"]);
  expect(r.lines().map((l) => l.kind).filter((k) => k !== "tool")).toEqual(["turn_start", "user", "ask", "user", "answer", "turn_end"]);
});

test("the words of a rejection that ended the turn open the next one", async () => {
  const r = await play(async (agent, prompt) => {
    if (prompt === "do it") {
      await agent.permission(all);
    }
    return "end_turn";
  });
  await settled(r, "waiting");
  await r.holder.send("use another folder", "panel");
  await settled(r, "idle");
  await until(() => r.fake.prompts().length === 2);
  expect(r.of("user").map((l) => l.text)).toEqual(["do it", "use another folder"]);
});

test("a request that the agent withdraws closes its ask, and the next one is asked", async () => {
  const r = await play(async (agent) => {
    const second = agent.permission(all, { toolCallId: "t2", title: "second" });
    const first = agent.permission(all, { toolCallId: "t3", title: "third" });
    agent.withdraw();
    await Promise.all([second, first]);
    return "end_turn";
  });
  await settled(r, "waiting");
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(r.of("ask").map((l) => l.text)).toEqual(["second"]); // the third left the queue unseen
  r.fake.notify("$/cancel_request", { requestId: 100 });
  await ended(r);
  expect(r.of("answer")).toMatchObject([{ ask_id: r.of("ask")[0].id, reply: "cancel" }]);
  await settled(r, "idle");
  expect(r.record().waiting_for).toBeNull();
});

test("a turn that ends during an ask closes the ask", async () => {
  const r = await play((agent) => {
    void agent.permission(all);
    return new Promise((resolve) => setTimeout(() => resolve("end_turn"), 100));
  });
  await settled(r, "waiting");
  await settled(r, "idle");
  expect(r.of("answer")).toMatchObject([{ reply: "cancel" }]);
  expect(r.record().waiting_for).toBeNull();
});

test("an interrupt during an ask cancels it, and the next message is a new turn", async () => {
  let answer: unknown;
  const r = await play(async (agent, prompt) => {
    if (prompt !== "do it") {
      return "end_turn";
    }
    answer = (await agent.permission(all)).result;
    await agent.cancelled;
    return "cancelled";
  });
  await settled(r, "waiting");
  await r.holder.interrupt();
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "cancelled" } });
  expect(r.of("turn_end")[0].reason).toBe("interrupted");
  await r.holder.send("next", "panel");
  await ended(r, 2);
  expect(r.of("turn_end")[1].reason).toBe("stop");
});

test("a close during an ask cancels it and keeps the conversation for the next holder", async () => {
  let answer: unknown;
  const r = await play(async (agent) => {
    answer = (await agent.permission(all)).result;
    return "end_turn";
  });
  await settled(r, "waiting");
  await r.holder.end("closed");
  await until(() => answer !== undefined);
  expect(answer).toEqual({ outcome: { outcome: "cancelled" } });
  expect(r.of("answer")).toMatchObject([{ reply: "cancel" }]);
  expect(r.record()).toMatchObject({ status: "idle", waiting_for: null, thread_id: "acp_1" });
});

test("the exit of the agent during an ask fails the session and closes the ask", async () => {
  const r = await play(async (agent) => {
    await agent.permission(all);
    return "end_turn";
  });
  await settled(r, "waiting");
  r.serverExit(2, "panic: out of memory");
  await until(() => r.exits.length === 1);
  expect(r.of("answer")).toMatchObject([{ reply: "cancel" }]);
  expect(r.record()).toMatchObject({ status: "failed", waiting_for: null });
  expect(r.record().error).toContain("Antigravity CLI exited (code 2)");
  expect(r.record().error).toContain("panic: out of memory");
});

// --- steering ---

test("a message to a running turn joins it: one turn, which ends with the last response", async () => {
  const first = gate();
  const second = gate();
  const r = await play(async (agent, prompt) => {
    if (prompt === "do it") {
      agent.update({ sessionUpdate: "tool_call", toolCallId: "t1", title: "sleep", kind: "execute", status: "in_progress" });
      await first.wait;
    } else {
      await second.wait;
      agent.text("done both");
    }
    return "end_turn";
  });
  await until(() => r.of("tool").length === 1);
  await r.holder.send("and this", "queue");
  await until(() => r.fake.prompts().length === 2);
  expect(r.fake.prompts()).toEqual(["do it", "and this"]);
  first.open();
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(r.of("turn_end")).toEqual([]);
  second.open();
  await ended(r);
  expect(r.lines().map((l) => l.kind)).toEqual(["turn_start", "user", "tool", "user", "text", "tool", "turn_end"]);
  await settled(r, "idle");
});

test("a message that the running turn does not take is named in the log, and the turn goes on", async () => {
  const first = gate();
  const r = await play(async (_agent, prompt) => {
    if (prompt !== "do it") {
      throw new Refusal(-32603, "too many prompts");
    }
    await first.wait;
    return "end_turn";
  });
  await until(() => r.fake.prompts().length === 1);
  await r.holder.send("and this", "queue");
  await until(() => r.of("system").length === 1);
  expect(r.of("system")[0]).toMatchObject({ code: "message_not_delivered" });
  expect(String(r.of("system")[0].text)).toContain("and this");
  first.open();
  await ended(r);
  expect(r.of("turn_end")[0].reason).toBe("stop");
});

test("a message after an interrupt waits for the end of the turn and becomes the next one", async () => {
  const stop = gate();
  const r = await play(async (_agent, prompt) => {
    if (prompt === "do it") {
      await stop.wait;
      return "cancelled";
    }
    return "end_turn";
  });
  await until(() => r.fake.prompts().length === 1);
  await r.holder.interrupt();
  await r.holder.send("start again", "panel");
  expect(r.fake.prompts()).toEqual(["do it"]);
  stop.open();
  await ended(r, 2);
  expect(r.of("turn_end").map((l) => l.reason)).toEqual(["interrupted", "stop"]);
});

// --- the session ---

test("a known conversation resumes by its id, without the rules", async () => {
  const r = rig({ preface: "RULES\n" }, { thread_id: "old_1", pending_prompt: "go on" });
  await r.holder.start();
  await ended(r);
  expect(r.fake.params("session/resume")).toEqual([{ sessionId: "old_1", cwd: r.home, mcpServers: [] }]);
  expect(r.fake.params("session/load")).toEqual([]);
  expect(r.fake.prompts()).toEqual(["go on"]);
  expect(r.record().thread_id).toBe("old_1");
});

const mcp_servers = [{ name: "aiflow_run", command: "aiflow", args: ["agent-mcp"], env: [{ name: "AIFLOW_RUN_TASK", value: "paint" }] }];

test("a resumed conversation gets the servers of the launch again", async () => {
  const r = rig({ mcp_servers }, { thread_id: "old_1" });
  await r.holder.start();
  expect(r.fake.params("session/resume")).toEqual([{ sessionId: "old_1", cwd: r.home, mcpServers: mcp_servers }]);
});

test("without resume a known conversation is loaded", async () => {
  const r = rig({}, { thread_id: "old_1", pending_prompt: "go on" });
  r.fake.capabilities = { loadSession: true };
  await r.holder.start();
  await ended(r);
  expect(r.fake.params("session/load").length).toBe(1);
  expect(r.record().thread_id).toBe("old_1");
});

test("an id that the agent does not know gives a new session with the rules in its first message", async () => {
  const r = rig({ preface: "RULES\n" }, { thread_id: "gone_1", pending_prompt: "go on" });
  r.fake.routes.set("session/resume", () => {
    throw new Refusal(-32002, "Session not found: gone_1");
  });
  await r.holder.start();
  await ended(r);
  expect(r.fake.prompts()).toEqual(["RULES\ngo on"]);
  expect(r.of("system")).toMatchObject([{ code: "resume_unsupported" }]);
  expect(r.record().thread_id).toBe("acp_1");
});

test("the mode, the model and the effort are set before the first prompt; the model decides the efforts", async () => {
  const r = rig({ mode: "plan", model: "Pro Large", effort: "high" }, { pending_prompt: "do it" });
  const model = select("model", "flash", [
    { group: "g", name: "G", options: [{ value: "flash", name: "Flash" }, { value: "pro-l", name: "Pro Large" }] },
  ]);
  r.fake.opened = { ...r.fake.opened, configOptions: [model] };
  r.fake.routes.set("session/set_config_option", () => ({ configOptions: [model, select("thought_level", "low", values("low", "high"))] }));
  await r.holder.start();
  await ended(r);
  expect(r.fake.seen.map((s) => s.method)).toEqual([
    "initialize",
    "session/new",
    "session/set_mode",
    "session/set_config_option",
    "session/set_config_option",
    "session/prompt",
  ]);
  expect(r.fake.params("session/set_mode")).toEqual([{ sessionId: "acp_1", modeId: "plan" }]);
  expect(r.fake.params("session/set_config_option")).toEqual([
    { sessionId: "acp_1", configId: "model", value: "pro-l" },
    { sessionId: "acp_1", configId: "thought_level", value: "high" },
  ]);
});

test("the effort xhigh is found under the name Extra", async () => {
  const r = rig({ effort: "xhigh" }, { pending_prompt: "do it" });
  const effort = select("thought_level", "low", [{ value: "low", name: "Low" }, { value: "e3", name: "Extra" }]);
  r.fake.opened = { ...r.fake.opened, configOptions: [effort] };
  r.fake.routes.set("session/set_config_option", () => ({ configOptions: [effort] }));
  await r.holder.start();
  await ended(r);
  expect(r.fake.params("session/set_config_option")).toEqual([{ sessionId: "acp_1", configId: "thought_level", value: "e3" }]);
});

test("auto mode is selected when the agent offers it, and falls back to accept-edits otherwise", async () => {
  const withAuto = rig({ mode: "auto" }, { pending_prompt: "do it" });
  withAuto.fake.opened = {
    modes: {
      currentModeId: "default",
      availableModes: ["default", "accept-edits", "auto", "plan"].map((id) => ({ id, name: id })),
    },
  };
  await withAuto.holder.start();
  await ended(withAuto);
  expect(withAuto.fake.params("session/set_mode")).toEqual([{ sessionId: "acp_1", modeId: "auto" }]);

  const withoutAuto = rig({ mode: "auto" }, { pending_prompt: "do it" });
  await withoutAuto.holder.start();
  await ended(withoutAuto);
  expect(withoutAuto.fake.params("session/set_mode")).toEqual([{ sessionId: "acp_1", modeId: "accept-edits" }]);
});

test("a model slug with an effort suffix selects the base model and its effort, while explicit effort wins", async () => {
  const r = rig({ model: "gemini-4-neon-xhigh" }, { pending_prompt: "do it" });
  const model = select("model", "gemini-helium", values("gemini-helium", "gemini-4-neon"));
  const effort = select("thought_level", "high", values("low", "medium", "high", "xhigh"));
  r.fake.opened = { ...r.fake.opened, configOptions: [model, effort] };
  r.fake.routes.set("session/set_config_option", () => ({ configOptions: [model, effort] }));
  await r.holder.start();
  await ended(r);
  expect(r.fake.params("session/set_config_option")).toEqual([
    { sessionId: "acp_1", configId: "model", value: "gemini-4-neon" },
    { sessionId: "acp_1", configId: "thought_level", value: "xhigh" },
  ]);

  const override = rig({ model: "gemini-4-neon-xhigh", effort: "low" }, { pending_prompt: "do it" });
  override.fake.opened = { ...override.fake.opened, configOptions: [model, effort] };
  override.fake.routes.set("session/set_config_option", () => ({ configOptions: [model, effort] }));
  await override.holder.start();
  await ended(override);
  expect(override.fake.params("session/set_config_option")).toEqual([
    { sessionId: "acp_1", configId: "model", value: "gemini-4-neon" },
    { sessionId: "acp_1", configId: "thought_level", value: "low" },
  ]);

  const noEffort = rig({ model: "gemini-4-neon-high" }, { pending_prompt: "do it" });
  noEffort.fake.opened = { ...noEffort.fake.opened, configOptions: [model] };
  noEffort.fake.routes.set("session/set_config_option", () => ({ configOptions: [model] }));
  await noEffort.holder.start();
  await ended(noEffort);
  expect(noEffort.fake.params("session/set_config_option")).toEqual([
    { sessionId: "acp_1", configId: "model", value: "gemini-4-neon" },
  ]);
});

test.each([
  [{ mode: "bogus" }, 'no mode "bogus"'],
  [{ model: "other" }, 'does not offer the model "other" (offered: flash)'],
  [{ effort: "high" }, "offers no choice of the effort"],
] as [Partial<Launch>, string][])("a setting that the agent does not offer fails the launch: %j", async (launch, error) => {
  const r = rig(launch, { pending_prompt: "do it" });
  r.fake.opened = { ...r.fake.opened, configOptions: [select("model", "flash", values("flash"))] };
  await r.holder.start();
  expect(r.record().status).toBe("failed");
  expect(r.record().error).toContain(error);
  expect(r.fake.prompts()).toEqual([]);
});

test("without a login the session fails with the command to run; no login starts by itself", async () => {
  const r = rig({}, { pending_prompt: "do it" });
  r.fake.authMethods = [{ id: "oauth-personal", name: "Google" }, { id: "gemini-api-key", name: "API key" }];
  r.fake.routes.set("session/new", () => {
    throw new Refusal(-32000, "Authentication required");
  });
  await r.holder.start();
  expect(r.fake.params("authenticate")).toEqual([]);
  expect(r.record().status).toBe("failed");
  expect(r.record().error).toContain("agy acp --login");
});

test("an untrusted folder is an error that says how to trust it", async () => {
  const r = rig({}, { pending_prompt: "do it" });
  r.fake.routes.set("session/new", () => {
    throw new Refusal(-32603, "workspace is not trusted");
  });
  await r.holder.start();
  expect(r.record().error).toContain("open this folder once in `agy`");
});

test("an idle start sends no prompt and prepends the preface to the first user message only on the wire", async () => {
  const preface = "<aiflow-instructions>\nRULES\n</aiflow-instructions>\n\n";
  const r = rig({ preface }, {});
  await r.holder.start();
  await settled(r, "idle");
  expect(r.fake.prompts()).toEqual([]);
  expect(r.of("user")).toEqual([]);
  expect(r.record().adapter_state).toMatchObject({ preface_due: true });

  await r.holder.send("hello", "panel");
  await ended(r);
  expect(r.fake.prompts()).toEqual([`${preface}hello`]);
  expect(r.of("user").map((l) => l.text)).toEqual(["hello"]);
  expect(r.record().adapter_state).toMatchObject({ preface_due: false });

  await r.holder.send("second", "panel");
  await ended(r, 2);
  expect(r.fake.prompts()).toEqual([`${preface}hello`, "second"]);
});

test("an idle holder restart keeps persisted preface_due for the first user message", async () => {
  const preface = "<aiflow-instructions>\nRULES\n</aiflow-instructions>\n\n";
  const first = rig({ preface }, {});
  await first.holder.start();
  await settled(first, "idle");
  await first.holder.end("idle");
  const saved = first.record();
  expect(saved.thread_id).toBe("acp_1");
  expect(saved.adapter_state).toMatchObject({ preface_due: true });

  const second = rig({ preface }, { thread_id: saved.thread_id, adapter_state: saved.adapter_state });
  await second.holder.start();
  await settled(second, "idle");
  expect(second.fake.params("session/resume")).toEqual([{ sessionId: "acp_1", cwd: second.home, mcpServers: [] }]);
  expect(second.fake.prompts()).toEqual([]);

  await second.holder.send("hello after restart", "panel");
  await ended(second);
  expect(second.fake.prompts()).toEqual([`${preface}hello after restart`]);
  expect(second.of("user").map((l) => l.text)).toEqual(["hello after restart"]);
  expect(second.record().adapter_state).toMatchObject({ preface_due: false });

  await second.holder.send("follow-up", "panel");
  await ended(second, 2);
  expect(second.fake.prompts()).toEqual([`${preface}hello after restart`, "follow-up"]);
});

// --- auto-approve safe aiflow commands ---

test.each([
  "aiflow status --active",
  "aiflow.exe doctor --quick",
  "aiflow status --intake-rules; aiflow projects",
  'cd "C:\\Users\\Winuser\\repo"; aiflow status --active',
  "Set-Location repo; aiflow enqueue \"$env:CLAUDE_JOB_DIR\\tmp\\tasks.json\"",
  "aiflow ui --open --detach",
  "aiflow up --open",
  "\"C:\\Program Files\\aiflow\\aiflow.exe\" status",
])("auto-approves safe aiflow command with allow_once without waiting: %s", async (cmd) => {
  let answer: unknown;
  const r = await play(
    async (agent) => {
      answer = (
        await agent.permission(all, {
          toolCallId: "t1",
          title: cmd,
          kind: "execute",
          rawInput: { CommandLine: cmd },
        })
      ).result;
      return "end_turn";
    },
    {
      mode: "auto",
      auto_approve_aiflow: true,
      aiflow_exe: "C:\\Program Files\\aiflow\\aiflow.exe",
    },
  );
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "selected", optionId: "yes" } });
  expect(r.of("ask")).toEqual([]);
});

test("auto-approval stays active when auto mode falls back to default at runtime", async () => {
  let answer: unknown;
  const r = rig(
    { mode: "auto", auto_approve_aiflow: true },
    { pending_prompt: "do it" },
  );
  r.fake.opened = {
    modes: { currentModeId: "default", availableModes: [{ id: "default", name: "default" }] },
  };
  r.fake.turn = async (agent) => {
    answer = (
      await agent.permission(all, {
        toolCallId: "t1",
        title: "aiflow status",
        kind: "execute",
        rawInput: { CommandLine: "aiflow status" },
      })
    ).result;
    return "end_turn";
  };
  await r.holder.start();
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "selected", optionId: "yes" } });
  expect(r.of("ask")).toEqual([]);
});

test.each([
  "aiflow approve my-task",
  "aiflow allow-path my-task '*'",
  "aiflow down",
  "aiflow stop",
  "aiflow forget",
  "aiflow serve my-task -- echo hi",
  "aiflow up --hub",
  "aiflow up --hu",
  "aiflow up --foreground",
  "aiflow up --f",
  "aiflow up --fore",
  "aiflow ui",
  "aiflow ui --open",
  "aiflow ui --demo --detach",
  "aiflow ui --port 8766 --detach",
  "aiflow ui --p 8766 --detach",
  "aiflow ui --scenario board --detach",
  "./aiflow status",
  "aiflow status | grep x",
  "aiflow status > out.txt",
  "aiflow status < in.txt",
  "aiflow status (echo x)",
  "aiflow status @(echo x)",
  "aiflow status { echo x }",
  "aiflow status $(echo x)",
  'aiflow status "$(echo x)"',
  'aiflow status "${env:X}"',
  'aiflow status "`$(echo x)"',
  "aiflow ap`prove my-task",
  'aiflow "approve" my-task',
  "aiflow status\nrm -rf .",
  "aiflow status; rm -rf .",
  "cd /tmp",
  "git status",
])("never auto-approves unsafe or forbidden command: %s", async (cmd) => {
  let answer: unknown;
  const r = await play(
    async (agent) => {
      answer = (
        await agent.permission(all, {
          toolCallId: "t1",
          title: "aiflow status",
          kind: "execute",
          rawInput: { CommandLine: cmd },
        })
      ).result;
      return "end_turn";
    },
    { mode: "auto", auto_approve_aiflow: true },
  );
  await settled(r, "waiting");
  const ask = r.of("ask")[0];
  expect(ask).toMatchObject({ ask_kind: "permission" });
  await r.holder.answer(String(ask.id), "reject");
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "selected", optionId: "no" } });
});

test("falls through to asking when allow_once is missing, auto_approve_aiflow is off, or rawInput has no command", async () => {
  // missing allow_once -> never selects allow_always
  const noOnce = await play(
    async (agent) => {
      await agent.permission([["ever", "allow_always"], ["no", "reject_once"]], {
        toolCallId: "t1",
        title: "aiflow status",
        kind: "execute",
        rawInput: { CommandLine: "aiflow status" },
      });
      return "end_turn";
    },
    { auto_approve_aiflow: true },
  );
  await settled(noOnce, "waiting");
  await noOnce.holder.answer(String(noOnce.of("ask")[0].id), "reject");
  await ended(noOnce);

  // auto_approve_aiflow off
  const disabled = await play(
    async (agent) => {
      await agent.permission(all, {
        toolCallId: "t1",
        title: "aiflow status",
        kind: "execute",
        rawInput: { CommandLine: "aiflow status" },
      });
      return "end_turn";
    },
    {},
  );
  await settled(disabled, "waiting");
  await disabled.holder.answer(String(disabled.of("ask")[0].id), "reject");
  await ended(disabled);

  // non-command input (title alone is never trusted)
  const noInput = await play(
    async (agent) => {
      await agent.permission(all, {
        toolCallId: "t1",
        title: "aiflow status",
        kind: "execute",
        rawInput: { Path: "a.txt" },
      });
      return "end_turn";
    },
    { auto_approve_aiflow: true },
  );
  await settled(noInput, "waiting");
  await noInput.holder.answer(String(noInput.of("ask")[0].id), "reject");
  await ended(noInput);
});

test("permission request arriving while cancelling returns cancelled without auto-approving", async () => {
  const stop = gate();
  let answer: unknown;
  const r = await play(
    async (agent) => {
      await stop.wait;
      answer = (
        await agent.permission(all, {
          toolCallId: "t1",
          title: "aiflow status",
          kind: "execute",
          rawInput: { CommandLine: "aiflow status" },
        })
      ).result;
      return "cancelled";
    },
    { auto_approve_aiflow: true },
  );
  await until(() => r.fake.prompts().length === 1);
  await r.holder.interrupt();
  stop.open();
  await ended(r);
  expect(answer).toEqual({ outcome: { outcome: "cancelled" } });
  expect(r.of("ask")).toEqual([]);
});

// --- OpenIdle / preface_due ---

test("idle start with preface persists preface_due and prepends it to the first later prompt", async () => {
  const r = rig({ preface: "RULES\n\n" });
  await r.holder.start();
  await settled(r, "idle");
  expect(r.fake.prompts()).toEqual([]);
  expect(r.record().adapter_state).toMatchObject({ preface_due: true });
  await r.holder.send("hello", "panel");
  await ended(r);
  expect(r.fake.prompts()).toEqual(["RULES\n\nhello"]);
  expect(r.record().adapter_state).toMatchObject({ preface_due: false });
});

// --- ACP form elicitation ---

test("initialize advertises clientCapabilities.elicitation.form", async () => {
  const r = await play(() => "end_turn");
  await ended(r);
  expect(r.fake.params("initialize")[0]).toMatchObject({
    clientCapabilities: { elicitation: { form: {} } },
  });
});

test("elicitation/create single-select (oneOf and enum) and custom text reply", async () => {
  const replies: unknown[] = [];
  const r = await play(async (agent) => {
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Pick an approach",
          requestedSchema: {
            type: "object",
            properties: {
              approach: {
                type: "string",
                title: "Approach",
                description: "Choose one",
                oneOf: [
                  { const: "fast", title: "Fast path", description: "Minimal changes" },
                  { const: "full", title: "Full rewrite", description: "Clean slate" },
                ],
              },
            },
          },
        })
      ).result,
    );
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Pick a color",
          requestedSchema: {
            type: "object",
            properties: {
              color: {
                type: "string",
                enum: ["r", "g"],
                enumNames: ["Red", "Green"],
              },
            },
          },
        })
      ).result,
    );
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Custom?",
          requestedSchema: {
            type: "object",
            properties: {
              mode: { type: "string", oneOf: [{ const: "a", title: "Alpha" }] },
            },
          },
        })
      ).result,
    );
    return "end_turn";
  });

  await settled(r, "waiting");
  const ask1 = r.of("ask")[0];
  expect(ask1).toMatchObject({
    ask_kind: "question",
    text: "Pick an approach",
    options: ["Fast path", "Full rewrite"],
    questions: [{ key: "approach", header: "Approach", text: "Choose one", options: ["Fast path", "Full rewrite"], descriptions: ["Minimal changes", "Clean slate"], multiple: false, custom: true }],
  });
  await r.holder.answer(String(ask1.id), "Fast path");

  await until(() => r.of("ask").length === 2);
  await settled(r, "waiting");
  await r.holder.answer(String(r.of("ask")[1].id), "Green");

  await until(() => r.of("ask").length === 3);
  await settled(r, "waiting");
  await r.holder.answer(String(r.of("ask")[2].id), "", "my custom answer");

  await ended(r);
  expect(replies).toEqual([
    { action: "accept", content: { approach: "fast" } },
    { action: "accept", content: { color: "g" } },
    { action: "accept", content: { mode: "my custom answer" } },
  ]);
});

test("elicitation/create multi-select (items.anyOf) and multi-question form", async () => {
  let reply: unknown;
  const r = await play(async (agent) => {
    reply = (
      await agent.request("elicitation/create", {
        sessionId: agent.session,
        mode: "form",
        message: "Configure",
        requestedSchema: {
          type: "object",
          properties: {
            targets: {
              type: "array",
              title: "Targets",
              items: {
                anyOf: [
                  { const: "win", title: "Windows" },
                  { const: "lin", title: "Linux" },
                  { const: "mac", title: "macOS" },
                ],
              },
            },
            confirm: { type: "boolean", title: "Confirm" },
            retries: { type: "integer", title: "Retries" },
            note: { type: "string", title: "Note" },
          },
        },
      })
    ).result;
    return "end_turn";
  });

  await settled(r, "waiting");
  const ask = r.of("ask")[0];
  expect(ask).toMatchObject({ ask_kind: "question" });
  await r.holder.answer(String(ask.id), ["Windows, macOS", "Yes", "3", ""]);
  await ended(r);
  expect(reply).toEqual({
    action: "accept",
    content: { targets: ["win", "mac"], confirm: true, retries: 3 },
  });
});

test("elicitation/create handles reject, Withdrawn, interrupt, $/cancel_request, and url mode", async () => {
  // reject -> decline
  let declined: unknown;
  const r1 = await play(async (agent) => {
    declined = (
      await agent.request("elicitation/create", {
        sessionId: agent.session,
        mode: "form",
        message: "Proceed?",
        requestedSchema: { type: "object", properties: { ok: { type: "boolean" } } },
      })
    ).result;
    return "end_turn";
  });
  await settled(r1, "waiting");
  await r1.holder.answer(String(r1.of("ask")[0].id), "reject");
  await ended(r1);
  expect(declined).toEqual({ action: "decline" });

  // Withdrawn (queue message) -> cancel
  let withdrawn: unknown;
  const r2 = await play(async (agent, prompt) => {
    if (prompt === "do it") {
      withdrawn = (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Pick?",
          requestedSchema: { type: "object", properties: { a: { type: "string" } } },
        })
      ).result;
    }
    return "end_turn";
  });
  await settled(r2, "waiting");
  await r2.holder.send("amendment", "queue");
  await ended(r2);
  expect(withdrawn).toEqual({ action: "cancel" });

  // interrupt -> cancel
  let interrupted: unknown;
  const r3 = await play(async (agent) => {
    interrupted = (
      await agent.request("elicitation/create", {
        sessionId: agent.session,
        mode: "form",
        message: "Pick?",
        requestedSchema: { type: "object", properties: { a: { type: "string" } } },
      })
    ).result;
    await agent.cancelled;
    return "cancelled";
  });
  await settled(r3, "waiting");
  await r3.holder.interrupt();
  await ended(r3);
  expect(interrupted).toEqual({ action: "cancel" });

  // $/cancel_request -> cancel
  let serverCancelled: unknown;
  const r4 = await play(async (agent) => {
    const req = agent.request("elicitation/create", {
      sessionId: agent.session,
      mode: "form",
      message: "Pick?",
      requestedSchema: { type: "object", properties: { a: { type: "string" } } },
    });
    await new Promise((resolve) => setTimeout(resolve, 20));
    agent.withdraw();
    serverCancelled = (await req).result;
    return "end_turn";
  });
  await ended(r4);
  expect(serverCancelled).toEqual({ action: "cancel" });

  // mode: "url" -> decline without waiting
  let urlResult: unknown;
  const r5 = await play(async (agent) => {
    urlResult = (
      await agent.request("elicitation/create", {
        sessionId: agent.session,
        mode: "url",
        message: "Open link",
        url: "https://example.com",
      })
    ).result;
    return "end_turn";
  });
  await ended(r5);
  expect(urlResult).toEqual({ action: "decline" });
  expect(r5.of("ask")).toEqual([]);
});

test("elicitation/create folds optional *_other companion fields and routes custom answers to them", async () => {
  const replies: unknown[] = [];
  const r = await play(async (agent) => {
    // Multi-question single-select (Antigravity ask_question shape)
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "The agent has 2 questions.",
          requestedSchema: {
            type: "object",
            properties: {
              q1: {
                type: "string",
                title: "Add Reviewed-by trailer?",
                enum: ["Only in review headers", "Add to squash commit"],
              },
              q1_other: {
                type: "string",
                title: "Other",
                description: "Optional free-form answer to: Add Reviewed-by trailer?",
              },
              q2: {
                type: "string",
                title: "Add Co-Authored-By setting?",
                oneOf: [
                  { const: "always", title: "Always on" },
                  { const: "toggle", title: "Project setting" },
                ],
              },
              q2_other: {
                type: "string",
                title: "Other",
                description: "Optional free-form answer to: Add Co-Authored-By setting?",
              },
            },
          },
        })
      ).result,
    );
    // Single question with *_other answered via custom text in chat input
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Pick a branch",
          requestedSchema: {
            type: "object",
            properties: {
              q1: { type: "string", enum: ["main", "dev"] },
              q1_other: { type: "string", title: "Other", description: "Optional free-form answer to: Pick a branch" },
            },
          },
        })
      ).result,
    );
    // Single question with *_other skipped
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Optional choice",
          requestedSchema: {
            type: "object",
            properties: {
              q1: { type: "string", title: "Choice", enum: ["A", "B"] },
              q1_other: { type: "string", title: "Other" },
            },
          },
        })
      ).result,
    );
    return "end_turn";
  });

  await settled(r, "waiting");
  const ask1 = r.of("ask")[0];
  expect(ask1.questions).toEqual([
    {
      key: "q1",
      header: "Add Reviewed-by trailer?",
      text: "Add Reviewed-by trailer?",
      options: ["Only in review headers", "Add to squash commit"],
      multiple: false,
      custom: true,
    },
    {
      key: "q2",
      header: "Add Co-Authored-By setting?",
      text: "Add Co-Authored-By setting?",
      options: ["Always on", "Project setting"],
      multiple: false,
      custom: true,
    },
  ]);
  await r.holder.answer(String(ask1.id), ["Only in review headers", "Disable for forks"]);

  await until(() => r.of("ask").length === 2);
  await settled(r, "waiting");
  const ask2 = r.of("ask")[1];
  expect(ask2.questions).toEqual([
    { key: "q1", header: "", text: "Pick a branch", options: ["main", "dev"], multiple: false, custom: true },
  ]);
  await r.holder.send("release/v2", "panel");

  await until(() => r.of("ask").length === 3);
  await settled(r, "waiting");
  await r.holder.answer(String(r.of("ask")[2].id), []);

  await ended(r);
  expect(replies).toEqual([
    { action: "accept", content: { q1: "Only in review headers", q2_other: "Disable for forks" } },
    { action: "accept", content: { q1_other: "release/v2" } },
    { action: "accept", content: {} },
  ]);
});

test("elicitation/create folds *_other for multi-select arrays and keeps unrelated *_other fields", async () => {
  const replies: unknown[] = [];
  const r = await play(async (agent) => {
    // Multi-select array with *_other: predefined options
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Targets",
          requestedSchema: {
            type: "object",
            properties: {
              targets: {
                type: "array",
                title: "Targets",
                items: { anyOf: [{ const: "win", title: "Windows" }, { const: "lin", title: "Linux" }] },
              },
              targets_other: { type: "string", title: "Other" },
            },
          },
        })
      ).result,
    );
    // Multi-select array with *_other: custom text only
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Targets",
          requestedSchema: {
            type: "object",
            properties: {
              targets: {
                type: "array",
                title: "Targets",
                items: { anyOf: [{ const: "win", title: "Windows" }, { const: "lin", title: "Linux" }] },
              },
              targets_other: { type: "string", title: "Other" },
            },
          },
        })
      ).result,
    );
    // Non-companion *_other fields stay separate: standalone, required, and paired with plain text
    replies.push(
      (
        await agent.request("elicitation/create", {
          sessionId: agent.session,
          mode: "form",
          message: "Details",
          requestedSchema: {
            type: "object",
            required: ["q1_other"],
            properties: {
              q1: { type: "string", title: "Pick", enum: ["A", "B"] },
              q1_other: { type: "string", title: "Required reason" },
              note: { type: "string", title: "Note" },
              note_other: { type: "string", title: "Extra note" },
              orphan_other: { type: "string", title: "Orphan" },
            },
          },
        })
      ).result,
    );
    return "end_turn";
  });

  await settled(r, "waiting");
  const ask1 = r.of("ask")[0];
  expect((ask1.questions as { key: string }[]).map((q) => q.key)).toEqual(["targets"]);
  await r.holder.answer(String(ask1.id), ["Windows", "Linux"]);

  await until(() => r.of("ask").length === 2);
  await settled(r, "waiting");
  await r.holder.answer(String(r.of("ask")[1].id), [], "FreeBSD");

  await until(() => r.of("ask").length === 3);
  await settled(r, "waiting");
  const ask3 = r.of("ask")[2];
  expect((ask3.questions as { key: string }[]).map((q) => q.key)).toEqual([
    "q1",
    "q1_other",
    "note",
    "note_other",
    "orphan_other",
  ]);
  await r.holder.answer(String(ask3.id), ["A", "because", "hi", "more", "solo"]);

  await ended(r);
  expect(replies).toEqual([
    { action: "accept", content: { targets: ["win", "lin"] } },
    { action: "accept", content: { targets_other: "FreeBSD" } },
    { action: "accept", content: { q1: "A", q1_other: "because", note: "hi", note_other: "more", orphan_other: "solo" } },
  ]);
});

// --- token usage ---

test("live turnUsage updates and final PromptResponse.usage normalize tokens without double-counting across steps or turns", async () => {
  let turn = 0;
  const r = await play((agent) => {
    turn += 1;
    if (turn === 1) {
      agent.update({ sessionUpdate: "usage_update", used: 0, size: 1048576 });
      agent.update({
        sessionUpdate: "usage_update",
        used: 12294,
        size: 1048576,
        _meta: {
          antigravity: {
            turnUsage: {
              inputTokens: 12026,
              outputTokens: 268,
              cachedReadTokens: 0,
              cachedWriteTokens: 0,
              thoughtTokens: 217,
              totalTokens: 12294,
            },
          },
        },
      });
      agent.update({
        sessionUpdate: "usage_update",
        used: 13583,
        size: 1048576,
        _meta: {
          antigravity: {
            turnUsage: {
              inputTokens: 16990,
              outputTokens: 1200,
              cachedReadTokens: 20286,
              cachedWriteTokens: 0,
              thoughtTokens: 921,
              totalTokens: 38476,
            },
          },
        },
      });
      return {
        stopReason: "end_turn",
        usage: {
          inputTokens: 16990,
          outputTokens: 1200,
          cachedReadTokens: 20286,
          cachedWriteTokens: 0,
          thoughtTokens: 921,
          totalTokens: 38476,
        },
      };
    }
    agent.update({
      sessionUpdate: "usage_update",
      used: 14236,
      size: 1048576,
      _meta: {
        antigravity: {
          turnUsage: {
            inputTokens: 16204,
            outputTokens: 149,
            cachedReadTokens: 12003,
            cachedWriteTokens: 0,
            thoughtTokens: 43,
            totalTokens: 28356,
          },
        },
      },
    });
    return {
      stopReason: "end_turn",
      usage: {
        inputTokens: 16204,
        outputTokens: 149,
        cachedReadTokens: 12003,
        cachedWriteTokens: 0,
        thoughtTokens: 43,
        totalTokens: 28356,
      },
    };
  });
  await ended(r);
  await r.holder.send("turn two", "panel");
  await ended(r, 2);

  const turn1 = r.of("usage").filter((l) => l.id === "1:usage");
  expect(turn1.length).toBe(3); // initial 0, step 1, step 2 (final PromptResponse.usage deduplicated)
  expect(turn1[0]).toMatchObject({ input: 0, output: 0, reasoning: 0, cache_read: 0, cache_write: 0, context: 0, window: 1048576 });
  expect(turn1[1]).toMatchObject({ input: 12026, output: 51, reasoning: 217, cache_read: 0, cache_write: 0, context: 12294, window: 1048576 });
  expect(turn1[2]).toMatchObject({ input: 37276, output: 279, reasoning: 921, cache_read: 20286, cache_write: 0, context: 13583, window: 1048576 });

  const turn2 = r.of("usage").filter((l) => l.id === "2:usage");
  expect(turn2.length).toBe(1);
  expect(turn2[0]).toMatchObject({ input: 28207, output: 106, reasoning: 43, cache_read: 12003, cache_write: 0, context: 14236, window: 1048576 });
});

test("a steered turn keeps the latest non-empty PromptResponse.usage", async () => {
  const first = gate();
  const second = gate();
  const r = await play(async (agent, prompt) => {
    if (prompt === "do it") {
      agent.update({ sessionUpdate: "tool_call", toolCallId: "t1", title: "sleep", kind: "execute", status: "in_progress" });
      await first.wait;
      return {
        stopReason: "end_turn",
        usage: {
          inputTokens: 500,
          outputTokens: 80,
          cachedReadTokens: 200,
          cachedWriteTokens: 0,
          thoughtTokens: 30,
          totalTokens: 780,
        },
      };
    }
    await second.wait;
    return "end_turn";
  });
  await until(() => r.of("tool").length === 1);
  await r.holder.send("and this", "queue");
  await until(() => r.fake.prompts().length === 2);
  first.open();
  await new Promise((resolve) => setTimeout(resolve, 30));
  second.open();
  await ended(r);
  expect(r.of("usage")).toMatchObject([
    { id: "1:usage", input: 700, output: 50, reasoning: 30, cache_read: 200, cache_write: 0 },
  ]);
});
