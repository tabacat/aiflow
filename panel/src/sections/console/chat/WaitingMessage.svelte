<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import { clock, time } from "../../../lib/format.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import Glyph from "../Glyph.svelte";
  import Markdown from "./Markdown.svelte";
  import Typed from "./Typed.svelte";

  /** A message that the agent has not got yet: only an outline, and below it what it waits for and what the user can do. */
  interface Props {
    text: string;
    /** Who the message is from, when it is not the user's own. */
    from?: string | undefined;
    /**
     * `answer`: the agent gets it with the answer to its question. `pause`: between two steps. `limit`: the usage limit holds it back.
     * `stopped`: it did not arrive, the session has stopped.
     */
    waits?: "answer" | "pause" | "limit" | "stopped" | undefined;
    /** For `limit`, when it goes by itself; null: only the user can send it now. */
    at?: string | null;
    /** The user can take it back into the input field. `taking`: a message is on its way back. */
    ontakeback?: (() => void) | undefined;
    taking?: boolean;
    onsendnow?: (() => void) | undefined;
    /** For `stopped`: continues the session, which then gets the message. */
    onagain?: (() => void) | undefined;
    sending?: boolean;
    onlink?: ((href: string, outside: boolean) => void) | undefined;
  }
  let { text, from, waits, at = null, ontakeback, taking = false, onsendnow, onagain, sending = false, onlink }: Props = $props();

  /** The limit of a week can end on another day. */
  const sentAt = (iso: string) => {
    const today = new Date(iso).toDateString() === new Date().toDateString();
    return `${today ? T("в", "at") : time(iso) + T(" в", " at")} ${clock(iso)}`;
  };
  const note = $derived(
    waits === "answer" ? T("Уйдёт вместе с ответом", "Goes with the answer")
    : waits === "pause" ? T("Уйдёт между шагами агента", "Goes between two steps of the agent")
    : waits === "limit" ? (at ? `${T("Лимит использования. Отправится", "Usage limit. Will be sent")} ${sentAt(at)}` : T("Лимит всё ещё действует", "The limit is still in force"))
    : waits === "stopped" ? T("Не дошло: сессия остановилась", "Not delivered: the session has stopped")
    : "");
  const now = $derived(
    waits === "answer" ? T("Снять вопрос и отправить сейчас", "Withdraw the question and send now")
    : waits === "pause" ? T("Прервать ход агента и отправить сейчас", "Stop the turn of the agent and send now")
    : T("Отправить, не дожидаясь сброса лимита", "Send without waiting for the reset of the limit"));
</script>

<div class="message">
  {#if from}<span class="from">{from}</span>{/if}
  <div class="bubble" data-quotable>{#if from}<Markdown {text} onlink={(href, outside) => onlink?.(href, outside)} />{:else}<Typed {text} />{/if}</div>
  {#if note || ontakeback || onsendnow || onagain}
    <div class="under">
      {#if note}<span class="note">{note}</span>{/if}
      {#if onsendnow}
        <Button size="s" variant="quiet" disabled={sending} title={now} onclick={onsendnow}><Glyph name="send" />{T("Отправить сейчас", "Send now")}</Button>
      {/if}
      {#if onagain}
        <Button size="s" variant="quiet" disabled={sending} onclick={onagain}><Glyph name="send" />{T("Отправить снова", "Send again")}</Button>
      {/if}
      {#if ontakeback}
        <Button variant="icon" disabled={taking} aria-label={T("Отозвать сообщение", "Take the message back")}
          title={T("Отозвать: текст вернётся в поле ввода", "Take back: the text returns into the input field")} onclick={ontakeback}><Glyph name="close" /></Button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .message { display: flex; flex-direction: column; align-items: flex-end; gap: 4px; }
  .from { font-size: 11.5px; font-weight: 600; color: var(--muted); }
  .bubble {
    box-sizing: border-box; max-width: 82%; border: 1px dashed var(--ctl-hover); color: var(--ink-2); border-radius: 14px 14px 4px 14px; padding: 7px 11px;
    overflow-wrap: anywhere; --md-fill: color-mix(in srgb, var(--ink) 7%, transparent); --md-line: color-mix(in srgb, var(--ink) 35%, transparent);
  }
  .under { display: flex; flex-wrap: wrap; justify-content: flex-end; align-items: center; gap: 0 4px; font-size: 11.5px; color: var(--muted); }
  .note { margin-right: 4px; }
  /* The cross has the height of the button beside it. */
  .under :global(.btn) { min-height: 26px; padding: 0 8px; font-size: 12px; }
  .under :global(.btn.icon) { min-width: 26px; padding: 0; }
  :global([data-phone]) .under :global(.btn.icon) { min-width: var(--tap); }
</style>
