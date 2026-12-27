// The "back" of a phone, the button or the gesture, closes the top layer of the page: a menu, a window, a chat, the steps.
import { untrack } from "svelte";
import type { Attachment } from "svelte/attachments";
import { isPhone } from "../lib/phone.svelte.ts";

/** Not in every browser and not in the types of TypeScript yet. */
interface CloseWatcher extends EventTarget {
  destroy: () => void;
}
declare global {
  interface Window {
    CloseWatcher?: new () => CloseWatcher;
  }
}

/** What is open, the last one is on top. */
let layers: { close: () => void }[] = [];
let watcher: CloseWatcher | null = null;

/**
 * One watcher for all the layers. One of its own for each would be closed together with others: the browser puts watchers that no press of the
 * user stands behind into one group. It is used up by one "back", so the next one comes at once: a window can ask a question and stay.
 */
function follow(): void {
  if (!layers.length) {
    watcher?.destroy();
    watcher = null;
  } else if (!watcher && window.CloseWatcher && untrack(isPhone)) { // else another width would open the window once more
    const next = (watcher = new window.CloseWatcher());
    next.addEventListener("close", () => {
      if (watcher !== next) return;
      watcher = null;
      const top = layers.at(-1);
      follow();
      top?.close();
    });
  }
}

/** The layer is open until the returned function is called. */
export function addLayer(close: () => void): () => void {
  const layer = { close };
  layers.push(layer);
  follow();
  return () => {
    layers = layers.filter((other) => other !== layer);
    follow();
  };
}

/** `{@attach back(close)}`: the element is a layer while it is in the page. */
export const back = (close: () => void): Attachment => () => addLayer(close);
