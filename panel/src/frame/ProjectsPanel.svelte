<script lang="ts">
  import Button from "../kit/Button.svelte";
  import Icon from "../kit/Icon.svelte";
  import Waiting from "../kit/Waiting.svelte";
  import { isSilent } from "../lib/api.ts";
  import { T } from "../lib/lang.svelte.ts";
  import { getPanel } from "../lib/panel.svelte.ts";
  import type { ProjectSort } from "../lib/ui.svelte.ts";
  import { openAddProject, openLegend, ProjectList } from "../sections/board/index.ts";
  import { openCoordinator } from "../sections/console/index.ts";
  import { holdsOf, LimitHolds, LimitsCard, type ShownHold } from "../sections/limits/index.ts";
  import { waitingTexts } from "./texts.ts";

  /**
   * The panel "Projects" of the dock, which draws its title. `onpick`: the user has chosen what the board shows, or what is not in the list and
   * would open under it.
   */
  let { onpick }: { onpick?: () => void } = $props();
  const panel = getPanel();
  const { api, store, ui, server } = panel;
  const add = $derived(T("Добавить проект", "Add project"));
  const legend = $derived(T("Что значат индикаторы", "What the indicators mean"));

  /** → why it did not work. The new state is loaded before the button is free again. */
  async function allowLimit({ provider, windows, project }: ShownHold): Promise<string | null> {
    try {
      const { limits } = await api.action({ action: "allow_limit", provider, windows: windows.map(({ id }) => id), ...(project && { project }) });
      const { state } = store;
      // The next snapshot of the computer comes later than its answer.
      if (state?.node_limits && limits) store.state = { ...state, node_limits: state.node_limits.map((told) => (told.project === project ? { ...told, limits } : told)) };
      else await store.load();
    } catch (error) {
      if (!isSilent(error)) return T("Не получилось: ", "Failed: ") + (error as Error).message;
    }
    return null;
  }
</script>

<div class="top">
  {#if !server}
    <Button class={["coordinator", ui.coordinator && "on"]} aria-pressed={ui.coordinator} onclick={() => { onpick?.(); openCoordinator(panel); }}
      title={T("Чат координатора: общие задачи aiflow — поставить задачи, спросить о состоянии очереди", "Coordinator chat: aiflow-wide tasks — queue tasks, ask about the queue")}>
      <Icon name="chat" />{T("Координатор", "Coordinator")}
    </Button>
  {/if}
  <Button class="help" aria-haspopup="dialog" title={legend} aria-label={legend} onclick={() => openLegend(panel)}>?</Button>
</div>
<div class={["scroll", { offline: store.trouble }]}>
  <div class="head" data-drop-leave>
    <select value={ui.projectSort} onchange={(event) => ui.sortProjectsBy(event.currentTarget.value as ProjectSort)} aria-label={T("Порядок проектов", "Project order")}
      title={T("Порядок проектов в списке, на доске и в расходе токенов", "Order of projects in the list, on the board and in token usage")}>
      <option value="name">{T("по алфавиту", "A–Z")}</option>
      <option value="status">{T("по обновлению", "Last update")}</option>
      <option value="newest">{T("по новой задаче", "Newest task")}</option>
    </select>
    {#if store.state?.service && !server}
      <Button class="add" aria-label={add} onclick={() => openAddProject(panel)}
        title={T("Добавить проект: указать папку с репозиторием", "Add a project: choose the folder of its repository")}><Icon name="plus" size={14} /></Button>
    {/if}
  </div>
  {#if store.state}
    <ProjectList {onpick} />
  {:else}
    <Waiting small failed={!!store.trouble} title={waitingTexts(server, !!store.trouble).title} />
  {/if}
</div>
<div class="limits"><LimitHolds holds={holdsOf(store.state)} allow={allowLimit} /><LimitsCard /></div>

<style>
  .offline { opacity: .6; }
  .top { flex: none; display: flex; align-items: center; gap: 8px; padding: 12px 12px 10px; border-bottom: 1px solid var(--line); }
  .top :global(.coordinator) { flex: 1; max-width: 360px; gap: 7px; padding: 0 12px; }
  .top :global(.on), .top :global(.on:hover) { background: var(--ink); color: var(--surface); border-color: var(--ink); }
  .top :global(.help) { flex: none; width: 34px; margin-left: auto; padding: 0; border-radius: 50%; font-size: 15px; font-weight: 650; }
  .scroll { flex: 1; min-height: 0; overflow: hidden auto; padding: 12px 10px 20px; line-height: normal; display: flex; flex-direction: column; gap: 4px; }
  .head { display: flex; align-items: center; gap: 8px; padding: 0 6px 8px; }
  .head :global(.add) { flex: none; width: 26px; min-height: 26px; margin-left: auto; padding: 0; border-radius: 6px; }
  select { width: 150px; padding: 3px 6px; border-radius: 6px; font-size: 12px; color: var(--ink-2); }
  .limits { flex: none; line-height: normal; }
  /* A low panel scrolls as a whole: its top and the limits would leave no place for the list. */
  @container dock (max-height: 400px) { .scroll { flex: none; overflow: visible; } }
  :global([data-phone]) .top :global(.help) { width: var(--tap); }
  :global([data-phone]) .head :global(.add) { width: var(--tap); }
  :global([data-phone]) select { width: 200px; }
</style>
