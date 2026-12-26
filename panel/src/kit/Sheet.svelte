<script lang="ts">
  import type { Snippet } from "svelte";
  import { T } from "../lib/lang.svelte.ts";
  import Button from "./Button.svelte";
  import Icon from "./Icon.svelte";
  import { modal } from "./modal.ts";

  /** A list or a panel that slides over the lower part of a phone screen. As a Dialog it is open while it is in the page. */
  let { title, onclose, children }: { title: string; onclose: () => void; children: Snippet } = $props();
  const id = $props.id();
</script>

<div class="scrim" {@attach modal(() => onclose())}>
  <div class="sheet" role="dialog" aria-modal="true" aria-labelledby={id}>
    <div class="head">
      <h2 {id}>{title}</h2>
      <Button variant="icon" class="sheet-close" aria-label={T("Закрыть", "Close")} onclick={onclose}><Icon name="close" /></Button>
    </div>
    <div class="body">{@render children()}</div>
  </div>
</div>

<style>
  .scrim { position: fixed; inset: 0; z-index: 70; display: flex; align-items: flex-end; background: var(--scrim); }
  .sheet {
    width: 100%; max-height: 85dvh; display: flex; flex-direction: column; background: var(--surface); border-radius: 16px 16px 0 0; box-shadow: var(--sh-dialog);
    padding-bottom: env(safe-area-inset-bottom);
  }
  .head { flex: none; display: flex; align-items: center; gap: 8px; min-height: 52px; padding: 4px 4px 4px 16px; border-bottom: 1px solid var(--line); }
  .head :global(.sheet-close) { width: 44px; height: 44px; }
  h2 { flex: 1; min-width: 0; margin: 0; font-size: 16px; font-weight: 650; }
  .body { flex: 1; min-height: 0; overflow-y: auto; overscroll-behavior: contain; }
</style>
