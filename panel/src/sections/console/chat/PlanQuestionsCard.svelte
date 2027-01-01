<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import Field from "./Field.svelte";
  import Markdown from "./Markdown.svelte";

  export interface PlanPrLink {
    number: number;
    url: string;
  }

  /**
   * Open questions of a plan shown directly in the planner chat feed.
   * Each question renders in full with Markdown and its own answer field, while the regular chat input remains available.
   */
  interface Props {
    questions: string[];
    pr?: PlanPrLink | null | undefined;
    sending?: boolean;
    /** True while the planner is already running to apply the user's answers and update the plan. */
    updating?: boolean;
    error?: string;
    readOnly?: boolean;
    /** Optional prefilled drafts (used for restoring drafts or Storybook states). */
    initialAnswers?: string[];
    onsend?: ((text: string) => void | string | null | Promise<void | string | null>) | undefined;
    onlink?: ((href: string, outside: boolean) => void) | undefined;
  }

  let {
    questions,
    pr = null,
    sending = false,
    updating = false,
    error = "",
    readOnly = false,
    initialAnswers = [],
    onsend,
    onlink,
  }: Props = $props();

  let card = $state<HTMLElement>();
  let edits = $state<Record<number, string>>({});
  let localSending = $state(false);
  let localError = $state("");

  const signature = $derived(questions.join("\0"));
  let lastSignature = "";
  $effect(() => {
    if (signature !== lastSignature) {
      lastSignature = signature;
      edits = {};
      localError = "";
    }
  });

  const interactive = $derived(!readOnly && !updating);
  const busy = $derived(sending || localSending);
  const shownError = $derived(error || localError);
  const single = $derived(questions.length === 1);
  const answerOf = (index: number): string => edits[index] ?? initialAnswers[index] ?? "";
  const hasAnswer = $derived(questions.some((_, index) => answerOf(index).trim().length > 0));
  const touch = typeof matchMedia === "function" ? matchMedia("(pointer: coarse)").matches : false;

  const handleLink = (href: string, outside: boolean) => {
    onlink?.(href, outside);
  };

  function setAnswer(index: number, value: string) {
    edits = { ...edits, [index]: value };
    if (localError) localError = "";
  }

  function formatAnswers(): string {
    if (single) return answerOf(0).trim();
    const parts: string[] = [];
    for (let i = 0; i < questions.length; i++) {
      const text = answerOf(i).trim();
      if (text) parts.push(`${i + 1}. ${text}`);
    }
    return parts.join("\n");
  }

  async function send(message: string) {
    if (!interactive || busy || !onsend) return;
    localSending = true;
    localError = "";
    try {
      const failed = await onsend(message);
      if (failed) {
        localError = failed;
      } else {
        edits = {};
      }
    } catch (err) {
      localError = (err as Error).message || T("Сообщение не ушло", "The message was not sent");
    } finally {
      localSending = false;
    }
  }

  function submit() {
    if (!interactive || busy || !hasAnswer) return;
    const message = formatAnswers();
    if (!message) return;
    void send(message);
  }

  function decideAll() {
    if (!interactive || busy) return;
    void send(T("Реши сам", "Decide yourself"));
  }

  function decideOne(index: number) {
    if (!interactive || busy) return;
    setAnswer(index, T("Реши сам", "Decide yourself"));
  }

  function keydown(index: number, event: KeyboardEvent) {
    if (event.key !== "Enter" || event.isComposing) return;
    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey) {
      event.preventDefault();
      if (!event.repeat) submit();
      return;
    }
    if (touch || event.shiftKey || event.altKey) return;
    event.preventDefault();
    if (event.repeat) return;
    if (index < questions.length - 1) {
      const fields = card?.querySelectorAll<HTMLTextAreaElement>(".answer-box textarea");
      fields?.[index + 1]?.focus();
    } else {
      submit();
    }
  }
</script>

