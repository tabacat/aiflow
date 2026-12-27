<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import Dialog from "../../../kit/Dialog.svelte";
  import { T } from "../../../lib/lang.svelte.ts";

  /** The end of the log of a plugin, from its last line. */
  let { name, text, onrefresh, onclose }: { name: string; text: string; onrefresh: () => void; onclose: () => void } = $props();
  let place = $state<HTMLElement>();
  $effect(() => {
    if (text && place) place.scrollTop = place.scrollHeight;
  });
</script>

<Dialog title={T(`Журнал ${name}`, `Log of ${name}`)} width={860} {onclose}>
  {#if text}
    <!-- svelte-ignore a11y_no_noninteractive_tabindex -- the keyboard has to scroll it -->
    <pre bind:this={place} tabindex="0">{text}</pre>
  {:else}
    <p>{T("Плагин ещё ничего не написал.", "The plugin has written nothing yet.")}</p>
  {/if}
  <div><Button size="s" onclick={onrefresh}>{T("Обновить", "Refresh")}</Button></div>
</Dialog>

<style>
  pre {
    margin: 0; max-height: 55vh; overflow: auto; padding: 10px 12px; border-radius: 8px; background: var(--surface-2); color: var(--ink-2);
    font-family: var(--mono); font-size: 12px; line-height: 1.5; white-space: pre-wrap; overflow-wrap: anywhere;
  }
</style>
