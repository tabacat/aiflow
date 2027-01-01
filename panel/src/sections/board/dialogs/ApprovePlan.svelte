<script lang="ts">
  import { untrack } from "svelte";
  import { SvelteSet } from "svelte/reactivity";
  import Checkbox from "../../../kit/Checkbox.svelte";
  import Dialog from "../../../kit/Dialog.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import { commaList } from "../model/tasks.ts";
  import Labelled from "./Labelled.svelte";

  interface Props {
    id: string;
    suggested: string[];
    allowed?: string[];
    onclose: () => void;
    onsubmit?: (paths: string[]) => void | string | Promise<void | string>;
  }

  /** Approving a plan together with the protected paths it requested for the worker. */
  let { id, suggested, allowed = [], onclose, onsubmit }: Props = $props();
  const chosen = new SvelteSet(untrack(() => suggested));
  let more = $state("");

  function submit(): void | string | Promise<void | string> {
    const paths = [...suggested.filter((path) => chosen.has(path)), ...commaList(more)];
    return onsubmit?.(paths);
  }
</script>

<Dialog title={T(`Одобрить план ${id}`, `Approve plan for ${id}`)} submit={T("Одобрить план", "Approve plan")} {onclose} onsubmit={submit}>
  <p class="why">{T("План затрагивает защищённые пути — они понадобятся воркеру при реализации. Отметьте пути, которые нужно разрешить для этой задачи вместе с одобрением плана.", "The plan touches protected paths that the worker will need during implementation. Tick the paths to allow for this task together with approving the plan.")}</p>
  {#if suggested.length}
    <div class="paths">
      {#each suggested as path (path)}
        <Checkbox bind:checked={() => chosen.has(path), (on) => void (on ? chosen.add(path) : chosen.delete(path))}><code>{path}</code></Checkbox>
      {/each}
    </div>
  {/if}
  <Labelled label={suggested.length ? T("Другие пути", "Other paths") : T("Пути", "Paths")}>
    <input bind:value={more} spellcheck="false" placeholder={T("glob от корня репозитория, через запятую", "globs from the repository root, comma-separated")} />
  </Labelled>
  {#if allowed.length}
    <p class="hint">{T("Уже разрешено: ", "Already allowed: ")}{#each allowed as path, index (path)}{index ? ", " : ""}<code>{path}</code>{/each}</p>
  {/if}
</Dialog>

<style>
  .paths { display: flex; flex-direction: column; gap: 6px; max-height: 280px; overflow-y: auto; }
  .paths code { font-size: 12.5px; line-height: normal; overflow-wrap: anywhere; }
  .why, .hint { font-size: 13px; }
  .hint { color: var(--muted); }
</style>
