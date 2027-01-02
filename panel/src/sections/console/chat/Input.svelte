<script lang="ts">
  import { toast, toastError } from "../../../kit/toast.svelte.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import Glyph from "../Glyph.svelte";
  import { questionsOf } from "./answers.ts";
  import Attachment from "./Attachment.svelte";
  import type { Chat } from "./chat.svelte.ts";
  import Field from "./Field.svelte";
  import { isLongPaste, textFile } from "./paste.ts";

  /** The message to the session; a message continues an ended one. A read-only session has a line that says so instead. */
  let { chat, onimage }: { chat: Chat; onimage?: ((src: string, name: string) => void) | undefined } = $props();
  let picker = $state<HTMLInputElement>();
  let box = $state<HTMLElement>();
  let field = $state<Field>();
  let plainPaste = false;
  let plainPasteTimer: ReturnType<typeof setTimeout> | undefined;
  // Without a field to write in the wish is dropped: a field that comes later must not take the focus from where the user is then.
  $effect(() => {
    if (!chat.wantsFocus) return;
    chat.wantsFocus = false;
    box?.querySelector("textarea")?.focus();
  });
  const none = $derived(chat.phase === "none");
  const closed = $derived(none || chat.cutOff);

  export function quote(raw: string) {
    if (chat.readOnly || chat.phase === "gone" || closed || !field) return;
    const quoted = raw.replace(/\r\n?/g, "\n").split("\n").map((line) => `> ${line}`).join("\n");
    const current = chat.text;
    let prefix = "";
    if (current.trim().length > 0) {
      if (current.endsWith("\n\n")) prefix = "";
      else if (current.endsWith("\n")) prefix = "\n";
      else prefix = "\n\n";
    }
    field.appendText(`${prefix}${quoted}\n\n`);
    chat.wantsFocus = true;
  }
  /** The keyboard of a phone has no Shift+Enter: there Enter is a new line, and the button sends. */
  const touch = matchMedia("(pointer: coarse)").matches;
  const placeholder = $derived(none ? T("Сессии ещё нет — писать можно, когда она начнётся", "No session yet — you can write once it starts")
    : chat.cutOff ? T("Здесь этот чат сейчас недоступен", "This chat is not available here now")
    : chat.pending && questionsOf(chat.pending).length > 1 ? T("Сообщение вместо ответов на вопросы…", "A message instead of the answers…")
    : chat.pending ? T("Свой ответ на вопрос сессии…", "Your own answer to the session's question…")
    : chat.ended ? T("Сообщение продолжит сессию…", "A message continues the session…")
    : T("Сообщение в сессию…", "Message to the session…"));

  function keydown(event: KeyboardEvent) {
    if ((event.ctrlKey || event.metaKey) && event.shiftKey && !event.altKey && !event.isComposing) {
      const key = /^[a-z]$/i.test(event.key) ? event.key.toLowerCase() : event.code.replace(/^Key/, "").toLowerCase();
      if (key === "v") {
        plainPaste = true;
        clearTimeout(plainPasteTimer);
        plainPasteTimer = setTimeout(() => (plainPaste = false), 0);
        return;
      }
    }
    if (event.key !== "Enter" || touch || event.shiftKey || event.isComposing) return;
    event.preventDefault();
    void chat.send();
  }
  function addFiles(event: Event & { currentTarget: HTMLInputElement }) {
    chat.attach([...(event.currentTarget.files ?? [])]);
    event.currentTarget.value = ""; // the same file can be picked again
  }
  function attachText(plain: string, withUndo: boolean): boolean {
    if (!chat.canAttach) return false;
    const target = chat;
    const sid = target.sid;
    const file = textFile(plain, target.files);
    target.attach([file]);
    if (!target.files.includes(file)) return true;
    if (withUndo) {
      toast(
        T(`Длинный текст приложен как ${file.name}`, `Long text attached as ${file.name}`),
        {
          label: T("Вставить текстом", "Paste as text"),
          run: () => {
            if (chat !== target || target.sid !== sid || !target.files.includes(file)) return;
            target.files = target.files.filter((other) => other !== file);
            field?.insertText(plain);
          },
        },
      );
    }
    return true;
  }
  function paste(event: ClipboardEvent) {
    const bypass = plainPaste;
    plainPaste = false;
    clearTimeout(plainPasteTimer);
    if (!chat.canAttach) return;
    const plain = event.clipboardData?.getData("text/plain") ?? "";
    const images = [...(event.clipboardData?.files ?? [])].filter((file) => file.type.startsWith("image/"));
    // office programs put a picture of the copied text next to the text: the user wants the text
    if (!plain) {
      if (!images.length) return;
      event.preventDefault();
      chat.attach(images);
      return;
    }
    if (!bypass && isLongPaste(plain)) {
      event.preventDefault();
      attachText(plain, true);
    }
  }
  function pasteText(text: string, bypassLong: boolean): boolean {
    if (!bypassLong && chat.canAttach && isLongPaste(text)) return attachText(text, true);
    return false;
  }
  function pasteAsFile(text: string) {
    if (!text) {
      toast(T("В буфере обмена нет текста", "The clipboard has no text"));
      return;
    }
    attachText(text, false);
  }
  /** The menu of the field on a phone may offer no picture: a button reads the clipboard. */
  const canPaste = $derived(touch && chat.onServer && typeof navigator.clipboard?.read === "function");
  async function pastePicture() {
    const target = chat;
    try {
      for (const item of await navigator.clipboard.read()) {
        const type = item.types.find((one) => one.startsWith("image/"));
        if (!type) continue;
        return target.attach([new File([await item.getType(type)], `image.${type.slice("image/".length).replace(/\+.*/, "")}`, { type })]);
      }
      toast(T("В буфере обмена нет картинки", "The clipboard has no picture"));
    } catch (error) {
      toastError((error as Error).name === "NotAllowedError"
        ? T("Браузер не дал прочитать буфер обмена: разрешите это странице", "The browser did not let the page read the clipboard: allow it")
        : T("Буфер обмена не прочитан: ", "The clipboard was not read: ") + (error as Error).message);
    }
  }
