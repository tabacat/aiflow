// The window and the "back" of a phone in a test: jsdom has neither a size of the screen nor `CloseWatcher`.
import { vi } from "vitest";

/** The width of the window. `vi.unstubAllGlobals` takes it back. */
export function resizeTo(width: number): void {
  vi.stubGlobal("innerWidth", width);
  window.dispatchEvent(new Event("resize"));
}

/** A touch screen (or a mouse) with these sides. */
export function deviceScreen(width: number, height: number, touch: boolean): void {
  vi.stubGlobal("screen", { width, height });
  vi.stubGlobal("matchMedia", (query: string) => ({
    matches: touch && query === "(pointer: coarse)", addEventListener: () => undefined, removeEventListener: () => undefined,
  }));
}

/** The browser has a "back" that closes things. The returned function presses it; false: the page has nothing to close and the browser goes back. */
export function backButton(): () => boolean {
  const open: Watcher[] = [];
  class Watcher extends EventTarget {
    constructor() {
      super();
      open.push(this);
    }
    destroy(): void {
      const at = open.indexOf(this);
      if (at >= 0) open.splice(at, 1);
    }
  }
  vi.stubGlobal("CloseWatcher", Watcher);
  return () => {
    const last = open.pop();
    last?.dispatchEvent(new Event("close"));
    return !!last;
  };
}
