<script lang="ts">
  import Icon from "../kit/Icon.svelte";
  import { T } from "../lib/lang.svelte.ts";

  /** The header of the page on a phone: the name of the page and, on the board, which projects it shows. */
  interface Props {
    title: string;
    /** The selected project or group; without it the page has no choice of projects. */
    selection?: string | undefined;
    onselection?: () => void;
  }
  let { title, selection, onselection }: Props = $props();
</script>

<header>
  <h1>{title}</h1>
  {#if selection !== undefined}
    <button type="button" aria-haspopup="dialog" aria-label={T(`Проекты: ${selection}`, `Projects: ${selection}`)} onclick={onselection}>
      <span>{selection}</span><i><Icon name="chevron" size={12} /></i>
    </button>
  {/if}
</header>

<style>
  header {
    position: relative; z-index: 30; flex: none; display: flex; align-items: center; justify-content: space-between; gap: 12px; min-height: 52px; padding: 4px 8px 4px 16px;
    background: var(--surface); border-bottom: 1px solid var(--rule);
  }
  h1 { flex: none; max-width: 100%; margin: 0; font-size: 18px; font-weight: 700; line-height: 1.2; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  button {
    display: inline-flex; align-items: center; gap: 8px; min-width: 0; min-height: 44px; padding: 0 10px; border: 0; border-radius: 10px; background: transparent;
    color: var(--ink-2); font: inherit; font-size: 14px; font-weight: 500; line-height: 1.2; cursor: pointer;
  }
  button:active { background: var(--surface-2); }
  span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  i { flex: none; transform: rotate(90deg); }
</style>
