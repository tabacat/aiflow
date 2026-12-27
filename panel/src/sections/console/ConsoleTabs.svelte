<script lang="ts">
  import { bodyId, scrollSideways, titleId } from "../../kit/Dock.svelte";
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import { getConsoles } from "./consoles.svelte.ts";
  import Dot from "./Dot.svelte";
  import Glyph from "./Glyph.svelte";
  import { tabDot, tabInfo, tabName, tabSession, tabStep } from "./info.ts";
  import type { Tab } from "./tab.svelte.ts";

  /** The strip of "Tabs": the consoles without a place of their own in the dock, which moves them and opens their menu by the id of the panel. */
  interface Props {
    ongrab?: ((event: PointerEvent, id: string) => void) | undefined;
    onmenu?: ((event: MouseEvent & { currentTarget: HTMLElement }, id: string) => void) | undefined;
  }
  let { ongrab, onmenu }: Props = $props();
  const consoles = getConsoles(getPanel());
  const { inside: tabs, top } = $derived(consoles);
  let strip = $state<HTMLElement>();

  // A new tab or a newly shown one comes into view. Nothing else moves what the user has scrolled.
  $effect(() => {
    if (tabs.length && top) strip?.querySelector("[aria-selected=true]")?.scrollIntoView?.({ block: "nearest", inline: "nearest" });
  });

  const hint = (tab: Tab, role: string): string =>
    tab.taskData ? `${tab.taskData.title || tab.task} — ${[tabSession(tab), role].filter(Boolean).join(", ")}` : tabName(tab);
</script>

{#if top}
  <div class="strip" role="tablist" aria-label={T("Консоли", "Consoles")} bind:this={strip} {@attach scrollSideways}>
    {#each tabs as tab (tab.key)}
      {const info = $derived(tabInfo(tab))}
      {const name = $derived(tabName(tab))}
      {const step = $derived(tabStep(tab, info))}
      {const id = $derived(consoles.panelId(tab))}
      <span class={["tab", { on: top === tab }]} role="none" oncontextmenu={(event) => onmenu?.(event, id)}>
        <button type="button" class="name" role="tab" id={titleId(id)} data-key={tab.key} data-dock-inner={id} aria-selected={top === tab}
          aria-controls={bodyId(id)} title={hint(tab, info.role)} onclick={() => consoles.show(tab)} onpointerdown={(event) => ongrab?.(event, id)}>
          <Dot tone={tabDot(tab, info)} />
          {#if tab.pinned}<span class="pin" title={T("Закреплена", "Pinned")}><Glyph name="pin" /></span>{/if}
          <span class="label">{name}{#if step}{" "}<span class="after">{step}</span>{/if}</span>
        </button>
        <button type="button" class="cross" onclick={() => consoles.close(tab)} aria-label={T(`Закрыть консоль ${name}`, `Close console ${name}`)}
          title={T("Закрыть консоль (сессия продолжит работать)", "Close the console (the session keeps running)")}><Glyph name="close" /></button>
      </span>
    {/each}
  </div>
{/if}

<style>
  /* The look of the titles in kit/Dock.svelte. Tabs get narrower first; then the wheel scrolls the row. */
  .strip { display: flex; align-items: stretch; height: 36px; overflow: auto hidden; scrollbar-width: none; background: var(--tabs-bg); box-shadow: inset 0 -1px 0 var(--rule); user-select: none; }
  .tab { display: flex; align-items: center; flex: 0 1 auto; min-width: 96px; max-width: 220px; color: var(--ink-2); }
  .tab:hover { color: var(--ink); background: var(--ghost-hover); }
  .tab.on { background: var(--surface); color: var(--ink); box-shadow: var(--tab-right), var(--tab-top); }
  .tab + .tab.on { box-shadow: var(--tab-left), var(--tab-right), var(--tab-top); }
  button { font: inherit; line-height: 1; border: 0; background: transparent; color: inherit; cursor: pointer; display: inline-flex; align-items: center; }
  .name { flex: 1 1 auto; min-width: 0; height: 100%; padding: 0 4px 0 14px; gap: 7px; font-size: 13px; font-weight: 500; white-space: nowrap; }
  .name:focus-visible { outline-offset: -3px; }
  .name[aria-selected="true"] { font-weight: 600; }
  .label { min-width: 0; overflow: hidden; text-overflow: ellipsis; line-height: 1.45; }
  .after { color: var(--faint); font-weight: 400; }
  .pin { flex: none; display: inline-flex; margin-left: 6px; color: var(--faint); }
  .cross { flex: none; justify-content: center; width: 22px; height: 22px; margin-right: 4px; padding: 0; border-radius: 4px; color: var(--faint); }
  .cross:hover { background: var(--surface-2); color: var(--ink); }
  :global([data-phone]) .strip { height: 44px; }
  :global([data-phone]) .tab { min-width: 128px; }
  :global([data-phone]) .cross { width: var(--tap); height: var(--tap); margin-right: 0; }
</style>
