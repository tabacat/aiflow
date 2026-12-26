<script lang="ts">
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import { getConsoles } from "./consoles.svelte.ts";
  import Dot from "./Dot.svelte";
  import { headRole, tabInfo, tabName } from "./info.ts";
  import SessionPicker from "./SessionPicker.svelte";
  import TabBody from "./TabBody.svelte";
  import type { Tab } from "./tab.svelte.ts";

  /** One chat over the whole page of a phone: its own short header in place of the bars of the dock. `onback`: to the board. */
  let { tab, onback }: { tab: Tab; onback: () => void } = $props();
  const consoles = getConsoles(getPanel());
  const info = $derived(tabInfo(tab));
</script>

<section class="screen" aria-label={tabName(tab)} data-console>
  <header>
    <button type="button" class="back" onclick={onback} aria-label={T("Назад к доске", "Back to the board")}>
      <svg viewBox="0 0 16 16" width="20" height="20" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 3L5 8l5 5" /></svg>
    </button>
    <div class="about">
      <span class="line"><Dot tone={info.tone} large /><b>{tabName(tab)}</b></span>
      <span class="line second"><SessionPicker {tab} role={headRole(tab, info)} onpick={(key) => consoles.openItem(tab.project, tab.task!, key)} />
        <span class={["state", info.tone]}>{info.word}</span></span>
    </div>
    {#if !tab.task}
      <button type="button" class="fresh" disabled={tab.busy || !!tab.chat?.running} onclick={() => consoles.startFresh(tab)}>{T("Новая сессия", "New session")}</button>
    {/if}
  </header>
  <div class="place"><TabBody {tab} shown /></div>
</section>

<style>
  /* `dvh`: the height without the bars of the browser and without the keyboard where the browser takes it off the page. */
  .screen {
    position: fixed; inset: 0; z-index: 31; height: 100dvh; display: flex; flex-direction: column; background: var(--surface); color: var(--ink);
    padding: env(safe-area-inset-top) env(safe-area-inset-right) env(safe-area-inset-bottom) env(safe-area-inset-left);
  }
  header { flex: none; display: flex; align-items: center; gap: 4px; min-height: 56px; padding: 4px 12px 4px 4px; border-bottom: 1px solid var(--line); }
  button { font: inherit; line-height: 1; color: var(--ink); background: transparent; cursor: pointer; }
  .back { flex: none; display: flex; align-items: center; justify-content: center; width: 44px; height: 44px; padding: 0; border: 0; border-radius: 10px; }
  .back:hover { background: var(--surface-2); }
  .about { flex: 1; min-width: 0; display: flex; flex-direction: column; }
  .line { display: flex; align-items: center; gap: 8px; min-width: 0; }
  b { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 15px; font-weight: 650; }
  .second { font-size: 12.5px; color: var(--muted); white-space: nowrap; }
  /* The button of the list starts under the name, and a long step gets shorter before the state does. */
  .second :global(.open) { margin-left: -8px; min-width: 0; overflow: hidden; }
  .second :global(:is(.count, .role)) { display: none; }
  .second :global(.label) { overflow: hidden; text-overflow: ellipsis; }
  .state { flex: none; font-weight: 600; }
  .run { color: var(--w-run); }
  .wait { color: var(--w-wait); }
  .fail { color: var(--w-fail); }
  .fresh { flex: none; min-height: 36px; padding: 0 10px; border: 1px solid var(--line-strong); border-radius: 8px; font-size: 13px; }
  .fresh:disabled { opacity: .45; }
  .place { position: relative; flex: 1; min-height: 0; overflow: hidden; }
  /* A finger needs more room than a pointer. Text under 16 px makes the browser of an iPhone zoom into the field. */
  .place :global(.box) { margin-inline: 8px; font-size: 16px; }
  .place :global(.square) { width: 40px; height: 40px; }
  .place :global(.hint) { visibility: hidden; }
  .place :global(.footer .sid) { display: none; }
</style>
