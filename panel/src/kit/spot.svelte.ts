// Which section (and optional group inside it) the reader is at: the menu marks them as the page scrolls.

/** A section or a group at the top of the container is a little below its edge. */
const TOP = 24;

/** No section: the beginning of the container. No group: the beginning of the section. */
export interface Place {
  section?: string;
  group?: string;
}

export class Spot {
  place = $state.raw<Place>({});
  /** A picked place stays the current one until the reader scrolls: a short last section cannot reach the top. */
  #held = false;

  pick(section: string, group?: string): void {
    this.place = { section, group };
    this.#held = true;
  }

  /** The next scroll marks the place again. */
  readonly release = (): void => void (this.#held = false);

  /** Watches the scrolled box itself; its sections have `data-section`, the groups in them `data-group`. */
  readonly watch = (body: HTMLElement): (() => void) => this.#observe(body, body, body);

  /** Watches the nearest scrollable ancestor of `scope` (or `window` when none), querying only inside `scope`. */
  readonly watchParent = (scope: HTMLElement): (() => void) => {
    const box = scrollParent(scope);
    if (!this.#held) this.place = scrollTopOf(box) > 0 ? placeAt(box, scope) : {};
    return this.#observe(box ?? window, scope, box);
  };

  #observe(target: EventTarget, scope: HTMLElement, box: HTMLElement | null): () => void {
    const scrolled = () => {
      if (!this.#held) this.place = placeAt(box, scope);
    };
    // The scroll of a press sends the same `scroll` events as the reader, but none of these.
    const own = ["wheel", "touchmove", "pointerdown", "keydown"];
    target.addEventListener("scroll", scrolled, { passive: true });
    for (const name of own) target.addEventListener(name, this.release, { passive: true });
    return () => {
      target.removeEventListener("scroll", scrolled);
      for (const name of own) target.removeEventListener(name, this.release);
    };
  }
}

/** Finds the nearest vertically scrollable ancestor, or `null` when the viewport (`window`) scrolls. */
function scrollParent(node: HTMLElement): HTMLElement | null {
  for (let parent = node.parentElement; parent && parent !== document.documentElement && parent !== document.body; parent = parent.parentElement) {
    const overflow = getComputedStyle(parent).overflowY;
    if (overflow === "auto" || overflow === "scroll" || overflow === "overlay") return parent;
  }
  return null;
}

function scrollTopOf(box: HTMLElement | null): number {
  return box ? box.scrollTop : document.documentElement.scrollTop || window.scrollY;
}

/** How far below the top of the scroll container a title counts as reached (respects CSS `scroll-margin-top`). */
function margin(one: HTMLElement): number {
  const scrollMargin = parseFloat(getComputedStyle(one).scrollMarginTop);
  return Number.isFinite(scrollMargin) ? Math.max(TOP, scrollMargin + 8) : TOP;
}

/** The last title above the reading line. The line is at the top, and on the last screen it goes down to the bottom: so each place has its turn. */
function placeAt(box: HTMLElement | null, scope: HTMLElement): Place {
  const scroller = box ?? document.documentElement;
  const height = box ? box.clientHeight : scroller.clientHeight || window.innerHeight;
  const top = scrollTopOf(box);
  const origin = box ? box.getBoundingClientRect().top : 0;
  const rest = Math.max(0, scroller.scrollHeight - height);
  const last = Math.min(rest, height);
  const down = last > 0 ? 1 - Math.min(1, Math.max(0, rest - top) / last) : 0;
  const line = origin + down * height;
  const found = [...scope.querySelectorAll<HTMLElement>("[data-section], [data-group]")].findLast((one) => one.getBoundingClientRect().top <= line + margin(one));
  return { section: found?.closest<HTMLElement>("[data-section]")?.dataset.section, group: found?.dataset.group };
}
