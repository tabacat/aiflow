<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { toast } from "../../../kit/toast.svelte.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import SelectionQuote, { type SelectionRect } from "../chat/SelectionQuote.svelte";
  import Typed from "../chat/Typed.svelte";

  const { Story } = defineMeta({
    title: "Console/Selection quote",
    component: SelectionQuote,
    parameters: { layout: "fullscreen" },
    args: {
      rect: { left: 168, top: 108, right: 412, bottom: 130 },
      onquote: () => toast(T("Цитата вставлена в поле ввода", "Quote inserted into the input")),
      onclose: () => undefined,
    },
  });
</script>

<script lang="ts">
  let liveRect = $state<SelectionRect | null>(null);
  let liveText = $state("");
  let draft = $state("");
  let feed = $state<HTMLElement>();

  function readSelection() {
    const selection = window.getSelection();
    if (!selection || selection.isCollapsed || !feed) {
      liveRect = null;
      liveText = "";
      return;
    }
    const text = selection.toString().trim();
    if (!text) {
      liveRect = null;
      liveText = "";
      return;
    }
    const range = selection.getRangeAt(0);
    if (!feed.contains(range.commonAncestorContainer)) {
      liveRect = null;
      liveText = "";
      return;
    }
    const box = range.getBoundingClientRect();
    if (!box.width && !box.height) {
      liveRect = null;
      liveText = "";
      return;
    }
    liveRect = { left: box.left, top: box.top, right: box.right, bottom: box.bottom };
    liveText = text;
  }

  function applyQuote() {
    if (!liveText) return;
    const quoted = liveText.split(/\r?\n/).map((line) => `> ${line}`).join("\n");
    draft = draft.trim() ? `${draft.trimEnd()}\n\n${quoted}\n\n` : `${quoted}\n\n`;
    window.getSelection()?.removeAllRanges();
    liveRect = null;
    liveText = "";
  }
</script>

<Story name="Above selection">
  {#snippet template()}
    <div class="stage">
      <div class="message">
        <div class="role"><span class="avatar">П</span><span class="who">{T("Планировщик", "Planner")}</span></div>
        <div class="said">
          {T("Причина сбоя найдена: ", "The cause of the failure was found: ")}<mark>{T("MSBuild исключает каталоги с точкой при использовании Update", "MSBuild excludes dot-prefixed folders when using Update")}</mark>{T(", поэтому манифесты не попадают в пакет.", ", so the manifests are omitted from the package.")}
        </div>
      </div>
      <SelectionQuote rect={{ left: 215, top: 82, right: 560, bottom: 104 }}
        onquote={() => toast(T("Цитата вставлена", "Quote inserted"))} onclose={() => undefined} />
    </div>
  {/snippet}
</Story>

<Story name="Below selection (near top edge)">
  {#snippet template()}
    <div class="stage tight">
      <div class="message">
        <div class="said">
          <mark>{T("Выделенный фрагмент у верхнего края окна", "Selected text near the top edge of the viewport")}</mark>{T(" — кнопка автоматически переворачивается вниз.", " — the button flips below automatically.")}
        </div>
      </div>
      <SelectionQuote rect={{ left: 60, top: 10, right: 340, bottom: 32 }}
        onquote={() => toast(T("Цитата вставлена", "Quote inserted"))} onclose={() => undefined} />
    </div>
  {/snippet}
</Story>

<Story name="On user message">
  {#snippet template()}
    <div class="stage">
      <div class="own">
        <div class="bubble">
          {T("Сделай так, чтобы ", "Make it so that ")}<mark>{T("при выделении текста в сообщении показывалась кнопка цитирования", "selecting text in a message shows a floating quote button")}</mark>{T(".", ".")}
        </div>
      </div>
      <SelectionQuote rect={{ left: 260, top: 68, right: 580, bottom: 90 }}
        onquote={() => toast(T("Цитата вставлена", "Quote inserted"))} onclose={() => undefined} />
    </div>
  {/snippet}
</Story>

<Story name="Interactive (select text in a message)">
  {#snippet template()}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div class="stage" onmouseup={readSelection} onkeyup={readSelection}>
      <div class="feed" bind:this={feed}>
        <div class="message">
          <div class="role"><span class="avatar">П</span><span class="who">{T("Планировщик", "Planner")}</span></div>
          <div class="said">
            {T("Выделите любой фрагмент этого текста, чтобы увидеть всплывающую кнопку цитирования. Можно выделить одну строку или несколько строк сразу.", "Select any part of this text to see the floating quote button. You can select one line or multiple lines at once.")}
          </div>
        </div>
        <div class="own">
          <div class="bubble">
            {T("В сообщении пользователя выделение тоже работает и вставляет цитату в поле ввода.", "Selection works inside user messages too and inserts the quote into the input.")}
          </div>
        </div>
      </div>

      <div class="composer">
        <div class="label">{T("Предпросмотр поля ввода", "Composer preview")}</div>
        <div class="preview">
          {#if draft}<Typed text={draft} />{:else}<span class="placeholder">{T("Выделите текст выше и нажмите «Цитировать»…", "Select text above and click “Quote”…")}</span>{/if}
        </div>
      </div>

      {#if liveRect}
        <SelectionQuote rect={liveRect} onquote={applyQuote} onclose={() => { liveRect = null; }} />
      {/if}
    </div>
  {/snippet}
</Story>

<style>
  .stage { min-height: 360px; padding: 56px 32px 28px; background: var(--bg); font-size: 13.5px; line-height: 1.55; display: flex; flex-direction: column; gap: 18px; }
  .stage.tight { padding-top: 10px; }
  .feed { display: flex; flex-direction: column; gap: 14px; max-width: 680px; }
  .message { display: flex; flex-direction: column; gap: 6px; max-width: 680px; }
  .role { display: flex; align-items: center; gap: 8px; font-size: 12.5px; }
  .avatar { width: 22px; height: 22px; border-radius: 50%; background: var(--goal); color: var(--on-goal); font-size: 11.5px; font-weight: 650; display: inline-flex; align-items: center; justify-content: center; }
  .who { font-weight: 600; }
  .said { padding-left: 30px; color: var(--ink); }
  .own { display: flex; justify-content: flex-end; max-width: 680px; }
  .bubble { max-width: 82%; background: var(--tip-bg); color: var(--tip-ink); border-radius: 14px 14px 4px 14px; padding: 8px 12px; }
  mark { background: color-mix(in srgb, var(--run) 24%, transparent); color: inherit; border-radius: 2px; padding: 1px 0; }
  .composer { max-width: 680px; background: var(--surface); border-radius: 14px; box-shadow: 0 0 0 1px var(--line-strong); padding: 10px 14px; display: flex; flex-direction: column; gap: 6px; }
  .label { font-size: 11.5px; color: var(--faint); }
  .preview { min-height: 48px; color: var(--ink); }
  .placeholder { color: var(--faint); }
</style>
