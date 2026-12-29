<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import Choices from "../../../kit/Choices.svelte";
  import ListBox from "../../../kit/ListBox.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import { cliOptions, cliText, decided, modelOptions, refusal, startOf, type AgentLevel, type CliChoice } from "./agentCli.ts";
  import type { Tool } from "../types.ts";

  /** What an agent of a plugin runs on, and the choice of the user in place of that of the plugin. */
  interface Props {
    /** The name of the agent for the user. */
    title: string;
    level: AgentLevel;
    /** The list of the plugin, in the order of its choice. */
    runsOn: CliChoice[];
    chosen?: CliChoice | null;
    /** Null until the CLIs are checked. */
    tools: Tool[] | null;
    /** Why there is no list of CLIs. */
    toolsError?: string;
    /** The fields are open. */
    open?: boolean;
    /** Null gives the decision back to the plugin; a text is a refusal. */
    onchange: (value: CliChoice | null) => Promise<string | void> | void;
  }
  let { title, level, runsOn, chosen = null, tools, toolsError = "", open = $bindable(false), onchange }: Props = $props();
  const FEW = 8;

  /** The new value shows at once and goes back after a refusal. */
  let value = $derived(chosen);
  let refused = $state("");
  const own = $derived(tools && decided(tools, runsOn, level));
  const now = $derived(value ?? own ?? null);
  const tool = $derived(value && tools?.find(({ id }) => id === value!.cli));
  const problem = $derived.by(() => {
    if (!tools) return "";
    if (value) {
      const reason = refusal(tools, value.cli, level);
      return reason && T(`Новые запуски не начнутся. ${reason}`, `New runs will not start. ${reason}`);
    }
    return own ? "" : T("Агенту сейчас не на чем работать. ", "The agent has nothing to run on now. ") + runsOn.map(({ cli }) => refusal(tools, cli, level)).join("; ");
  });
  /** The CLI does not list its models. */
  const typed = $derived(!!tool && !tool.models.length && !tool.models_fixed && tool.model_format !== "provider/model");

  async function set(next: CliChoice | null): Promise<void> {
    value = next;
    refused = (await onchange(next)) || "";
    if (refused) value = chosen;
  }
</script>

<div class="agent-cli">
  <div class="line">
    <span class="now">
      {T("Работает на: ", "Runs on: ")}{#if now}<b>{cliText(tools ?? [], now)}</b>{:else if tools}<b>—</b>{/if}
      {#if now}<span class="who">{value ? T("ваш выбор", "your choice") : T("как решил плагин", "as the plugin decided")}</span>{/if}
      {#if !tools}<span role="status">{toolsError || T("проверяю CLI…", "checking the CLIs…")}</span>{/if}
    </span>
    {#if tools}
      <Button variant="link" aria-expanded={open} aria-label={open ? T(`Свернуть выбор CLI: ${title}`, `Close the choice of a CLI: ${title}`) : T(`Изменить CLI: ${title}`, `Change the CLI: ${title}`)}
        onclick={() => (open = !open)}>{open ? T("Свернуть", "Close") : T("Изменить", "Change")}</Button>
    {/if}
  </div>
  {#if problem}<p class="problem">{problem}</p>{/if}
  {#if open && tools}
    <div class="fields">
      <div class="line">
        <span class="name">CLI</span>
        <Choices label="{title} — CLI" options={cliOptions(tools, level, value?.cli ?? "")} value={value?.cli ?? ""} onchange={(cli) => set(cli ? startOf(runsOn, cli) : null)} />
      </div>
      {#if value && tool}
        <div class="line">
          <span class="name">{T("модель", "model")}</span>
          {#if typed}
            <input type="text" value={value.model} placeholder={T(`по умолчанию ${tool.name}`, `${tool.name} default`)} maxlength="200" spellcheck="false" autocomplete="off"
              aria-label="{title} — {T('модель', 'model')}" onchange={(event) => set({ ...value!, model: event.currentTarget.value.trim() })} />
          {:else}
            {#key tool.id}
              <ListBox label="{title} — {T('модель', 'model')}" options={modelOptions(tool, value.model)} value={value.model} mono={tool.model_format !== "alias"}
                search={tool.models.length > FEW ? T("Найти модель или провайдера", "Find a model or provider") : undefined} free={!tool.models_fixed}
                note={tool.models_error ? T("Список моделей недоступен: ", "Model list unavailable: ") + tool.models_error : ""}
                empty={(query) => T(`Нет моделей по запросу «${query}»`, `No models match “${query}”`)} onchange={(model) => set({ ...value!, model })} />
            {/key}
          {/if}
        </div>
        {#if tool.efforts?.length}
          <div class="line">
            <span class="name">effort</span>
            <Choices label="{title} — effort" options={["", ...tool.efforts].map((effort) => ({ value: effort, label: effort || T("по умолчанию", "default") }))} value={value.effort}
              onchange={(effort) => set({ ...value!, effort })} />
          </div>
        {/if}
      {/if}
      <p>{T("Действует на новые запуски; уже поставленные в очередь идут со своими значениями.", "Applies to new runs; those already in the queue keep their values.")}</p>
    </div>
  {/if}
  {#if refused}<p class="refused" role="alert">{refused}</p>{/if}
</div>

<style>
  .agent-cli { display: flex; flex-direction: column; gap: 6px; font-size: 12.5px; color: var(--muted); }
  .line { display: flex; align-items: center; gap: 4px 8px; flex-wrap: wrap; }
  .now { min-width: 0; overflow-wrap: anywhere; }
  b { font-weight: 600; color: var(--ink-2); }
  .who { margin-left: 6px; font-size: 11px; font-weight: 600; background: var(--line); border-radius: 4px; padding: 1px 6px; white-space: nowrap; }
  .fields { display: flex; flex-direction: column; gap: 8px; border-left: 2px solid var(--rule); padding: 4px 0 4px 12px; }
  .name { flex: none; width: 60px; }
  input { width: 240px; height: 32px; padding: 0 10px; font-family: var(--mono); font-size: 12.5px; }
  p { margin: 0; color: var(--faint); }
  .problem { color: var(--st-warn); overflow-wrap: anywhere; }
  .refused { color: var(--w-fail); overflow-wrap: anywhere; }
  :global([data-phone]) .fields .line { row-gap: 4px; max-width: 100%; }
  :global([data-phone]) .name { width: 100%; }
  :global([data-phone]) input { width: 100%; height: var(--tap); }
</style>
