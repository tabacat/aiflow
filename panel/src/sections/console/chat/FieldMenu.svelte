<script lang="ts" module>
  import type { ActiveFormats, FormatKind } from "./formatting.ts";
  export type { ActiveFormats, FormatKind };
  export type FieldAction =
    | "cut" | "copy" | "paste"
    | FormatKind
    | "undo" | "redo"
    | "pasteFile" | "pasteText"
    | "selectAll";

  export const NO_FORMATS: ActiveFormats = { bold: false, code: false, codeBlock: false, quote: false };

  const ICONS = {
    cut: [1.4, "M5.2 12.2a1.7 1.7 0 1 1-3.4 0 1.7 1.7 0 0 1 3.4 0zM14.2 12.2a1.7 1.7 0 1 1-3.4 0 1.7 1.7 0 0 1 3.4 0zM4.7 10.7L12 2.8M11.3 10.7L4 2.8"],
    copy: [1.4, "M5.5 5.5h7a1 1 0 0 1 1 1v7a1 1 0 0 1-1 1h-7a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1zM3.5 10.5H3a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1h7a1 1 0 0 1 1 1v.5"],
    paste: [1.4, "M5.8 3H4.5a1 1 0 0 0-1 1v9a1 1 0 0 0 1 1h7a1 1 0 0 0 1-1V4a1 1 0 0 0-1-1h-1.3M5.8 2h4.4v2H5.8z"],
    bold: [1.7, "M4.5 3h4.2a2.5 2.5 0 0 1 0 5H4.5zm0 5h4.8a2.5 2.5 0 0 1 0 5H4.5z"],
    code: [1.5, "M5.2 4.5L2 8l3.2 3.5M10.8 4.5L14 8l-3.2 3.5M9.2 3.5l-2.4 9"],
    codeBlock: [1.4, "M2.5 3.5a1 1 0 0 1 1-1h9a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-9a1 1 0 0 1-1-1zM5.6 6.2L4.1 8l1.5 1.8M10.4 6.2L11.9 8l-1.5 1.8M8.6 5.6l-1.2 4.8"],
    quote: [1.5, "M3 3.5v9M6.5 4.8h6.5M6.5 8h6.5M6.5 11.2h4.2"],
    undo: [1.4, "M3.5 6.5h6a3.5 3.5 0 1 1 0 7H6.5M6 4L3.5 6.5 6 9"],
    redo: [1.4, "M12.5 6.5h-6a3.5 3.5 0 1 0 0 7h3M10 4l2.5 2.5L10 9"],
    pasteFile: [1.4, "M4.5 2.5h5l3 3v8a1 1 0 0 1-1 1h-7a1 1 0 0 1-1-1v-10a1 1 0 0 1 1-1zM9.5 2.5v3h3M8 8v3.6M6.2 9.8h3.6"],
    pasteText: [1.4, "M5.8 3H4.5a1 1 0 0 0-1 1v9a1 1 0 0 0 1 1h7a1 1 0 0 0 1-1V4a1 1 0 0 0-1-1h-1.3M5.8 2h4.4v2H5.8zM5.8 7.6h4.4M5.8 10.4h3"],
    selectAll: [1.4, "M3 5V3.5a.5.5 0 0 1 .5-.5H5M11 3h1.5a.5.5 0 0 1 .5.5V5M13 11v1.5a.5.5 0 0 1-.5.5H11M5 13H3.5a.5.5 0 0 1-.5-.5V11M5.5 6.5h5M5.5 9.5h5"],
  } as const;
  type IconKey = keyof typeof ICONS;
</script>

