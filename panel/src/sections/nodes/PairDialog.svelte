<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import Dialog from "../../kit/Dialog.svelte";
  import Waiting from "../../kit/Waiting.svelte";
  import { T } from "../../lib/lang.svelte.ts";

  /** The one-time code that connects a computer to this server. The owner of the window asks for the code and watches its use. */
  interface Props {
    /** `loading`: no code yet; `waiting`: nobody used it; `expired`: ten minutes passed or the code was refused. */
    status: "loading" | "waiting" | "expired" | "failed";
    origin?: string;
    code?: string;
    /** The rest of its life in seconds. */
    left?: number;
    /** Why there is no code. */
    error?: string;
    onnew: () => void;
    onclose: () => void;
  }
  let { status, origin = "", code = "", left = 0, error = "", onnew, onclose }: Props = $props();

  let copied = $state("");
  const time = $derived(`${Math.floor(left / 60)}:${String(Math.floor(left % 60)).padStart(2, "0")}`);

  async function copy(text: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      copied = text;
    } catch {
      copied = "";
    }
  }
</script>

<Dialog title={T("Подключить компьютер", "Connect a computer")} {onclose}>
  {#if status === "loading"}
    <Waiting title={T("Создаю код…", "Making a code…")} small />
  {:else if status === "waiting"}
    <p>{T("На компьютере откройте «Настройки» → «Сервер aiflow» и введите адрес и код.", "On the computer open Settings → “aiflow server” and enter the address and the code.")}</p>
    <dl>
      <dt>{T("Адрес", "Address")}</dt>
      <dd><span class="origin">{origin}</span><Button size="s" onclick={() => copy(origin)}>{copied === origin ? T("Скопировано", "Copied") : T("Копировать", "Copy")}</Button></dd>
      <dt>{T("Код", "Code")}</dt>
      <dd><span class="code">{code}</span><Button size="s" onclick={() => copy(code)}>{copied === code ? T("Скопировано", "Copied") : T("Копировать", "Copy")}</Button></dd>
    </dl>
    <Waiting title={T(`Жду компьютер. Код действует ещё ${time}`, `Waiting for the computer. The code is valid for ${time}`)} small />
    <p class="note">{T("Код подходит один раз. Не отправляйте его другим: по нему компьютер подключается без одобрения.", "The code works once. Do not send it to others: a computer connects with it without an approval.")}</p>
  {:else}
    <p role="alert">{status === "expired" ? T("Код больше не действует.", "The code is no longer valid.") : T("Код не создан: ", "No code was made: ") + error}</p>
    <div class="foot"><Button variant="primary" onclick={onnew}>{T("Новый код", "New code")}</Button></div>
  {/if}
</Dialog>

<style>
  dl { margin: 0; display: grid; grid-template-columns: auto 1fr; align-items: center; gap: 10px 16px; }
  dt { font-size: 12.5px; color: var(--muted); }
  dd { margin: 0; display: flex; align-items: center; justify-content: space-between; gap: 12px; min-width: 0; }
  .origin { font-size: 14px; overflow-wrap: anywhere; }
  .code { font-family: var(--mono); font-size: 19px; font-weight: 600; letter-spacing: .04em; overflow-wrap: anywhere; }
  .note { font-size: 12.5px; color: var(--muted); }
  .foot { display: flex; justify-content: flex-end; }
</style>
