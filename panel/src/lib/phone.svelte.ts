// What a phone is. One answer for the structure of the page and for its styles.
import { innerWidth } from "svelte/reactivity/window";

/** A window below this width has the page of a phone. */
const PHONE = 640;
/** The shorter side of a touch screen: a phone that is turned stays a phone, a tablet is none. */
const SHORT_SIDE = 500;

/**
 * The size of the screen decides, not the height of the window: the keyboard makes the window of a tablet low. The width of the window changes
 * with every turn, so who reads this follows both.
 */
export function isPhone(): boolean {
  const width = innerWidth.current;
  if (width !== undefined && width < PHONE) return true;
  const side = Math.min(screen.width, screen.height);
  return side > 0 && side < SHORT_SIDE && matchMedia("(pointer: coarse)").matches;
}

/** Keeps `data-phone` on the root element, on which every style of a phone hangs. Call it while a component is made. */
export function markPhone(): void {
  $effect.pre(() => {
    document.documentElement.toggleAttribute("data-phone", isPhone());
  });
}
