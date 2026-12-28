<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import Dialog from "../../../kit/Dialog.svelte";
  import { toastError } from "../../../kit/toast.svelte.ts";
  import { time } from "../../../lib/format.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import { Markdown } from "../../console/index.ts";
  import { indentJson, MAX_MARKDOWN, noResult, refusalText, type RunAnswer } from "../model/result.ts";

  /** The result of a run of a plugin's agent, its attempt and why the last one failed. The text is of a stranger: it never becomes markup. */
  interface Props {
    title: string;
    /** Null until the first answer. */
    run: RunAnswer | null;
    /** Why it could not be read. */
    failure?: string;
    onclose: () => void;
  }
  let { title, run, failure = "", onclose }: Props = $props();
  const SHOWN_MS = 1500;
  const FORMATS = { json: "JSON", markdown: "Markdown", text: "" };

  const long = $derived(run?.format === "markdown" && (run.result?.length ?? 0) > MAX_MARKDOWN);
  const facts = $derived(run ? [
    run.attempt ? T(`Попытка ${run.attempt} из ${run.attempts}`, `Attempt ${run.attempt} of ${run.attempts}`) : T("Агент ещё не начинал", "The agent has not begun"),
    run.result === null ? "" : FORMATS[run.format],
  ].filter(Boolean).join(" · ") : "");

  let copied = $state(false);
  let timer: ReturnType<typeof setTimeout> | undefined;
  /** As the agent gave it, not as it is shown. */
  async function copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(run!.result!);
    } catch {
      return toastError(T("Не удалось скопировать", "Could not copy"));
    }
    copied = true;
    clearTimeout(timer);
    timer = setTimeout(() => (copied = false), SHOWN_MS);
  }
</script>

<Dialog {title} width={980} tall {onclose}>
  {#if run}
    <div class="facts">
      <span>{facts}</span>
      {#if run.result !== null}<Button size="s" onclick={copy}>{copied ? T("Скопировано", "Copied") : T("Копировать", "Copy")}</Button>{/if}
    </div>
  {/if}
  <div class="body">
    {#if failure}<p class="failure" role="alert">{T("Не удалось прочитать результат: ", "Could not read the result: ")}{failure}</p>{/if}
    {#if !run}
      {#if !failure}<p role="status">{T("Загрузка…", "Loading…")}</p>{/if}
    {:else}
      {#if run.refusal}
        <div class="refusal">
          <b>{T("Последний отказ: ", "Last refusal: ")}{refusalText(run.refusal.kind)}</b><span>{time(run.refusal.at)}</span>
          <div>{run.refusal.reason}</div>
        </div>
      {/if}
      {#if run.result === null}
        <p>{noResult(run)}</p>
      {:else if !run.result}
        <p>{T("Результат пустой.", "The result is empty.")}</p>
      {:else if run.format === "markdown" && !long}
        <div class="text"><Markdown text={run.result} onlink={(href) => void window.open(href, "_blank", "noopener,noreferrer")} /></div>
      {:else}
        {#if long}<p>{T("Текст большой, поэтому показан без разметки.", "The text is long, so it is shown without its markup.")}</p>{/if}
        <pre>{run.format === "json" ? indentJson(run.result) : run.result}</pre>
      {/if}
    {/if}
  </div>
</Dialog>

<style>
  .facts { display: flex; align-items: center; justify-content: space-between; gap: 6px 12px; flex-wrap: wrap; min-height: 48px; padding: 8px 20px; border-bottom: 1px solid var(--line); font-size: 13px; color: var(--muted); }
  .body { flex: 1; min-height: 0; overflow-y: auto; overscroll-behavior: contain; padding: 16px 20px 24px; display: flex; flex-direction: column; gap: 12px; background: var(--bg); }
  .body > p { color: var(--muted); }
  .body > .failure { color: var(--w-fail); overflow-wrap: anywhere; }
  .refusal { flex: none; font-size: 13px; line-height: 1.45; color: var(--ink-2); background: var(--tl-warn-bg); border-radius: 8px; padding: 10px 12px; }
  .refusal b { font-weight: 600; color: var(--st-warn); }
  .refusal span { margin-left: 8px; font-size: 12px; color: var(--muted); }
  .refusal div { white-space: pre-wrap; overflow-wrap: anywhere; max-height: 180px; overflow-y: auto; }
  .text { font-size: 14px; line-height: 1.55; max-width: 820px; color: var(--ink); }
  .text :global(p) { font-size: inherit; line-height: inherit; color: inherit; }
  pre { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; font-family: var(--mono); font-size: 12.5px; line-height: 1.5; }
  :global([data-phone]) .facts { padding: 8px 16px; }
  :global([data-phone]) .body { padding: 12px 12px 16px; }
</style>
