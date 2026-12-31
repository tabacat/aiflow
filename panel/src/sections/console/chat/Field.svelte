<script lang="ts">
  import type { HTMLTextareaAttributes } from "svelte/elements";
  import { menuPoint } from "../../../kit/ContextMenu.svelte";
  import { toastError } from "../../../kit/toast.svelte.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import {
    draftOf, edit, EditHistory, replace, select, selectedText, settled, viewRange, viewText, type Draft, type EditKind,
  } from "./editing.ts";
  import FieldMenu, { type FieldAction } from "./FieldMenu.svelte";
  import { activeFormats, applyFormat, type FormatKind } from "./formatting.ts";
  import Typed from "./Typed.svelte";

  /**
   * A text field that is as high as its text, from `lines` to ten lines; then it scrolls. The text that the user sees lies under it, with its
   * quotes, code and bold words marked: it gives the field its height. The field itself shows only the caret, the selection and the
   * spelling. The frame and the font are those of the place.
   *
   * The textarea has no asterisks of bold text unless the caret is in it (editing.ts); `value` always has them. So the clipboard and undo are
   * here and not left to the browser.
   */
  let {
    value = $bindable(),
    lines = 1,
    canAttach = false,
    onpasteAsFile,
    onpasteText,
    ...rest
  }: HTMLTextareaAttributes & {
    value: string;
    lines?: number;
    canAttach?: boolean;
    onpasteAsFile?: (text: string) => void;
    onpasteText?: (text: string, bypassLong: boolean) => boolean;
  } = $props();
  let area: HTMLTextAreaElement;
  let menu = $state<{ x: number; y: number } | null>(null);
  // a textarea has no other line breaks
  const text = $derived(value.replace(/\r\n?/g, "\n"));
  let own = $state.raw<Draft>(draftOf(""));
  /** What the field shows: the draft of the user, or a value that has come from outside. */
  const draft = $derived(own.text === text ? own : draftOf(text));
  let history = $state.raw(new EditHistory());

  // While one of these goes on, the view stays as it is: a letter must not move under the pointer, and a composition breaks.
  let pressed = false;
  let composing = false;
  let dragging = false;
  const held = () => pressed || composing || dragging || menu !== null;
  /** The composition has changed the text already: its next changes belong to the same step of undo. */
  let composed = false;

  export function insertText(words: string) {
    const normalized = words.replace(/\r\n?/g, "\n");
    if (document.activeElement === area) look();
    change(replace(draft, draft.start, draft.end, normalized), "other");
  }

  export function appendText(words: string) {
    const normalized = words.replace(/\r\n?/g, "\n");
    change(replace(draft, draft.text.length, draft.text.length, normalized), "other");
  }

  const settle = (next: Draft) => (held() ? next : settled(next, document.activeElement === area));

  $effect(() => {
    if (draft !== own) {
      own = draft;
      history = new EditHistory();
    }
    const view = viewText(draft);
    if (area.value !== view) area.value = view;
    else if (held()) return;
    const [start, end] = viewRange(draft);
    const back = area.selectionDirection === "backward";
    if (area.selectionStart !== start || area.selectionEnd !== end || (start < end && back !== draft.back))
      area.setSelectionRange(start, end, draft.back ? "backward" : "forward");
  });

  function change(next: Draft, kind: EditKind, joins = false) {
    const before = draft;
    own = settle(next);
    if (own.text !== before.text) value = own.text;
    history.add(before, own, kind, Date.now(), joins);
  }

  /** Takes over the selection of the textarea. */
  function look() {
    if (area.value !== viewText(draft)) return;
    const [start, end] = viewRange(draft);
    const back = area.selectionDirection === "backward";
    if (area.selectionStart === start && area.selectionEnd === end && (start === end || back === draft.back)) return;
    own = select(draft, [area.selectionStart, area.selectionEnd], back);
    if (!composing && !dragging) history.close();
  }

  /** The same, and the asterisks come and go with it. */
  function follow() {
    // an edit whose `input` event is still to come: that event does this
    if (area.value !== viewText(draft)) return;
    look();
    change(draft, "other", true);
  }

  function beforeinput(event: InputEvent) {
    if (event.inputType === "historyUndo" || event.inputType === "historyRedo") {
      event.preventDefault();
      travel(event.inputType === "historyUndo");
    } else look();
  }

  function input(event: Event) {
    const type = (event as InputEvent).inputType ?? "";
    // a correction of the spelling keeps the bold text, and a drop has nothing to do with the selection
    let next = edit(draft, area.value, area.selectionEnd, !["insertReplacementText", "insertFromDrop"].includes(type));
    // dropped text stays selected
    if (area.selectionStart < area.selectionEnd) next = select(next, [area.selectionStart, area.selectionEnd], false);
    const typing = composing || ["insertText", "insertLineBreak", "insertCompositionText"].includes(type);
    const kind = typing ? "typing" : /^delete(?!By)/.test(type) ? "deleting" : "other";
    change(next, kind, composed || (dragging && type === "insertFromDrop"));
    composed = composing;
  }

  function travel(back: boolean) {
    if (composing) return;
    const to = back ? history.undo() : history.redo();
    if (!to) return;
    own = settled(to, document.activeElement === area);
    value = own.text;
  }

  function keydown(event: KeyboardEvent) {
    if (!(event.ctrlKey || event.metaKey) || event.altKey || event.isComposing) return;
    // in another keyboard layout the key has another letter
    const key = /^[a-z]$/i.test(event.key) ? event.key.toLowerCase() : event.code.replace(/^Key/, "").toLowerCase();
    const redo = key === "z" ? event.shiftKey : key === "y" && event.ctrlKey && !event.shiftKey;
    if (key === "z" || redo) {
      event.preventDefault();
      travel(!redo);
      return;
    }
    const kind: FormatKind | null =
      key === "b" && !event.shiftKey ? "bold"
      : key === "e" && !event.shiftKey ? "code"
      : key === "e" && event.shiftKey ? "codeBlock"
      : (event.key === "." || event.key === ">" || event.code === "Period") && event.shiftKey ? "quote"
      : null;
    if (!kind) return;
    event.preventDefault();
    look();
    change(applyFormat(draft, kind), "other");
  }

  function contextmenu(event: MouseEvent) {
    if (rest.disabled || matchMedia("(pointer: coarse)").matches || area.closest("[data-phone]")) return;
    event.preventDefault();
    look();
    menu = menuPoint(event, area);
  }

  function closeMenu(restoreFocus: boolean) {
    menu = null;
    if (restoreFocus) {
      area.focus();
      const [start, end] = viewRange(draft);
      area.setSelectionRange(start, end, draft.back ? "backward" : "forward");
    } else {
      // Defer past the full pointerdown dispatch (macrotask) so a click inside `area` sets `pressed = true` first.
      setTimeout(() => {
        if (!menu && !held() && area) follow();
      }, 0);
    }
  }

  async function readClipboard(): Promise<string | null> {
    try {
      return await navigator.clipboard.readText();
    } catch (error) {
      toastError((error as Error).name === "NotAllowedError"
        ? T("Браузер не дал прочитать буфер обмена: разрешите это странице", "The browser did not let the page read the clipboard: allow it")
        : T("Буфер обмена не прочитан: ", "The clipboard was not read: ") + (error as Error).message);
      return null;
    }
  }

  async function writeClipboard(words: string): Promise<boolean> {
    try {
      await navigator.clipboard.writeText(words);
      return true;
    } catch {
      toastError(T("Не удалось скопировать", "Could not copy"));
      return false;
    }
  }

  async function menuAction(action: FieldAction) {
    switch (action) {
      case "cut": {
        if (draft.start === draft.end) return;
        const picked = selectedText(draft);
        if (!(await writeClipboard(picked))) return;
        change(replace(draft, draft.start, draft.end, ""), "other");
        return;
      }
      case "copy": {
        if (draft.start === draft.end) return;
        await writeClipboard(selectedText(draft));
        return;
      }
      case "paste": {
        const clip = await readClipboard();
        if (clip === null) return;
        if (onpasteText?.(clip, false)) return;
        insertText(clip);
        return;
      }
      case "pasteText": {
        const clip = await readClipboard();
        if (clip === null) return;
        if (onpasteText?.(clip, true)) return;
        insertText(clip);
        return;
      }
      case "pasteFile": {
        const clip = await readClipboard();
        if (clip === null) return;
        onpasteAsFile?.(clip);
        return;
      }
      case "undo":
        travel(true);
        return;
      case "redo":
        travel(false);
        return;
      case "selectAll":
        own = settled({ ...draft, start: 0, end: draft.text.length, back: false }, document.activeElement === area);
        history.close();
        return;
      case "bold":
      case "code":
      case "codeBlock":
      case "quote":
        change(applyFormat(draft, action), "other");
        return;
    }
  }

  function copy(event: ClipboardEvent) {
    look();
    if (draft.start === draft.end) return;
    event.preventDefault();
    event.clipboardData?.setData("text/plain", selectedText(draft));
    if (event.type === "cut") change(replace(draft, draft.start, draft.end, ""), "other");
  }

  function dragstart(event: DragEvent) {
    look();
    dragging = true;
    event.dataTransfer?.setData("text/plain", selectedText(draft));
  }

  function release() {
    if (!pressed) return;
    pressed = false;
    follow();
  }

  /** The handler of the place, then ours, unless the first one has prevented the event. */
  const also = <E extends Event>(theirs: ((event: E & { currentTarget: EventTarget & HTMLTextAreaElement }) => unknown) | null | undefined, ours: (event: E) => void) =>
    (event: E & { currentTarget: EventTarget & HTMLTextAreaElement }) => {
      theirs?.(event);
      if (!event.defaultPrevented) ours(event);
    };