<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { back } from "../../../kit/back.ts";
  import { tip } from "../../../kit/tip.ts";
  import { T } from "../../../lib/lang.svelte.ts";

  /**
   * WinUI-style context menu for chat text fields: a top command bar for clipboard and markdown formatting,
   * and a vertical command list for history, file/plain paste, and selection.
   */
  interface Props {
    x: number;
    y: number;
    hasSelection: boolean;
    hasText: boolean;
    canUndo: boolean;
    canRedo: boolean;
    /** Clipboard write API is available on this origin. */
    canCopy?: boolean;
    /** Clipboard read API is available on this origin. */
    canPaste?: boolean;
    /** The host field accepts file attachments (main chat composer with `chat.canAttach`). */
    canAttach?: boolean;
    active?: ActiveFormats;
    /** Move keyboard focus into the menu when mounted. */
    autofocus?: boolean;
    onaction: (action: FieldAction) => void;
    onclose: (restoreFocus: boolean) => void;
  }

  let {
    x,
    y,
    hasSelection,
    hasText,
    canUndo,
    canRedo,
    canCopy = true,
    canPaste = true,
    canAttach = false,
    active = NO_FORMATS,
    autofocus = true,
    onaction,
    onclose,
  }: Props = $props();

  const EDGE = 6;
  let place: HTMLElement;
  let bar: HTMLElement;
  let list: HTMLElement;
  let at = $state(untrack(() => ({ left: x, top: y })));

  interface BarButton {
    action: FieldAction;
    icon: IconKey;
    label: string;
    shortcut: string;
    disabled?: boolean;
    pressed?: boolean;
    note?: string;
  }
  type ListEntry =
    | { action: FieldAction; icon: IconKey; label: string; shortcut?: string; disabled?: boolean; note?: string }
    | "separator";

  const copyNote = $derived(canCopy ? "" : T("Буфер обмена недоступен на этом адресе", "Clipboard is not available on this address"));
  const pasteNote = $derived(canPaste ? "" : T("Буфер обмена недоступен на этом адресе", "Clipboard is not available on this address"));

  const clipboardButtons = $derived<BarButton[]>([
    { action: "cut", icon: "cut", label: T("Вырезать", "Cut"), shortcut: "Ctrl+X", disabled: !hasSelection || !canCopy, note: copyNote },
    { action: "copy", icon: "copy", label: T("Копировать", "Copy"), shortcut: "Ctrl+C", disabled: !hasSelection || !canCopy, note: copyNote },
    { action: "paste", icon: "paste", label: T("Вставить", "Paste"), shortcut: "Ctrl+V", disabled: !canPaste, note: pasteNote },
  ]);

  const formatButtons = $derived<BarButton[]>([
    { action: "bold", icon: "bold", label: T("Жирный", "Bold"), shortcut: "Ctrl+B", pressed: active.bold },
    { action: "code", icon: "code", label: T("Код", "Inline code"), shortcut: "Ctrl+E", pressed: active.code },
    { action: "codeBlock", icon: "codeBlock", label: T("Блок кода", "Code block"), shortcut: "Ctrl+Shift+E", pressed: active.codeBlock },
    { action: "quote", icon: "quote", label: T("Цитата", "Quote"), shortcut: "Ctrl+Shift+.", pressed: active.quote },
  ]);

  const listEntries = $derived<ListEntry[]>([
    { action: "undo", icon: "undo", label: T("Отменить", "Undo"), shortcut: "Ctrl+Z", disabled: !canUndo },
    { action: "redo", icon: "redo", label: T("Повторить", "Redo"), shortcut: "Ctrl+Y", disabled: !canRedo },
    ...(canAttach
      ? [
          "separator" as const,
          { action: "pasteFile" as const, icon: "pasteFile" as const, label: T("Вставить как файл", "Paste as file"), disabled: !canPaste, note: pasteNote },
          { action: "pasteText" as const, icon: "pasteText" as const, label: T("Вставить текстом", "Paste as text"), shortcut: "Ctrl+Shift+V", disabled: !canPaste, note: pasteNote },
        ]
      : []),
    "separator",
    { action: "selectAll", icon: "selectAll", label: T("Выделить всё", "Select all"), shortcut: "Ctrl+A", disabled: !hasText },
  ]);

  const enabledIn = (root: HTMLElement) => [...root.querySelectorAll<HTMLButtonElement>("button:not(:disabled)")];

  onMount(() => {
    const inside = (point: number, size: number, limit: number) => Math.max(EDGE, Math.min(point, limit - size - EDGE));
    at = { left: inside(x, place.offsetWidth, innerWidth), top: inside(y, place.offsetHeight, innerHeight) };
    if (autofocus) (enabledIn(bar)[0] ?? enabledIn(list)[0])?.focus();
  });

  const outside = (event: Event) => {
    if (!place.contains(event.target as Node)) onclose(false);
  };

  function run(action: FieldAction) {
    onclose(true);
    onaction(action);
  }

  function keydown(event: KeyboardEvent) {
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      onclose(true);
      return;
    }
    if (event.key === "Tab") {
      onclose(false);
      return;
    }
    const barButtons = enabledIn(bar);
    const listButtons = enabledIn(list);
    const current = document.activeElement as HTMLButtonElement | null;
    const inBar = current ? barButtons.indexOf(current) : -1;
    const inList = current ? listButtons.indexOf(current) : -1;

    if (inBar !== -1) {
      if (event.key === "ArrowRight" || event.key === "ArrowLeft") {
        event.preventDefault();
        const delta = event.key === "ArrowRight" ? 1 : -1;
        barButtons[(inBar + delta + barButtons.length) % barButtons.length]?.focus();
      } else if (event.key === "ArrowDown") {
        event.preventDefault();
        listButtons[0]?.focus();
      } else if (event.key === "Home") {
        event.preventDefault();
        barButtons[0]?.focus();
      } else if (event.key === "End") {
        event.preventDefault();
        barButtons.at(-1)?.focus();
      }
      return;
    }

    if (inList !== -1 || listButtons.length) {
      if (event.key === "ArrowDown") {
        event.preventDefault();
        listButtons[(inList + 1) % listButtons.length]?.focus();
      } else if (event.key === "ArrowUp") {
        event.preventDefault();
        if (inList <= 0 && barButtons.length) barButtons[0]?.focus();
        else listButtons[(Math.max(inList, 0) - 1 + listButtons.length) % listButtons.length]?.focus();
      } else if (event.key === "Home") {
        event.preventDefault();
        listButtons[0]?.focus();
      } else if (event.key === "End") {
        event.preventDefault();
        listButtons.at(-1)?.focus();
      }
    }
  }
