<script lang="ts">
  import { back } from "../../kit/back.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import { getConsoles } from "./consoles.svelte.ts";
  import Dot from "./Dot.svelte";
  import { headRole, tabInfo, tabName } from "./info.ts";
  import SessionPicker from "./SessionPicker.svelte";
  import TabBody from "./TabBody.svelte";
  import type { Tab } from "./tab.svelte.ts";

  /**
   * One chat over the whole page of a phone: its own short header in place of the bars of the dock. It stands in the place of the drawer.
   * `onleave`: to the board. `onback`: the "back" of the phone, one step.
   */
  let { tab, onleave, onback }: { tab: Tab; onleave: () => void; onback: () => void } = $props();
  const consoles = getConsoles(getPanel());
  const info = $derived(tabInfo(tab));
</script>

<section class="screen" aria-label={tabName(tab)} data-console data-drawer {@attach back(() => onback())}>
  <header>
    <button type="button" class="back" onclick={onleave} aria-label={T("Назад к доске", "Back to the board")}>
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
  <div class={["place", { chat: tab.kind === "chat" }]}><TabBody {tab} shown /></div>
</section>

<style>
  /* `dvh`: the height without the bars of the browser and without the keyboard where the browser takes it off the page. Over the bar of the page. */
  .screen {
    position: fixed; inset: 0; z-index: 33; height: 100dvh; display: flex; flex-direction: column; background: var(--surface); color: var(--ink);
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
  .state { flex: none; font-weight: 600; }
  .run { color: var(--w-run); }
  .wait { color: var(--w-wait); }
  .fail { color: var(--w-fail); }
  .fresh { flex: none; min-height: 36px; padding: 0 10px; border: 1px solid var(--line-strong); border-radius: 8px; font-size: 13px; }
  .fresh:disabled { opacity: .45; }
  .place { position: relative; flex: 1; min-height: 0; overflow: hidden; }
  /* A task without a session yet has the words of a terminal: see ConsolePanel. */
  .place { background: var(--term-bg); color: var(--term-ink); }
  .chat { background: var(--surface); color: var(--ink); }
</style>
