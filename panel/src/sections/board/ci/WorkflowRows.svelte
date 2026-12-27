<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import type { WorkflowRow } from "../model/workflows.ts";
  import CheckIcon from "./CheckIcon.svelte";
  import RunForm from "./RunForm.svelte";

  /** The workflows of the base branch. The ones with a manual start have a button, and it opens their form under the row, one at a time. */
  interface Props {
    rows: WorkflowRow[];
    branch: string;
    /** The file of the workflow with the open form. */
    open?: string | null;
    busy?: boolean;
    error?: string;
    onopen: (path: string | null) => void;
    onrun: (path: string, inputs: Record<string, string>) => void;
  }
  let { rows, branch, open = null, busy = false, error = "", onopen, onrun }: Props = $props();
</script>

<div class="list">
  {#each rows as row, index (row.manual?.path ?? `${index}:${row.name}`)}
    {const { manual } = $derived(row)}
    {const shown = $derived(!!manual && open === manual.path)}
    <div class="row">
      {#if row.bucket}<CheckIcon bucket={row.bucket} />{:else}<i class="none"></i>{/if}
      <span>
        <span class="name" title={row.name}>{#if row.url}<a href={row.url} target="_blank" rel="noopener">{row.name}</a>{:else}{row.name}{/if}</span>
        <span class="note">{row.note || (row.bucket ? "" : T("нет недавних запусков", "no recent runs"))}</span>
      </span>
      <span class="status">
        {row.status}
        {#if manual}
          <Button size="s" aria-expanded={shown} disabled={busy} aria-label={T(`Запустить ${row.name}`, `Run ${row.name}`)} onclick={() => onopen(shown ? null : manual.path)}>{T("Запустить…", "Run…")}</Button>
        {/if}
      </span>
    </div>
    {#if manual && shown}
      <RunForm workflow={manual} {branch} {busy} {error} onrun={(inputs) => onrun(manual.path, inputs)} oncancel={() => onopen(null)} />
    {/if}
  {/each}
</div>

<style>
  .list { padding: 4px 0; max-height: 440px; overflow-y: auto; }
  .row { display: grid; grid-template-columns: 16px minmax(0, 1fr) auto; gap: 8px; align-items: center; min-height: 40px; padding: 5px 14px; }
  .none { justify-self: center; width: 8px; height: 8px; border-radius: 4px; background: var(--track); }
  .name { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .note { display: block; font-size: 11.5px; color: var(--muted); line-height: 1.4; }
  .status { display: flex; align-items: center; gap: 8px; font-size: 11.5px; color: var(--muted); white-space: nowrap; }
  :global([data-phone]) .list { flex: 0 1 auto; min-height: 0; }
  :global([data-phone]) .name { white-space: normal; overflow-wrap: anywhere; }
</style>