</script>

{#snippet glyph(name: IconKey)}
  <svg viewBox="0 0 16 16" width="16" height="16" fill="none" stroke="currentColor" stroke-width={ICONS[name][0]} stroke-linecap="round"
    stroke-linejoin="round" aria-hidden="true"><path d={ICONS[name][1]} /></svg>
{/snippet}

{#snippet toolButton(item: BarButton)}
  <button type="button" class={["tool", item.pressed && "pressed"]} disabled={item.disabled}
    aria-label={item.label} aria-pressed={item.pressed === undefined ? undefined : item.pressed}
    {@attach tip(item.note ? `${item.label} (${item.shortcut})\n${item.note}` : `${item.label} (${item.shortcut})`)}
    onmousedown={(event) => event.preventDefault()}
    onclick={() => run(item.action)}>
    {@render glyph(item.icon)}
  </button>
{/snippet}

<svelte:window onpointerdowncapture={outside} onresize={() => onclose(false)} onwheelcapture={outside} onblur={() => onclose(false)} />

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="flyout" bind:this={place} {@attach back(() => onclose(true))} style:left="{at.left}px" style:top="{at.top}px" onkeydown={keydown}>
  <div class="bar" role="toolbar" aria-label={T("Буфер обмена и форматирование", "Clipboard and formatting")} bind:this={bar}>
    {#each clipboardButtons as item (item.action)}
      {@render toolButton(item)}
    {/each}
    <div class="vsep" aria-hidden="true"></div>
    {#each formatButtons as item (item.action)}
      {@render toolButton(item)}
    {/each}
  </div>
  <div class="hsep" aria-hidden="true"></div>
  <div class="list" role="menu" aria-label={T("Действия с текстом", "Text actions")} bind:this={list}>
    {#each listEntries as entry, index (index)}
      {#if entry === "separator"}
        <div class="separator" role="separator"></div>
      {:else}
        <button type="button" role="menuitem" class="item" disabled={entry.disabled} title={entry.note || undefined}
          onmousedown={(event) => event.preventDefault()}
          onclick={() => run(entry.action)}>
          <span class="ico">{@render glyph(entry.icon)}</span>
          <span class="label">{entry.label}</span>
          {#if entry.shortcut}<span class="meta">{entry.shortcut}</span>{/if}
        </button>
      {/if}
    {/each}
  </div>
</div>

<style>
  .flyout {
    position: fixed; z-index: 80; width: max-content; min-width: 254px; max-width: calc(100vw - 12px); max-height: calc(100vh - 12px);
    overflow: hidden auto; background: var(--surface); border-radius: 10px; box-shadow: var(--sh-menu); scrollbar-width: thin;
  }
  .bar { display: flex; align-items: center; gap: 2px; padding: 5px 6px; }
  .vsep { width: 1px; height: 18px; background: var(--line); margin: 0 4px; flex: none; }
  .hsep { height: 1px; background: var(--line); }
  .tool {
    flex: none; width: 32px; height: 32px; padding: 0; border: 0; border-radius: 6px; background: transparent; color: var(--ink);
    display: inline-flex; align-items: center; justify-content: center; cursor: pointer;
  }
  .tool:hover:not(:disabled) { background: var(--surface-2); }
  .tool:focus-visible { outline: none; background: var(--menu-focus); box-shadow: var(--ring-item); }
  .tool.pressed { background: var(--live-bg); color: var(--seg-on-ink); box-shadow: inset 0 0 0 1px var(--live-line); }
  .tool.pressed:hover:not(:disabled) { background: color-mix(in srgb, var(--live-bg) 82%, var(--run) 12%); }
  .tool:disabled { opacity: .38; cursor: not-allowed; }
  .list { display: flex; flex-direction: column; padding: 5px 6px; font-size: 13.5px; }
  .item {
    font: inherit; cursor: pointer; display: flex; align-items: center; gap: 9px; background: none; border: 0; border-radius: 6px;
    padding: 7px 8px; min-height: 34px; font-size: 13px; font-weight: 400; color: var(--ink); text-align: left; line-height: 1.3;
  }
  .ico { flex: none; display: inline-flex; color: var(--muted); }
  .item:hover:not(:disabled) .ico, .item:focus-visible .ico { color: var(--ink); }
  .label { flex: 1; min-width: 0; }
  .meta { font-size: 11.5px; color: var(--faint); font-variant-numeric: tabular-nums; margin-left: 14px; }
  .item:hover:not(:disabled) { background: var(--surface-2); }
  .item:focus-visible { outline: none; background: var(--menu-focus); box-shadow: var(--ring-item); }
  .item:disabled { opacity: .42; cursor: not-allowed; }
  .separator { height: 1px; background: var(--line); margin: 4px 2px; }
  svg { display: block; flex: none; }
</style>
