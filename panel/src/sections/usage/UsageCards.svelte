<script lang="ts">
  import Icon from "../../kit/Icon.svelte";
  import { cacheHit, money, number, shortModel } from "../../lib/format.ts";
  import { pl, plRu, T } from "../../lib/lang.svelte.ts";
  import type { Usage } from "../../lib/types.ts";
  import { longTokens, type ModelRow, type ServerUsage } from "./usage.ts";

  /** The token usage on a phone, in place of the table: the same numbers, the price first. */
  let { usage, isOpen, ontoggle }: { usage: ServerUsage; isOpen: (key: string) => boolean; ontoggle: (key: string) => void } = $props();
  const count = (tasks: number) => T(`${tasks} ${plRu(tasks, "задача", "задачи", "задач")}`, `${tasks} ${pl(tasks, "task", "tasks")}`);
</script>

{#snippet numbers(usage: Usage)}
  <span class="numbers">
    {#if usage.cycles}<span>{T("циклы", "cycles")} {number(usage.cycles)}</span>{/if}
    <span>{T("вход", "input")} {longTokens(usage.input)}</span>
    <span>{T("выход", "output")} {longTokens(usage.output)}</span>
    <span>{T("кэш", "cache")} {cacheHit(usage)}: {T("чтение", "read")} {longTokens(usage.cache_read)}, {T("запись", "write")} {longTokens(usage.cache_write)}</span>
  </span>
{/snippet}

{#snippet models(name: string, rows: ModelRow[])}
  {#if rows.length}
    <li>
      <span class="name">{name}</span>
      {#each rows as { model, usage } (model)}
        <span class="line"><span class="model">{shortModel(model)}</span><b>{money(usage.cost)}</b></span>
        {@render numbers(usage)}
      {/each}
    </li>
  {/if}
{/snippet}

<div class="cards">
  {#if usage.total}
    <section class="card">
      <div class="head"><h3>{T("Всего", "Total")}</h3><b>{money(usage.total.cost)}</b></div>
      <div class="sum">{@render numbers(usage.total)}</div>
      <ul>{@render models(T("по моделям", "by model"), usage.byModel)}</ul>
    </section>
  {/if}
  {#each usage.projects as project (project.key)}
    {const open = $derived(isOpen(project.key))}
    <section class="card">
      <button type="button" class="head" aria-expanded={open} onclick={() => ontoggle(project.key)}>
        <i class={{ open }}><Icon name="chevron" size={12} /></i><span class="title">{project.name}<small>{count(project.tasks.length)}</small></span><b>{money(project.total.cost)}</b>
      </button>
      <div class="sum">{@render numbers(project.total)}</div>
      {#if open}
        <ul>
          {@render models(T("по моделям", "by model"), project.byModel)}
          {@render models(T("координатор (чат «Дать задачу»)", "coordinator (“Give a task” chat)"), project.coordinator)}
          {#each project.tasks as task (task.id)}{@render models(task.id, task.rows)}{/each}
        </ul>
      {/if}
    </section>
  {/each}
</div>

<style>
  .cards { display: flex; flex-direction: column; gap: 10px; }
  .card { background: var(--surface); border-radius: 12px; overflow: hidden; }
  .head { width: 100%; display: flex; align-items: center; gap: 10px; min-height: 48px; padding: 8px 16px 4px; border: 0; background: none; color: var(--ink); font: inherit; font-size: 15px; text-align: left; }
  button { cursor: pointer; }
  h3, .title { flex: 1; min-width: 0; margin: 0; font-size: 15px; font-weight: 650; line-height: 1.3; overflow-wrap: anywhere; }
  small { display: block; font-size: 12.5px; font-weight: 400; color: var(--muted); }
  b { flex: none; font-weight: 650; font-variant-numeric: tabular-nums; }
  i { flex: none; transition: transform .15s; }
  i.open { transform: rotate(90deg); }
  .sum { padding: 0 16px 12px; }
  ul { list-style: none; margin: 0; padding: 0; }
  li { display: flex; flex-direction: column; gap: 2px; padding: 9px 16px; border-top: 1px solid var(--line); font-size: 13.5px; }
  .name { font-weight: 600; overflow-wrap: anywhere; }
  .line { display: flex; gap: 10px; justify-content: space-between; }
  .line b { font-weight: 600; }
  .model { min-width: 0; color: var(--ink-2); overflow-wrap: anywhere; }
  .numbers { display: flex; flex-wrap: wrap; gap: 0 12px; font-size: 12.5px; color: var(--muted); font-variant-numeric: tabular-nums; }
</style>