{#if questions.length > 0}
  <section
    class={["card", { done: !interactive }]}
    aria-label={single ? T("Вопрос планировщика", "Planner's question") : T("Вопросы планировщика", "Planner's questions")}
    bind:this={card}
  >
    <div class="head">
      <div class="mark">
        {single ? T("Вопрос планировщика", "Planner's question") : T(`Вопросы планировщика (${questions.length})`, `Planner's questions (${questions.length})`)}
      </div>
      {#if pr}
        <a
          class="pr"
          href={pr.url}
          target="_blank"
          rel="noopener noreferrer"
          onclick={(event) => {
            if (!onlink) return;
            event.preventDefault();
            onlink(pr.url, true);
          }}
        >
          PR #{pr.number} ↗
        </a>
      {/if}
    </div>

    <div class="items">
      {#each questions as question, index (index)}
        <div class="item">
          {#if !single}
            <div class="step">{T(`Вопрос ${index + 1} из ${questions.length}`, `Question ${index + 1} of ${questions.length}`)}</div>
          {/if}
          <div class="question" data-quotable>
            <Markdown text={question} onlink={handleLink} />
          </div>
          {#if interactive}
            <div class="answer-row">
              <div class="answer-box">
                <Field
                  lines={single ? 2 : 1}
                  disabled={busy}
                  placeholder={T("Ваш ответ…", "Your answer…")}
                  aria-label={single ? T("Ответ на вопрос планировщика", "Answer to the planner's question") : T(`Ответ на вопрос ${index + 1}`, `Answer to question ${index + 1}`)}
                  bind:value={() => answerOf(index), (text) => setAnswer(index, text)}
                  onkeydown={(event) => keydown(index, event)}
                />
              </div>
              {#if !single && !answerOf(index).trim()}
                <Button size="s" variant="quiet" class="decide-one" disabled={busy} onclick={() => decideOne(index)}>
                  {T("Реши сам", "Decide yourself")}
                </Button>
              {/if}
            </div>
          {/if}
        </div>
      {/each}
    </div>

    {#if updating}
      <div class="status" role="status">{T("Планировщик обновляет план…", "The planner is updating the plan…")}</div>
    {:else if busy}
      <div class="status" role="status">{T("Отправляю ответ…", "Sending answer…")}</div>
    {/if}

    {#if shownError}
      <div class="error" role="alert">{shownError}</div>
    {/if}

    {#if interactive}
      <div class="foot">
        <span class="hint">{T("Можно ответить здесь или в поле чата ниже", "Answer here or in the chat box below")}</span>
        <div class="buttons">
          <Button size="s" disabled={busy} onclick={decideAll}>{T("Реши сам", "Decide yourself")}</Button>
          <Button size="s" variant="primary" disabled={!hasAnswer || busy} onclick={submit}>{T("Ответить", "Answer")}</Button>
        </div>
      </div>
    {/if}
  </section>
{/if}

<style>
  .card {
    flex: none;
    margin-left: 30px;
    background: var(--surface);
    border-radius: 10px;
    box-shadow: 0 0 0 1.5px var(--wait-ring);
    padding: 12px 14px;
    display: flex;
    flex-direction: column;
    gap: 10px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .done {
    box-shadow: 0 0 0 1px var(--line-strong);
  }
  .head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    flex-wrap: wrap;
  }
  .mark {
    align-self: flex-start;
    background: var(--wait-fill);
    color: var(--wait-text);
    border-radius: 4px;
    padding: 1px 6px;
    font-size: 11.5px;
    font-weight: 600;
  }
  .done .mark {
    background: var(--surface-2);
    color: var(--muted);
  }
  .pr {
    font-size: 12px;
    font-weight: 500;
    color: var(--muted);
    text-decoration: none;
    border-radius: 6px;
    padding: 2px 6px;
  }
  .pr:hover {
    background: var(--soft-hover);
    color: var(--ink);
  }
  .items {
    display: flex;
    flex-direction: column;
    gap: 12px;
  }
  .item {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .item + .item {
    border-top: 1px solid var(--line);
    padding-top: 10px;
  }
  .step {
    font-size: 11.5px;
    font-weight: 600;
    color: var(--muted);
  }
  .question {
    font-size: 13.5px;
    line-height: 1.55;
    color: var(--ink);
  }
  .answer-row {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .answer-box {
    padding: 4px 2px;
    border: 1px solid var(--line-strong);
    border-radius: 6px;
    font-size: 13px;
    line-height: 20px;
    background: var(--surface);
  }
  .answer-box:focus-within {
    border-color: var(--run);
    outline: 2px solid var(--run);
    outline-offset: -1px;
  }
  .answer-row :global(.decide-one) {
    align-self: flex-start;
    padding: 1px 6px;
    min-height: 0;
    font-size: 12px;
  }
  .status {
    font-size: 12.5px;
    color: var(--muted);
  }
  .error {
    font-size: 12.5px;
    color: var(--w-fail);
  }
  .foot {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    flex-wrap: wrap;
    padding-top: 2px;
  }
  .hint {
    font-size: 12px;
    color: var(--muted);
  }
  .buttons {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-left: auto;
  }
  :global([data-phone]) .card {
    margin-left: 0;
  }
  :global([data-phone]) .pr {
    display: inline-flex;
    align-items: center;
    min-height: var(--tap);
  }
  :global([data-phone]) .answer-box {
    padding: 8px 4px;
  }
  :global([data-phone]) .answer-row :global(.decide-one) {
    min-height: var(--tap);
  }
</style>