</script>

{#if chat.readOnly}
  {#if chat.phase !== "gone"}
    <div class="box ended"><span>{T("Ревьюера ведёт очередь: здесь только просмотр", "The queue leads the reviewer: view only")}</span></div>
  {/if}
{:else if chat.phase !== "gone"}
  <div class="box" bind:this={box}>
    {#if chat.uploading}
      <div class="uploading" role="status">{T(`Отправляю файлы: ${chat.uploading.at} из ${chat.uploading.of}…`, `Sending files: ${chat.uploading.at} of ${chat.uploading.of}…`)}</div>
    {/if}
    {#if chat.files.length}
      <div class="files">
        {#each chat.files as file (file)}
          <Attachment {file} onremove={() => (chat.files = chat.files.filter((other) => other !== file))} onopen={onimage} />
        {/each}
      </div>
    {/if}
    <Field bind:this={field} lines={2} disabled={closed} {placeholder} aria-label={T("Сообщение в сессию", "Message to the session")}
      bind:value={chat.text} canAttach={chat.canAttach} onpasteAsFile={pasteAsFile} onpasteText={pasteText} onkeydown={keydown} onpaste={paste} />
    <div class="row">
      {#if chat.canAttach}
        <button type="button" class="square attach" disabled={closed} onclick={() => picker?.click()} aria-label={T("Приложить файл", "Attach a file")}
          title={T("Приложить файл", "Attach a file")}><Glyph name="attach" /></button>
        <input type="file" multiple hidden bind:this={picker} onchange={addFiles} />
        {#if canPaste}
          <button type="button" class="square attach" disabled={closed} onclick={() => void pastePicture()} aria-label={T("Вставить картинку", "Paste a picture")}
            title={T("Вставить картинку", "Paste a picture")}><Glyph name="paste-picture" /></button>
        {/if}
      {/if}
      <span class="hint">{T("Enter — отправить · Shift+Enter — новая строка", "Enter — send · Shift+Enter — new line")}</span>
      {#if chat.running}
        <button type="button" class="square stop" onclick={() => void chat.interrupt()} aria-label={T("Остановить ход", "Stop the turn")}
          title={T("Остановить ход", "Stop the turn")}><i></i></button>
      {/if}
      <button type="button" class="square send" disabled={closed || chat.sending || (!chat.text.trim() && !chat.files.length)} onclick={() => void chat.send()}
        aria-label={T("Отправить", "Send")} title={T("Отправить", "Send")}><Glyph name="send" /></button>
    </div>
  </div>
{/if}

<style>
  /* The frame is round, the text field in it is not: the padding keeps the field out of the corners, so they cut no text. */
  .box {
    margin: 0 14px 6px; background: var(--surface); border-radius: 16px; box-shadow: 0 0 0 1px var(--line-strong); padding: 10px 8px 8px; display: flex;
    flex-direction: column; gap: 4px; font-size: 13.5px; line-height: 1.5;
  }
  .ended { flex-direction: row; align-items: center; justify-content: space-between; gap: 10px; padding: 10px 14px; font-size: 13px; color: var(--muted); }
  .row { display: flex; align-items: center; gap: 6px; }
  .hint { flex: 1; min-width: 0; font-size: 11.5px; color: var(--faint); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  button { font: inherit; padding: 0; cursor: pointer; }
  .square { flex: none; width: 30px; height: 30px; border-radius: 8px; border: 0; display: inline-flex; align-items: center; justify-content: center; }
  .square:disabled { opacity: .45; cursor: not-allowed; }
  .attach { background: transparent; color: var(--muted); }
  .attach:hover:enabled { background: var(--soft-hover); color: var(--ink); }
  .send { background: var(--ink); color: var(--surface); }
  .send:disabled { background: var(--line-strong); }
  .stop { border: 1px solid var(--line-strong); background: var(--surface); }
  .stop:hover { background: var(--surface-2); }
  .stop i { width: 10px; height: 10px; border-radius: 2px; background: var(--ink); }
  .uploading { padding: 0 6px; font-size: 12.5px; color: var(--muted); }
  .files { display: flex; flex-wrap: wrap; align-items: flex-end; gap: 6px; max-height: 170px; overflow-y: auto; padding: 1px 6px; }
  @media (pointer: coarse) { .hint { visibility: hidden; } }
  /* A finger needs more room than a pointer. */
  :global([data-phone]) .box { margin-inline: 8px; }
  :global([data-phone]) .square { width: 40px; height: 40px; }
  :global([data-phone]) .hint { visibility: hidden; }
</style>
