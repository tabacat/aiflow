<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import SettingCard from "../SettingCard.svelte";
  import PluginsSettings from "./PluginsSettings.svelte";
  import type { AppPlugin, OfferedPlugin, PluginSource } from "./types.ts";

  const nothing = () => undefined;
  const { Story } = defineMeta({
    title: "Sections/Settings/Plugins",
    component: PluginsSettings,
    render: template,
    args: {
      plugins: [], onenable: nothing, onrestart: nothing, onlog: nothing, onremove: nothing, onprepare: nothing, onagree: nothing, ondecline: nothing, onrefresh: nothing,
      onaddsource: nothing, onremovesource: nothing,
    },
  });
  const github = "github:acme/aiflow-plugins";
  const folder = "C:\\work\\my-plugin\\dist";
  const board: AppPlugin = {
    id: "acme-board", name: "Acme Board", description: "Доска идей с приоритетами", version: "1.2.0", source: github, enabled: true, state: "running",
    rights: ["projects", "tasks.read", "tasks.create", "events", "tab"],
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

<Story name="Installed" args={{ plugins: [board, releases], offered, sources }} />
<Story name="Empty" args={{ plugins: [] }} />
<Story name="Loading" args={{ plugins: null }} />
<Story name="Error" args={{ plugins: null, error: "Не удалось прочитать список плагинов: файл занят другой программой." }} />
<Story name="Every state" args={{
  sources: [{ address: github, kind: "github", count: 0, error: "gh: нет доступа к репозиторию acme/aiflow-plugins" }, { address: folder, kind: "folder", count: 1 }],
  plugins: [
    { ...board, latest: "1.3.0" },
    { ...board, id: "a", name: "Acme Search", state: "starting" },
    { ...board, id: "b", name: "Acme Sync", state: "off", enabled: false },
    { ...board, id: "c", name: "Acme Timer", state: "failed", error: "Процесс завершился 3 раза подряд. Последняя ошибка: NullReferenceException в Acme.Timer.Clock.Next." },
    { ...board, id: "d", name: "Acme Wiki", state: "incompatible", enabled: false, error: "Плагин собран для API 2.0, в этом aiflow — 1.0. Обновите aiflow." },
    { ...board, id: "e", name: "Acme Mail", state: "consent", latest: "1.3.0" },
  ],
}} />
<Story name="Consent to an install" args={{ plugins: [releases], offered, sources, consent: { ...board, touches: ["network", "files"] } }} />
<Story name="Consent to new rights" args={{ plugins: [board, releases], sources, consent: { ...board, version: "1.3.0", from: "1.2.0", rights: [...board.rights, "secrets"], added: ["secrets"], touches: ["network", "files", "processes"] } }} />
<Story name="Consent to critical rights" args={{ plugins: [releases], offered, sources, consent: { ...board, rights: ["tasks.read", "tasks.create", "plans.approve", "merge"], critical: ["plans.approve", "merge"], touches: ["network"] } }} />
<Story name="Download in progress" args={{ plugins: [releases], offered, sources, busy: ["time-report"] }} />
