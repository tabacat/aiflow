<script lang="ts">
  import Choices, { type Choice } from "../../kit/Choices.svelte";
  import ListBox from "../../kit/ListBox.svelte";
  import { clock } from "../../lib/format.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import type { Config } from "./config.svelte.ts";
  import { canTake, effortsOf, findTool, isGone, isKnown, isVisibleTool, modelLabel, modelsOf, refusal, roleParts, sessionHint, toolName } from "./roles.ts";
  import type { ConfigField } from "./types.ts";

  /** Who does the work of a role: the tool, one of its models and an effort. */
  let { config, field }: { config: Config; field: ConfigField } = $props();
  const FEW = 8;

  const answer = $derived(config.answer!);
  const parts = $derived(roleParts(field));
  const model = $derived(parts.model!);
  const id = $derived(config.tool(model));
  const name = $derived(toolName(answer, id));
  const tool = $derived(findTool(answer, id));
  const value = $derived(String(config.value(model.key) ?? ""));
  const known = $derived(answer.models?.tools ?? []);
  const visibleKnown = $derived(known.filter((candidate) => isVisibleTool(candidate, id)));

  const tools = $derived.by((): Choice<string>[] => {
    // The server has no list, and the service may not have it yet: the saved tool is a text.
    if (!parts.tool || !known.length) return [{ value: id, label: name }];
    const needs = { session: !!parts.tool.session, review: parts.tool.key === "reviewer_tool" };
    const list: Choice<string>[] = visibleKnown.map((tool) => {
      const reason = refusal(tool, needs);
      return {
        value: tool.id,
        label: tool.state === "ok" ? tool.name : `${tool.name} · ${tool.why}`,
        title: reason || tool.name,
        off: reason !== "",
        warn: tool.id === id && (tool.state === "missing" || tool.state === "off"),
      };
    });
    if (isGone(answer, id))
      list.push({ value: id, label: `${id} · ${T("нет такого CLI", "no such CLI")}`, off: true, warn: true,
        title: T(`${id}: такого CLI нет в настройках Takt → «Инструменты»`, `${id}: no such CLI in Takt settings → “Tools”`) });
    return list;
  });

  const models = $derived(modelsOf(answer, id));
  const isProviderModel = $derived(tool?.model_format === "provider/model");
  /** The tool does not list its models. */
  const typed = $derived(!tool?.models_fixed && !isProviderModel && !models.length);
  const options = $derived([
    ...(model.required && tool?.models_fixed ? [] : [{ value: "", label: modelLabel(answer, id, "") }]),
    ...models,
    // The file can name a model that is not in the list.
    ...(value && !models.some((option) => option.value === value) ? [{ value, label: value }] : []),
  ]);
  const useOpencodeList = $derived(tool?.models_source === "opencode");
  const loading = $derived(useOpencodeList && !!answer.models?.loading);
  const failure = $derived(!loading && ((useOpencodeList && answer.models?.opencode_error) || tool?.models_error || ""));
  const unavailable = $derived(failure && T("Список моделей недоступен: ", "Model list unavailable: ") + failure);
  const note = $derived(loading ? T("Список моделей обновляется…", "The list of models is being updated…") : unavailable || T(`Модели, доступные в ${name} на этом компьютере`, `Models available in ${name} on this computer`)
    + (tool?.models_at && !tool.models_fixed ? T(" · обновлено в ", " · updated at ") + clock(tool.models_at) : ""));

  const efforts = $derived(effortsOf(answer, id));
  const hint = $derived(parts.tool?.session ? sessionHint(tool) : "");
  const hasReady = $derived(known.some(({ state }) => state === "ok"));
  const missing = $derived(visibleKnown.filter(({ state }) => state !== "ok").map(({ name }) => name).join(", "));
  const several = $derived(missing.includes(", "));
  const noAvailable = $derived(known.length > 0 && !hasReady && !missing);
</script>

<div class="role">
  <div class="line">
    <span class="name">{T("инструмент", "tool")}</span>
    <Choices label="{field.label} — {T('инструмент', 'tool')}" options={tools} value={id} onchange={(next) => config.setTool(field, next)} />
  </div>
  <div class="line models">
    <div class="line">
      <span class="name">{T("модель", "model")}</span>
      {#if typed}
        <input type="text" {value} placeholder={modelLabel(answer, id, "", model.required)} maxlength="200" spellcheck="false" autocomplete="off"
          aria-label="{field.label} — {T('модель', 'model')}" oninput={(event) => config.set(model.key, event.currentTarget.value)} />
      {:else}
        <!-- Another tool has another list: an open one closes. -->
        {#key id}
          <ListBox label="{field.label} — {T('модель', 'model')}" {options} {value} placeholder={modelLabel(answer, id, "", model.required)} mono={tool?.model_format !== "alias"} warn={!isKnown(answer, id, value)}
            search={isProviderModel || models.length > FEW ? T("Найти модель или провайдера", "Find a model or provider") : undefined} free={canTake(tool)} {note}
            empty={(query) => T(`Нет моделей по запросу «${query}»`, `No models match “${query}”`)} onchange={(next) => config.set(model.key, next)} />
        {/key}
      {/if}
    </div>
    {#if parts.effort && efforts}
      {const { key } = $derived(parts.effort)}
      {const effortValue = $derived(String(config.value(key) ?? ""))}
      {const effortOptions = $derived(["", ...efforts].map((effort) => ({ value: effort, label: effort || T("по умолчанию", "default") })))}
      <div class="line">
        <span class="cap">effort</span>
        {#key id}
          <ListBox label="{field.label} — effort" options={effortOptions} value={effortValue}
            placeholder={T("по умолчанию", "default")} onchange={(next) => config.set(key, next)} />
        {/key}
      </div>
    {:else}
      <span class="none">{isGone(answer, id) ? T("нет такого CLI", "no such CLI") : T(`effort у ${name} не настраивается`, `${name} has no effort setting`)}</span>
    {/if}
  </div>
  {#if typed && unavailable}<p class="unavailable">{unavailable}</p>{/if}
  {#if hint}<p>{hint}</p>{/if}
  {#if missing}
    <p>{several ? T(`${missing} пока недоступны: подключите их в настройках Takt, раздел «Инструменты».`, `${missing} are not available yet: connect them in Takt settings, section “Tools”.`)
      : T(`${missing} пока недоступен: подключите его в настройках Takt, раздел «Инструменты».`, `${missing} is not available yet: connect it in Takt settings, section “Tools”.`)}</p>
  {:else if noAvailable}
    <p>{T("Нет доступных CLI: подключите инструмент в настройках Takt, раздел «Инструменты».", "No available CLIs: connect a tool in Takt settings, section “Tools”.")}</p>
  {/if}
</div>

<style>
  .role { display: flex; flex-direction: column; gap: 10px; margin-top: 10px; }
  .line { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
  .models { gap: 10px 24px; }
  .name { flex: none; width: 84px; }
  .name, .cap { font-size: 12.5px; color: var(--muted); }
  input { width: 240px; height: 32px; padding: 0 10px; font-family: var(--mono); font-size: 12.5px; }
  .none, p { font-size: 12.5px; color: var(--faint); }
  p { margin: 0; }
  .unavailable { margin-left: 92px; color: var(--st-warn); }
  /* The names stand over the fields. */
  :global([data-phone]) .line { row-gap: 4px; max-width: 100%; }
  :global([data-phone]) .models { row-gap: 10px; }
  :global([data-phone]) :is(.name, .cap) { width: 100%; }
  :global([data-phone]) .unavailable { margin-left: 0; }
</style>
