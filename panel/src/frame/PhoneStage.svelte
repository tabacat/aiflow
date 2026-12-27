<script lang="ts">
  import { onMount, type ComponentProps } from "svelte";
  import type { TabName } from "../lib/ui.svelte.ts";
  import FrameStage from "./FrameStage.svelte";

  /** The page on a phone: the page `tab`, then the buttons that a story presses, by their text in both languages. */
  interface Props {
    tab?: TabName;
    press?: RegExp[];
    answers?: ComponentProps<typeof FrameStage>["answers"];
  }
  let { tab = "tasks", press = [], answers }: Props = $props();
  let box: HTMLElement;

  onMount(() => {
    const left = [...press];
    const timer = setInterval(() => {
      if (!left.length) return clearInterval(timer);
      const button = [...box.querySelectorAll("button")].find(({ textContent }) => left[0]!.test(textContent.trim()));
      if (!button) return; // its page still loads
      button.click();
      left.shift();
    }, 100);
    return () => clearInterval(timer);
  });
</script>

<div bind:this={box}><FrameStage fixture="board" {answers} prepare={(ui) => void (ui.tab = tab)} /></div>
