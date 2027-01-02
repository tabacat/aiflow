<script lang="ts">
  import { tip } from "../../../kit/tip.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import Glyph from "../Glyph.svelte";
  import Dots from "./Dots.svelte";
  import { normalizeToolPath, toolArgument, toolCommand, toolReadPath } from "./feed.ts";
  import type { ToolEvent } from "./types.ts";

  /** A call of a tool and its result. A long output opens at its end; `whole` shows all of it. */
  interface Props {
    tool: ToolEvent;
    open: boolean;
    whole: boolean;
    ontoggle: () => void;
    onwhole: () => void;
    onopenfile?: ((path: string) => void) | undefined;
  }
  let { tool, open, whole, ontoggle, onwhole, onopenfile }: Props = $props();
  const TAIL = 400;
  const diff = $derived(tool.diff ?? []);
  const output = $derived(tool.output ?? "");
  const arg = $derived(toolArgument(tool));
  const fullCommand = $derived(toolCommand(tool));
  const readPath = $derived(toolReadPath(tool));
  const clickablePath = $derived(readPath && onopenfile ? readPath : null);
  const collapsedTip = $derived(!open && fullCommand ? fullCommand : "");
  /** The title of a command can be its description: then the open card shows the command. */
  const command = $derived(typeof tool.input?.command === "string" && tool.input.command !== tool.title ? tool.input.command : "");
  const headText = $derived(open && fullCommand && !command ? fullCommand : arg);
  const firstLine = $derived(output.split("\n").find((line) => line.trim()) ?? "");
  const lines = $derived(open ? output.replace(/\n$/, "").split("\n") : []);
  const cut = $derived(lines.length > TAIL && !whole);
  const sum = (key: "added" | "removed") => diff.reduce((all, file) => all + (file[key] || 0), 0);

  const lineKind = (line: string): string => (line.startsWith("+") ? "added" : line.startsWith("-") ? "removed" : line.startsWith("@@") ? "place" : "");
</script>

