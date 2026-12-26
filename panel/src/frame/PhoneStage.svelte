<script lang="ts">
  import { fixture } from "../fixtures/index.ts";
  import SectionStory from "../fixtures/SectionStory.svelte";
  import { audit, nodes } from "../fixtures/server.ts";
  import { T } from "../lib/lang.svelte.ts";
  import type { TabName } from "../lib/ui.svelte.ts";
  import AuditList from "../sections/audit/AuditList.svelte";
  import { EventsPage } from "../sections/events/index.ts";
  import NodeCard from "../sections/nodes/NodeCard.svelte";
  import { serverUsage } from "../sections/usage/usage.ts";
  import UsageCards from "../sections/usage/UsageCards.svelte";
  import PhoneHead from "./PhoneHead.svelte";
  import PhoneMore from "./PhoneMore.svelte";
  import PhoneNav, { type PhonePlace } from "./PhoneNav.svelte";
  import TasksPage from "./TasksPage.svelte";

  /** The draft of the page on a phone: the new header, the bar at the bottom and the cards, with examples. */
  interface Props {
    tab?: TabName;
    more?: boolean;
    renaming?: boolean;
    offline?: boolean;
  }
  let { tab = "tasks", more = false, renaming = false, offline = false }: Props = $props();
  // svelte-ignore state_referenced_locally
  let [shown, sheet, name] = $state([tab, more, renaming ? "office" : null] as [TabName, boolean, string | null]);
  const closed = $state<Record<string, boolean>>({});

  const NAMES: Partial<Record<TabName, () => string>> = {
    tasks: () => T("Задачи", "Tasks"), usage: () => T("Расход", "Usage"), events: () => T("События", "Events"), nodes: () => T("Ноды", "Nodes"),
    audit: () => T("Журнал", "Audit log"), settings: () => T("Настройки", "Settings"),
  };
  const place = $derived<PhonePlace>(shown === "tasks" || shown === "events" ? shown : "more");
  function pick(to: PhonePlace): void {
    if (to === "more") sheet = true;
    else if (to !== "steps") shown = to;
  }
  const details = (row: { details?: unknown }): string => (row.details == null ? "" : typeof row.details === "string" ? row.details : JSON.stringify(row.details));
  const nothing = () => undefined;
</script>

<div class="page">
  <PhoneHead title={NAMES[shown]!()} selection={shown === "tasks" ? T("Все проекты", "All projects") : undefined} />
  <main>
    {#if shown === "tasks"}<SectionStory Section={TasksPage} mode="server" />
    {:else if shown === "events"}<SectionStory Section={EventsPage} mode="server" tab="events" />
    {:else if shown === "usage"}
      <UsageCards usage={serverUsage(fixture("board", "server"), "name")} isOpen={(key) => !closed[key]} ontoggle={(key) => (closed[key] = !closed[key])} />
    {:else if shown === "nodes"}
      <div class="list">
        {#each nodes().nodes as node, index (node.id)}
          {#if index}<NodeCard {node} onrename={nothing} onrevoke={nothing} onsave={nothing} oncancel={nothing} />
          {:else}<NodeCard {node} bind:name onrename={() => (name = "office")} onrevoke={nothing} onsave={() => (name = null)} oncancel={() => (name = null)} />{/if}
        {/each}
      </div>
    {:else if shown === "audit"}<AuditList rows={audit().rows} {details} />{/if}
  </main>
  <PhoneNav {place} waiting={3} onpick={pick} />
</div>
{#if sheet}
  <PhoneMore pages={(["usage", "nodes", "audit", "settings"] as const).map((tab) => ({ tab, label: NAMES[tab]!() }))} current={shown} bad={offline}
    status={offline ? T("сервер не отвечает · данные на 13:05", "the server does not respond · data as of 13:05") : T("сервер aiflow: нод 2, проектов 7", "aiflow server: 2 nodes, 7 projects")}
    onpage={(tab) => { shown = tab; sheet = false; }} oninstall={nothing} onlogout={nothing} onclose={() => (sheet = false)} />
{/if}

<style>
  .page { display: flex; flex-direction: column; height: 100dvh; background: var(--surface); }
  main { flex: 1; min-height: 0; overflow: auto; padding: 12px 12px 24px; background: var(--bg); }
  .list { display: flex; flex-direction: column; gap: 10px; }
</style>
