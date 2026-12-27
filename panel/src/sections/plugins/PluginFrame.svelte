<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import Waiting from "../../kit/Waiting.svelte";
  import { T } from "../../lib/lang.svelte.ts";

  /** The tab of an app plugin: its page over the whole place, or why there is none. The page is another site: the frame is a closed box. */
  interface Props {
    name: string;
    /**
     * `loading`: the page is asked for and has not said yet that it is there. `ready`: it is on screen. `silent`: it did not answer.
     * `foreign`: the panel is open on another address than 127.0.0.1, where the page would be the same site.
     */
    status: "starting" | "loading" | "ready" | "silent" | "off" | "failed" | "incompatible" | "consent" | "foreign";
    /** The address of the page while the plugin runs. A new one is a new start of the plugin. */
    src?: string | undefined;
    /** Why the plugin does not run, or why it starts again. */
    error?: string | undefined;
    busy?: boolean;
    /** The border of a panel is on the move: over a frame the page would not see the pointer. */
    still?: boolean;
    /** The frame with the page: the messages go through it. */
    frame?: HTMLIFrameElement | undefined;
    onenable: () => void;
    onrestart: () => void;
    onreload: () => void;
    onsettings: () => void;
  }
  let { name, status, src, error, busy = false, still = false, frame = $bindable(), onenable, onrestart, onreload, onsettings }: Props = $props();

  const stopped = $derived.by(() => {
    switch (status) {
      case "off": return { title: T(`Плагин «${name}» выключен`, `The plugin "${name}" is off`), text: T("Его страница появится здесь, когда вы его включите.", "Its page appears here when you turn it on.") };
      case "failed": return { title: T(`Плагин «${name}» остановлен после сбоев`, `The plugin "${name}" is stopped after failures`), text: "" };
      case "incompatible": return { title: T(`Плагин «${name}» не подходит к этому aiflow`, `The plugin "${name}" does not fit this aiflow`), text: "" };
      case "consent": return { title: T(`Плагин «${name}» ждёт вашего согласия`, `The plugin "${name}" needs your consent`), text: T("Новая версия просит новые права, а прежняя не работает.", "The new version asks for new rights, and the old one does not run.") };
      case "silent": return { title: T("Страница плагина не отвечает", "The page of the plugin does not answer"), text: T("Плагин работает, но его страница не загрузилась. Причина может быть в его журнале.", "The plugin runs, but its page has not loaded. The reason can be in its log.") };
      case "foreign": return { title: T("Здесь страница плагина не откроется", "The page of the plugin does not open here"), text: T("Откройте панель по адресу 127.0.0.1, а не localhost: так плагину не достанется ваш вход в панель.", "Open the panel at 127.0.0.1, not at localhost: so the plugin does not get your sign-in to the panel.") };
      default: return null;
    }
  });
</script>

<section aria-label={name} aria-busy={status === "starting" || status === "loading"}>
  {#if src && (status === "loading" || status === "ready" || status === "silent")}
    {#key src}
      <!-- Without the right to navigate the top page: a link in the plugin must not take the panel away. -->
      <iframe bind:this={frame} {src} title={name} class={{ still, waits: status !== "ready" }} inert={status !== "ready"}
        sandbox="allow-scripts allow-same-origin allow-forms allow-modals allow-popups allow-popups-to-escape-sandbox allow-downloads"></iframe>
    {/key}
  {/if}
  {#if status === "starting"}
    <div class="place"><Waiting title={error ? T(`Плагин «${name}» перезапускается`, `The plugin "${name}" starts again`) : T(`Плагин «${name}» запускается`, `The plugin "${name}" is starting`)} text={error ?? ""} /></div>
  {:else if status === "loading"}
    <div class="place"><Waiting title={T("Страница плагина загружается", "The page of the plugin is loading")} /></div>
  {:else if stopped}
    <div class="place">
      <div class={["box", status]} role="status">
        <span class="dot"></span>
        <h2>{stopped.title}</h2>
        {#if stopped.text}<p>{stopped.text}</p>{/if}
        {#if error}<p class="reason">{error}</p>{/if}
        {#if status !== "foreign"}
          <div class="actions">
            {#if status === "off"}<Button variant="primary" disabled={busy} onclick={onenable}>{T("Включить", "Turn on")}</Button>
            {:else if status === "failed"}<Button variant="primary" disabled={busy} onclick={onrestart}>{T("Запустить снова", "Start again")}</Button>
            {:else if status === "silent"}<Button variant="primary" onclick={onreload}>{T("Загрузить снова", "Load again")}</Button>{/if}
            <Button onclick={onsettings}>{T("Настройки плагинов", "Plugin settings")}</Button>
          </div>
        {/if}
      </div>
    </div>
  {/if}
</section>

<style>
  section { position: relative; width: 100%; height: 100%; min-height: 0; background: var(--bg); }
  iframe { display: block; width: 100%; height: 100%; border: 0; }
  .still { pointer-events: none; }
  /* It loads in its place and shows when it has the colours of the panel: no white flash in a dark panel. */
  .waits { visibility: hidden; }
  .place { position: absolute; inset: 0; overflow: auto; display: flex; padding: 24px 16px; }
  .place > :global(*) { margin: auto; }
  .box { display: flex; flex-direction: column; align-items: center; gap: 10px; max-width: 560px; text-align: center; }
  .dot { width: 12px; height: 12px; border-radius: 50%; background: var(--st-off); }
  .failed .dot, .incompatible .dot, .silent .dot { background: var(--fail-ring); }
  .consent .dot, .foreign .dot { background: var(--wait-ring); }
  h2 { margin: 6px 0 0; font-size: 17px; font-weight: 700; overflow-wrap: anywhere; }
  p { margin: 0; font-size: 13.5px; line-height: 1.5; color: var(--muted); max-width: 52ch; }
  .reason { padding: 8px 12px; border-radius: 8px; background: var(--tl-err-bg); color: var(--fail-text); font-size: 12.5px; overflow-wrap: anywhere; }
  .actions { display: flex; flex-wrap: wrap; justify-content: center; gap: 8px; margin-top: 8px; }
</style>
