<script lang="ts">
  import Icon from "../kit/Icon.svelte";
  import Sheet from "../kit/Sheet.svelte";
  import { T } from "../lib/lang.svelte.ts";
  import type { TabName } from "../lib/ui.svelte.ts";
  import type { Status } from "./head.svelte.ts";

  /** The rest of the pages and what the header of a wide window has: the state of the connection, the installation, the way out. */
  interface Props {
    pages: { tab: TabName; label: string }[];
    current: TabName;
    status: Status | null;
    onpage: (tab: TabName) => void;
    /** Only while the browser offers the installation. */
    oninstall?: (() => void) | undefined;
    /** Only on the server. */
    onlogout?: (() => void) | undefined;
    onclose: () => void;
  }
  let { pages, current, status, onpage, oninstall, onlogout, onclose }: Props = $props();
</script>

<Sheet title={T("Ещё", "More")} {onclose}>
  <ul>
    {#each pages as { tab, label } (tab)}
      <li><button type="button" aria-current={tab === current ? "page" : undefined} onclick={() => onpage(tab)}><span>{label}</span><Icon name="chevron" size={12} /></button></li>
    {/each}
  </ul>
  {#if oninstall || onlogout}
    <ul>
      {#if oninstall}<li><button type="button" onclick={oninstall}>{T("Установить приложение", "Install app")}</button></li>{/if}
      {#if onlogout}<li><button type="button" class="out" onclick={onlogout}>{T("Выйти", "Log out")}</button></li>{/if}
    </ul>
  {/if}
  {#if status}<p class={{ bad: status.tone === "bad" }}>{status.text}</p>{/if}
</Sheet>

<style>
  ul { list-style: none; margin: 0; padding: 6px 8px; }
  ul + ul { border-top: 1px solid var(--line); }
  button {
    width: 100%; min-height: 48px; display: flex; align-items: center; gap: 12px; padding: 0 12px; border: 0; border-radius: 10px; background: transparent; color: var(--ink);
    font: inherit; font-size: 15px; line-height: 1.2; text-align: left; cursor: pointer;
  }
  button:active { background: var(--surface-2); }
  button[aria-current="page"] { background: var(--step); font-weight: 600; }
  span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
  button :global(svg) { color: var(--faint); }
  .out { color: var(--w-fail); }
  p { margin: 0; padding: 10px 20px 16px; border-top: 1px solid var(--line); font-size: 12.5px; color: var(--muted); }
  .bad { color: var(--w-fail); }
</style>
