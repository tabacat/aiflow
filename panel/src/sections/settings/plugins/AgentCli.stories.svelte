<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import AgentCli from "./AgentCli.svelte";
  import type { Tool } from "../types.ts";
  import type { CliChoice } from "./agentCli.ts";

  const onlyWrites = (name: string) => T(`${name} не подходит агенту, который только читает`, `${name} does not fit an agent that only reads`);
  const tool = (id: string, name: string, more: Partial<Tool> = {}): Tool => ({
    id, name, abbr: name.slice(0, 2), custom: false, enabled: true, state: "ok", why: "", models: [], session: true, used_by: [], agents: { read: onlyWrites(name), write: null }, ...more,
  });
  const both = { read: null, write: null };
  const own = T("свой CLI не запускает агентов плагинов", "a CLI of your own does not run agents of plugins");
  const tools: Tool[] = [
    tool("claude", "Claude Code", { models: ["opus", "sonnet", "haiku", "fable"], efforts: ["low", "medium", "high", "xhigh", "max"], agents: both }),
    tool("opencode", "opencode", { models: ["acme/large", "acme/small", "example/fast-1", "example/fast-2"], efforts: ["low", "medium", "high"], agents: both }),
    tool("codex", "Codex", { efforts: ["minimal", "low", "medium", "high", "xhigh"] }),
    tool("qwen", "Qwen Code", { state: "missing", why: T("не установлен", "not installed") }),
    tool("custom-acme", "Acme CLI", { custom: true, agents: { read: own, write: own } }),
  ];
  const runsOn: CliChoice[] = [{ cli: "claude", model: "sonnet", effort: "medium" }, { cli: "opencode", model: "", effort: "" }];
  const signedOut = tools.map((one) => (one.id === "claude" ? { ...one, state: "login" as const, why: T("нужен вход", "sign-in needed") } : one));

  const { Story } = defineMeta({
    title: "Sections/Settings/Plugin agent CLI",
    component: AgentCli,
    args: { title: T("Сортировщик идей", "Idea sorter"), level: "read", runsOn, tools, onchange: () => undefined },
  });
</script>

<Story name="As the plugin decided" />
<Story name="As the plugin decided: open" args={{ open: true }} />
<Story name="Second entry of the plugin" args={{ tools: signedOut }} />
<Story name="Chosen by the user" args={{ open: true, chosen: { cli: "claude", model: "opus", effort: "high" } }} />
<Story name="Chosen by the user: a writing agent on Codex" args={{ open: true, level: "write", chosen: { cli: "codex", model: "", effort: "high" } }} />
<Story name="The choice does not fit" args={{ open: true, chosen: { cli: "codex", model: "", effort: "" } }} />
<Story name="Nothing to run on" args={{ runsOn: [{ cli: "claude", model: "", effort: "" }], tools: signedOut }} />
<Story name="Refused" args={{ open: true, onchange: () => Promise.resolve(T("файл plugins.json занят другой программой", "the file plugins.json is in use by another program")) }}
  play={async ({ canvasElement }) => canvasElement.querySelectorAll<HTMLButtonElement>("[role=radio]")[2]!.click()} />
<Story name="Loading" args={{ tools: null }} />
<Story name="Error" args={{ tools: null, toolsError: T("Не удалось проверить инструменты: служба не ответила", "Could not check the tools: the service did not answer") }} />
