<script lang="ts">
  import { T } from "../../../lib/lang.svelte.ts";
  import type { Tool } from "../types.ts";
  import AgentCli from "./AgentCli.svelte";
  import type { CliChoice } from "./agentCli.ts";
  import type { PluginAgent, PluginCheck } from "./types.ts";

  /** What the agents of a plugin do and may do, and the checks of their work: the same in the row and in the window of the consent. */
  interface Props {
    agents?: PluginAgent[];
    checks?: PluginCheck[];
    /** In the row the words are smaller. */
    small?: boolean;
    /** Only in the row: what each agent runs on, and the change of it. */
    clis?: { tools: Tool[] | null; error: string; onchange: (agent: string, value: CliChoice | null) => Promise<string | void> | void };
  }
  let { agents = [], checks = [], small = false, clis }: Props = $props();
</script>

{#snippet fresh()}<span class="mark warn">{T("новое", "new")}</span>{/snippet}

{#if agents.length}
  <div class={{ small }}>
    <h3>{T("Агенты", "Agents")}</h3>
    <ul>
      {#each agents as { name, title, description, access, shared, foreign_tools, added, runs_on, chosen } (name)}
        <li>
          <b>{title}</b>: {description}
          <div>
            <span class={["mark", { warn: access === "write" }]}>{access === "write" ? T("может писать и запускать программы", "can write and run programs") : T("только читает", "only reads")}</span>{#if added?.access}{@render fresh()}{/if}
            {#if shared}<span class="mark">{T("могут запускать другие плагины", "other plugins may start it")}</span>{/if}
          </div>
          {#if foreign_tools.length}
            <div>{T("берёт инструменты других плагинов: ", "uses tools of other plugins: ")}{#each foreign_tools as tool, index (tool)}{index ? ", " : ""}{tool}{#if added?.foreign_tools.includes(tool)}{@render fresh()}{/if}{/each}</div>
          {/if}
          {#if clis && runs_on}
            <div class="cli"><AgentCli {title} level={access} runsOn={runs_on} {chosen} tools={clis.tools} toolsError={clis.error} onchange={(value) => clis.onchange(name, value)} /></div>
          {/if}
        </li>
      {/each}
    </ul>
  </div>
{/if}
{#if checks.length}
  <div class={{ small }}>
    <h3>{T("Проверки", "Checks")}</h3>
    <ul>{#each checks as { name, description } (name)}<li><b>{name}</b>: {description}</li>{/each}</ul>
  </div>
{/if}

<style>
  h3 { margin: 0 0 6px; font-size: 13px; font-weight: 600; }
  ul { margin: 0; padding-left: 18px; font-size: 13.5px; line-height: 1.6; color: var(--ink-2); }
  li { overflow-wrap: anywhere; }
  b { font-weight: 600; }
  .mark { margin-right: 8px; font-size: 11px; font-weight: 600; color: var(--muted); background: var(--line); border-radius: 4px; padding: 1px 6px; }
  .warn { color: var(--st-warn); background: var(--tl-warn-bg); }
  li div + div .mark { margin: 0 0 0 6px; }
  .cli { margin: 2px 0 8px; }
  .small h3 { margin-bottom: 2px; font-size: 12.5px; color: var(--ink-2); }
  .small ul { font-size: 12.5px; color: var(--muted); }
</style>
