<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import { toast, toastError } from "../../../kit/toast.svelte.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import Glyph from "../Glyph.svelte";
  import Attachment from "./Attachment.svelte";
  import type { Chat } from "./chat.svelte.ts";
  import Field from "./Field.svelte";

  /**
   * The message to the session; a message continues an ended one. A button also continues it without a message: it delivers
   * what was not taken before a failure. A read-only session has a line that says so instead.
   */
  let { chat }: { chat: Chat } = $props();
  let picker = $state<HTMLInputElement>();
  let box = $state<HTMLElement>();
  // Without a field to write in the wish is dropped: a field that comes later must not take the focus from where the user is then.
  $effect(() => {
    if (!chat.wantsFocus) return;
    chat.wantsFocus = false;
    box?.querySelector("textarea")?.focus();
  });
  const none = $derived(chat.phase === "none");
  const closed = $derived(none || chat.cutOff);
  /** The keyboard of a phone has no Shift+Enter: there Enter is a new line, and the button sends. */
  const touch = matchMedia("(pointer: coarse)").matches;
  const placeholder = $derived(none ? T("Сессии ещё нет — писать можно, когда она начнётся", "No session yet — you can write once it starts")
    : chat.cutOff ? T("Здесь этот чат сейчас недоступен", "This chat is not available here now")
    : chat.pending ? T("Свой ответ на вопрос сессии…", "Your own answer to the session's question…")
    : chat.ended ? T("Сообщение продолжит сессию…", "A message continues the session…")
    : T("Сообщение в сессию…", "Message to the session…"));

  function keydown(event: KeyboardEvent) {
    if (event.key !== "Enter" || touch || event.shiftKey || event.isComposing) return;
    event.preventDefault();
    void chat.send();
  }
  function addFiles(event: Event & { currentTarget: HTMLInputElement }) {
    chat.attach([...(event.currentTarget.files ?? [])]);
    event.currentTarget.value = ""; // the same file can be picked again
  }
  function paste(event: ClipboardEvent) {
    if (!chat.canAttach) return;
    const images = [...(event.clipboardData?.files ?? [])].filter((file) => file.type.startsWith("image/"));
    // office programs put a picture of the copied text next to the text: the user wants the text
    if (!images.length || event.clipboardData!.getData("text/plain")) return;
    event.preventDefault();
    chat.attach(images);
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
          <Attachment {file} onremove={() => (chat.files = chat.files.filter((other) => other !== file))} />
        {/each}
      </div>
    {/if}
    <Field lines={2} disabled={closed} {placeholder} aria-label={T("Сообщение в сессию", "Message to the session")} bind:value={chat.text} onkeydown={keydown}
      onpaste={paste} />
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
      {#if chat.ended && !chat.text.trim() && !chat.files.length}
        <Button size="s" disabled={chat.sending} onclick={() => void chat.resume()}>{T("Продолжить сессию", "Continue the session")}</Button>
      {/if}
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
  /* A finger needs more room than a pointer. Text under 16 px makes the browser of an iPhone zoom into the field. */
  @media (max-width: 639.98px) {
    .box { margin-inline: 8px; }
    .box:not(.ended) { font-size: 16px; }
    .square { width: 40px; height: 40px; }
    .hint { visibility: hidden; }
  }
</style>
