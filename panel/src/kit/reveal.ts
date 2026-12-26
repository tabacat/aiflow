import { prefersReducedMotion } from "svelte/motion";

/** Scrolls to a card, moves the focus to its heading (`tabindex="-1"`) and lights the card up for a moment. */
export function reveal(place: HTMLElement, heading: HTMLElement): void {
  const calm = prefersReducedMotion.current;
  // A second press starts the light again.
  for (const running of place.getAnimations()) running.cancel();
  place.scrollIntoView({ block: "start", behavior: calm ? "auto" : "smooth" });
  heading.focus({ preventScroll: true });
  // The light starts with the press and is still full when the smooth scroll arrives.
  const color = getComputedStyle(place).getPropertyValue("--serve-fill");
  place.animate([{ backgroundColor: color }, { backgroundColor: color, offset: calm ? 0.99 : 0.55, easing: "ease-out" }, {}], { duration: calm ? 1000 : 1600 });
}