</script>

<svelte:document onselectionchange={() => document.activeElement === area && follow()} onpointerup={release} onpointercancel={release} />

<div class="field" style:--lines={lines}>
  <div class="under" aria-hidden="true"><Typed text={draft.text} hidden={draft.hidden} /></div>
  <textarea rows="1" bind:this={area} {...rest}
    onbeforeinput={also(rest.onbeforeinput, beforeinput)} oninput={also(rest.oninput, input)} onkeydown={also(rest.onkeydown, keydown)}
    oncontextmenu={also(rest.oncontextmenu, contextmenu)}
    oncopy={also(rest.oncopy, copy)} oncut={also(rest.oncut, copy)}
    onfocus={also(rest.onfocus, follow)} onblur={also(rest.onblur, follow)}
    onpointerdown={also(rest.onpointerdown, (event) => (pressed = event.button === 0))}
    oncompositionstart={also(rest.oncompositionstart, () => {
      look();
      composing = true;
    })}
    oncompositionend={also(rest.oncompositionend, () => {
      composing = composed = false;
      follow();
    })}
    ondragstart={also(rest.ondragstart, dragstart)}
    ondragend={also(rest.ondragend, () => {
      dragging = false;
      follow();
    })}></textarea>
</div>
{#if menu}
  <FieldMenu x={menu.x} y={menu.y} hasSelection={draft.start < draft.end} hasText={draft.text.length > 0}
    canUndo={history.canUndo} canRedo={history.canRedo}
    canCopy={typeof navigator.clipboard?.writeText === "function"}
    canPaste={typeof navigator.clipboard?.readText === "function"}
    {canAttach} active={activeFormats(draft)} onaction={(action) => void menuAction(action)} onclose={closeMenu} />
{/if}

<style>
  /* The field scrolls, not the textarea: both texts move together and have the same width. */
  .field { flex: none; display: grid; min-height: calc(var(--lines) * 1lh); max-height: 10lh; overflow-y: auto; }
  .under, textarea { grid-area: 1 / 1; min-width: 0; padding: 0 6px; }
  .under { color: var(--ink); }
  .field:has(:disabled) .under { color: var(--muted); }
  /* position: above the bars of the quotes, so it takes the clicks there too */
  textarea {
    position: relative; width: 100%; height: 100%; margin: 0; border: 0; border-radius: 0; outline: 0; resize: none; overflow: hidden; background: transparent;
    color: transparent; caret-color: var(--ink); font: inherit; white-space: pre-wrap; overflow-wrap: anywhere;
  }
  /* The text under the field has the size that every field of a phone has. */
  :global([data-phone]) .field { font-size: 16px; }
  :global([data-phone]) textarea { min-height: 0; }
  textarea::placeholder { color: var(--faint); opacity: 1; }
  textarea::selection { color: transparent; background: color-mix(in srgb, var(--run) 30%, transparent); }
</style>
