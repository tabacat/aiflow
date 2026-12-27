<script lang="ts">
  import { fullTime } from "../../lib/format.ts";
  import type { AuditRow } from "./types.ts";

  /** The audit log on a phone, in place of the table. `details` gives the text of a row. */
  let { rows, details }: { rows: AuditRow[]; details: (row: AuditRow) => string } = $props();
</script>

<ol>
  {#each rows as row, index (index)}
    {const more = $derived(details(row))}
    <li>
      <b>{row.action}</b>
      <span>{fullTime(row.at) || row.at}</span>
      <span>{row.actor} · <span class="mono">{row.ip}</span></span>
      {#if more}<span class="mono details">{more}</span>{/if}
    </li>
  {/each}
</ol>

<style>
  ol { list-style: none; margin: 0; padding: 2px 0; background: var(--surface); border-radius: 12px; }
  li { display: flex; flex-direction: column; gap: 2px; padding: 10px 16px; font-size: 13px; color: var(--muted); }
  li + li { border-top: 1px solid var(--line); }
  b { font-size: 14px; font-weight: 600; color: var(--ink); overflow-wrap: anywhere; }
  .mono { font-family: var(--mono); font-size: 12px; }
  .details { margin-top: 2px; color: var(--ink-2); overflow-wrap: anywhere; }
</style>
