<script lang="ts">
  import { T } from "../../../lib/lang.svelte.ts";
  import { readUrl } from "../read-url.ts";

  /** A file that goes with the next message: a picture shows itself, any other file its name. */
  let { file, onremove, onopen }: { file: File; onremove: () => void; onopen?: ((src: string, name: string) => void) | undefined } = $props();
  let src = $state("");

  $effect(() => {
    if (!file.type.startsWith("image/")) return;
    let current = true;
    readUrl(file).then((url) => { if (current) src = url; }, () => undefined); // not read: the name stays, and sending says why
    return () => {
      current = false;
      src = "";
    };
  });
</script>

<span class={["file", src && "picture"]} title={file.name}>
  {#if src}
    {#if onopen}
      <button type="button" class="open" aria-label={T(`Открыть изображение: ${file.name}`, `Open image: ${file.name}`)} onclick={() => onopen(src, file.name)}>
        <img {src} alt={file.name} onerror={() => (src = "")} />
      </button>
    {:else}
      <img {src} alt={file.name} onerror={() => (src = "")} />
    {/if}
  {:else}
    {file.name}
  {/if}
  <button type="button" class="remove" aria-label={T("Убрать файл", "Remove the file")} onclick={onremove}>×</button>
</span>

<style>
  .file { display: inline-flex; align-items: center; gap: 4px; background: var(--surface-2); border-radius: 6px; padding: 2px 4px 2px 8px; font-size: 12px; }
  .picture { position: relative; padding: 0; border-radius: 8px; box-shadow: 0 0 0 1px var(--line); }
  .open { display: block; padding: 0; border: 0; border-radius: 8px; background: transparent; cursor: zoom-in; line-height: 0; }
  .open:focus-visible { outline: none; box-shadow: var(--ring); }
  img { display: block; height: 72px; min-width: 40px; max-width: 160px; object-fit: cover; border-radius: 8px; }
  .remove {
    width: 18px; height: 18px; padding: 0; border: 0; border-radius: 4px; font: inherit; line-height: 1; cursor: pointer; background: transparent;
    color: var(--muted);
  }
  .picture .remove { position: absolute; top: 4px; right: 4px; border-radius: 50%; background: var(--surface); color: var(--ink); box-shadow: 0 0 0 1px var(--line-strong); }
  :global([data-phone]) .file { max-width: 100%; overflow-wrap: anywhere; }
  :global([data-phone]) .remove { flex: none; width: var(--tap); height: var(--tap); font-size: 18px; }
  :global([data-phone]) img { min-width: 72px; }
</style>
