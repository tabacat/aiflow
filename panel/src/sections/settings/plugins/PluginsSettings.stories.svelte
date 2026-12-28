<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import SettingCard from "../SettingCard.svelte";
  import type { Tool } from "../types.ts";
  import PluginLog from "./PluginLog.svelte";
  import PluginsSettings from "./PluginsSettings.svelte";
  import type { AppPlugin, OfferedPlugin, PluginSource } from "./types.ts";

  const nothing = () => undefined;
  const tool = (id: string, name: string, more: Partial<Tool>): Tool =>
    ({ id, name, abbr: name.slice(0, 2), custom: false, enabled: true, state: "ok", why: "", models: [], session: true, used_by: [], ...more });
  /** Types a limit that the service refuses. */
  const typeWrongLimit = async ({ canvasElement }: { canvasElement: HTMLElement }): Promise<void> => {
    const input = canvasElement.querySelector<HTMLInputElement>("#limit-acme-board")!;
    input.value = "0";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.dispatchEvent(new Event("change", { bubbles: true }));
  };
  const { Story } = defineMeta({
    title: "Sections/Settings/Plugins",
    component: PluginsSettings,
    render: template,
    args: {
      plugins: [], onenable: nothing, onrestart: nothing, onlog: nothing, onremove: nothing, onlimit: nothing, onagentcli: nothing, onprepare: nothing, onagree: nothing, ondecline: nothing,
      onrefresh: nothing, onaddsource: nothing, onremovesource: nothing, tools: [
        tool("claude", "Claude Code", { models: ["opus", "sonnet", "haiku"], efforts: ["low", "medium", "high"], agents: { read: null, write: null } }),
        tool("codex", "Codex", { agents: { read: "Codex не умеет только читать", write: null } }),
      ],
    },
  });
  const github = "github:acme/aiflow-plugins";
  const folder = "C:\\work\\my-plugin\\dist";
  const board: AppPlugin = {
    id: "acme-board", name: "Acme Board", description: "Доска идей с приоритетами", version: "1.2.0", source: github, enabled: true, state: "running",
    rights: ["projects", "tasks.read", "tasks.create", "events", "tab"], task_limit: 10,
  };
  const withTools: AppPlugin = {
    ...board, rights: [...board.rights, "agents.tools"],
    tools: [
      { name: "find_idea", description: "Находит идею на доске по номеру или словам", access: "read", shared: true },
      { name: "publish", description: "Публикует идею и отвечает её адресом", access: "write", shared: false },
    ],
  };
  const withAgents: AppPlugin = {
    ...withTools, rights: [...withTools.rights, "agents", "agents.shared"],
    agents: [
      { name: "sorter", title: "Сортировщик идей", description: "Читает новые идеи и предлагает порядок", access: "read", shared: true, foreign_tools: [], runs_on: [{ cli: "claude", model: "sonnet", effort: "medium" }] },
      {
        name: "writer", title: "Автор описаний", description: "Пишет описание идеи в файл проекта", access: "write", shared: false, foreign_tools: ["acme-search/find", "acme-search/open_page"],
        runs_on: [{ cli: "claude", model: "", effort: "" }], chosen: { cli: "codex", model: "", effort: "" },
      },
    ],
    checks: [{ name: "has_links", description: "В описании есть ссылки на источники" }],
  };
  const releases: AppPlugin = { id: "release-notes", name: "Release Notes", description: "Собирает заметки к выпуску", version: "0.4.1", source: folder, enabled: true, state: "running", rights: ["tasks.read"] };
  const offered: OfferedPlugin[] = [
    { id: "time-report", name: "Time Report", description: "Отчёт по времени задач за неделю", version: "2.0.1", source: github },
    { id: "chat-bridge", name: "Chat Bridge", description: "Сообщения о задачах в чат команды", version: "3.1.0", source: github, incompatible: "Нужен API плагинов 2.0, в этом aiflow — 1.0. Обновите aiflow." },
  ];
  const sources: PluginSource[] = [{ address: github, kind: "github", count: 3 }, { address: folder, kind: "folder", count: 1 }];
</script>

{#snippet template(args: import("svelte").ComponentProps<typeof PluginsSettings>)}
  <SettingCard id="settings-plugins" title={T("Плагины", "Plugins")}><PluginsSettings {...args} /></SettingCard>
{/snippet}

<Story name="Installed" args={{ plugins: [withTools, releases], offered, sources }} />
<Story name="Agents" args={{ plugins: [withAgents, releases], offered, sources }} />
<Story name="Empty" args={{ plugins: [] }} />
<Story name="Loading" args={{ plugins: null }} />
<Story name="Error" args={{ plugins: null, error: "Не удалось прочитать список плагинов: файл занят другой программой." }} />
<Story name="Every state" play={typeWrongLimit} args={{
  onlimit: () => Promise.resolve("нужно целое число от 1 до 100"),
  sources: [{ address: github, kind: "github", count: 0, error: "gh: нет доступа к репозиторию acme/aiflow-plugins" }, { address: folder, kind: "folder", count: 1, skipped: ["time-report: 2.0.1: неверный sha256"] }],
  plugins: [
    { ...board, latest: "1.3.0" },
    { ...board, id: "a", name: "Acme Search", state: "starting" },
    { ...board, id: "b", name: "Acme Sync", state: "off", enabled: false },
    { ...board, id: "c", name: "Acme Timer", state: "failed", error: "Процесс завершился 3 раза подряд. Последняя ошибка: NullReferenceException в Acme.Timer.Clock.Next." },
    { ...board, id: "d", name: "Acme Wiki", state: "incompatible", enabled: false, error: "Плагин собран для API 2.0, в этом aiflow — 1.0. Обновите aiflow." },
    { ...board, id: "e", name: "Acme Mail", state: "consent", latest: "1.3.0" },
  ],
}} />
<Story name="Consent to an install" args={{ plugins: [releases], offered, sources, consent: { ask: true, ...withTools, token: "1", touches: ["network", "files"] } }} />
<Story name="Consent to new rights" args={{ plugins: [board, releases], sources, consent: { ask: true, ...board, token: "1", version: "1.3.0", from: "1.2.0", rights: [...board.rights, "secrets"], added: ["secrets"], touches: ["network", "files", "processes"] } }} />
<Story name="Consent to an install with agents" args={{ plugins: [releases], offered, sources, consent: { ask: true, ...withAgents, token: "1", touches: ["network"] } }} />
<Story name="Consent to more for an agent" args={{ plugins: [{ ...withAgents, state: "consent", latest: "1.3.0" }, releases], sources, consent: { ask: true, ...withAgents, token: "1", version: "1.3.0", from: "1.2.0", added: [], touches: ["network"], agents: withAgents.agents!.map((agent) => (agent.name === "writer" ? { ...agent, added: { access: true, foreign_tools: ["acme-search/open_page"] } } : agent)) } }} />
<Story name="Consent to critical rights" args={{ plugins: [releases], offered, sources, consent: { ask: true, ...board, token: "1", rights: ["tasks.read", "tasks.create", "plans.approve", "merge"], critical: ["plans.approve", "merge"], touches: ["network"] } }} />
<Story name="Download in progress" args={{ plugins: [releases], offered, sources, busy: ["time-report"] }} />
<Story name="Log">
  {#snippet template()}
    <PluginLog name="Acme Board" onrefresh={nothing} onclose={nothing} text={"2026-01-01T10:00:00+00:00 Доска открыта\n2026-01-01T10:00:04+00:00 [aiflow] процесс плагина завершился; перезапуск через 5 с\n"} />
  {/snippet}
</Story>