<div class={["card", { open, failed: tool.status === "error" }]}>
  {#if clickablePath}
    <div class="head head-split">
      <button type="button" class="head-toggle" aria-expanded={open} onclick={ontoggle}>
        <span class="chevron"><Glyph name="unfold" /></span>
        <span class="name">{tool.name || T("Команда", "Command")}</span>
      </button>
      <button type="button" class="file-link" onclick={() => onopenfile?.(clickablePath)} title={clickablePath}>
        <code>{arg || clickablePath}</code>
      </button>
      <button type="button" class="head-tail" tabindex="-1" aria-hidden="true" onclick={ontoggle}>
        {#if tool.status === "running"}<Dots label={T("идёт", "running")} />{/if}
        <span class="side">
          {#if diff.length}<span class="plus">+{sum("added")}</span>{" "}<span class="minus">−{sum("removed")}</span>{:else}{firstLine}{/if}
        </span>
      </button>
    </div>
  {:else}
    <button type="button" class="head" aria-expanded={open} onclick={ontoggle} {@attach tip(() => collapsedTip, ".card")}>
      <span class="chevron"><Glyph name="unfold" /></span>
      <span class="name">{tool.name || T("Команда", "Command")}</span>
      <code>{headText}</code>
      {#if tool.status === "running"}<Dots label={T("идёт", "running")} />{/if}
      <span class="side">
        {#if diff.length}<span class="plus">+{sum("added")}</span>{" "}<span class="minus">−{sum("removed")}</span>{:else}{firstLine}{/if}
      </span>
    </button>
  {/if}
  {#if open}
    <div class="body">
      {#if command}<pre class="command">{command}</pre>{/if}
      {#if diff.length}
        {#each diff as file, i (i)}
          <div class="path">{normalizeToolPath(file.path)}</div>
          {#if file.patch}<pre class="diff">{#each file.patch.replace(/\n$/, "").split("\n") as line, n (n)}{#if n}{"\n"}{/if}<span class={lineKind(line)}>{line}</span>{/each}</pre>{/if}
        {/each}
      {:else if !output.trim()}
        <div class="none">{T("без вывода", "no output")}</div>
      {:else}
        {#if cut}
          <button type="button" class="all" onclick={onwhole}>{T(`показать всё (${lines.length} строк)`, `show all (${lines.length} lines)`)}</button>
        {/if}
        <pre>{(cut ? lines.slice(-TAIL) : lines).join("\n")}</pre>
      {/if}
    </div>
  {/if}
</div>

<style>
  .card { flex: none; margin-left: 30px; background: var(--surface); border-radius: 8px; box-shadow: 0 0 0 1px var(--line-strong); overflow: hidden; }
  .failed { box-shadow: 0 0 0 1px var(--fail-line); }
  button { font: inherit; color: var(--ink); cursor: pointer; }
  .head {
    display: flex; align-items: center; gap: 8px; width: 100%; min-height: 32px; padding: 0 10px; border: 0; background: transparent; font-size: 12.5px;
    line-height: normal; text-align: left;
  }
  .head:hover { background: var(--soft-hover); }
  .head:focus-visible { outline-offset: -2px; }
  .head-split { padding: 0; gap: 0; }
  .head-toggle, .head-tail {
    display: flex; align-items: center; gap: 8px; min-height: 32px; border: 0; background: transparent; font-size: inherit; line-height: normal; text-align: left;
  }
  .head-toggle { flex: none; padding: 0 8px 0 10px; }
  .head-tail { flex: 1 0 auto; min-width: 0; justify-content: flex-end; padding: 0 10px 0 8px; }
  .head-toggle:focus-visible { outline-offset: -2px; }
  .file-link {
    display: inline-flex; align-items: center; flex: 0 1 auto; min-width: 0; max-width: 100%; padding: 2px 4px; margin: 0 -4px; border: 0; border-radius: 4px;
    background: transparent; text-align: left;
  }
  .file-link code { text-decoration: underline; text-decoration-color: var(--line-strong); text-underline-offset: 2px; }
  .file-link:hover code, .file-link:focus-visible code { color: var(--accent, var(--ink)); text-decoration-color: currentColor; }
  .file-link:focus-visible { outline: 2px solid var(--accent, var(--ink)); outline-offset: 0; }
  .chevron { display: inline-flex; color: var(--muted); transition: transform .12s; }
  .open .chevron { transform: rotate(90deg); }
  .name { flex: none; font-weight: 600; }
  code, .side { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font: 12px/1.4 "JetBrains Mono", var(--mono); }
  code { flex: 1; min-width: 0; color: var(--ink-2); }
  .side { flex: none; max-width: 40%; color: var(--muted); }
  .head-tail .side { max-width: 100%; }
  .open .head { align-items: flex-start; padding-top: 7px; padding-bottom: 7px; }
  .open .head-split { padding-top: 0; padding-bottom: 0; }
  .open .head-split :is(.head-toggle, .head-tail) { align-items: flex-start; padding-top: 7px; padding-bottom: 7px; }
  .open .head-split .file-link { margin-top: 5px; margin-bottom: 5px; }
  .open .head .chevron { margin-top: 2px; }
  .open .head code { white-space: pre-wrap; overflow-wrap: anywhere; text-overflow: clip; }
  .plus { color: var(--ok-text); }
  .minus { color: var(--fail-text); }
  .body { border-top: 1px solid var(--line); max-height: 420px; overflow: auto; }
  pre { margin: 0; padding: 8px 10px; font: 12px/1.45 "JetBrains Mono", var(--mono); white-space: pre-wrap; overflow-wrap: anywhere; color: var(--ink); }
  pre.diff { white-space: pre; overflow-wrap: normal; }
  .command { color: var(--ink-2); background: var(--surface-2); border-bottom: 1px solid var(--line); white-space: pre-wrap; overflow-wrap: anywhere; }
  .diff span { display: inline-block; min-width: 100%; }
  .added { color: var(--ok-text); background: var(--ok-fill); }
  .removed { color: var(--fail-text); background: var(--fail-fill); }
  .place { color: var(--muted); }
  .path { padding: 6px 10px 0; font: 600 12px/1.4 "JetBrains Mono", var(--mono); color: var(--ink-2); }
  .none { padding: 8px 10px; color: var(--muted); font-size: 12.5px; }
  .all { margin: 6px 10px 0; min-height: 24px; padding: 0 8px; font-size: 12px; font-weight: 500; line-height: 1; border: 1px solid var(--line-strong); border-radius: 8px; background: var(--surface); }
  .all:hover { background: var(--surface-2); }
  :global([data-phone]) .card { margin-left: 0; }
  :global([data-phone]) :is(.head, .head-toggle, .head-tail, .all) { min-height: var(--tap); }
</style>
