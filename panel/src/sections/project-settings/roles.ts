// The row of a role: a tool, one of its models and an effort. The lists come with the config.
import type { ListOption } from "../../kit/ListBox.svelte";
import { T } from "../../lib/lang.svelte.ts";
import type { ConfigAnswer, ConfigField, RoleTool } from "./types.ts";

/** provider/model format validation. */
const PROVIDER_MODEL = /^[A-Za-z0-9][\w.-]*\/[\w.:@+/-]+$/;

export const roleParts = ({ controls }: ConfigField) => ({
  tool: controls.find(({ kind }) => kind === "tool"),
  model: controls.find(({ kind }) => kind === "model"),
  effort: controls.find(({ kind }) => kind === "effort"),
});

export const findTool = (config: ConfigAnswer, id: string): RoleTool | undefined => config.models?.tools?.find((tool) => tool.id === id);
export const toolName = (config: ConfigAnswer, id: string): string => findTool(config, id)?.name ?? id;
/** The file names a tool that Takt does not have. */
export const isGone = (config: ConfigAnswer, id: string): boolean => !!config.models?.tools?.length && !findTool(config, id);

/** Whether a CLI is shown in the role tool selector: hide uninstalled/disabled CLIs unless currently saved. */
export const isVisibleTool = (tool: RoleTool, selectedId: string): boolean =>
  tool.id === selectedId || (tool.state !== "missing" && tool.state !== "off");

const provider = (model: string, fallback: string): string => (model.includes("/") ? model.split("/")[0]! : fallback);

export function modelsOf(config: ConfigAnswer, id: string): ListOption[] {
  const tool = findTool(config, id);
  const grouped = tool?.model_format === "provider/model";
  const useOpencodeFallback = tool?.models_source === "opencode" && !!config.models?.opencode?.length;
  const raw = tool?.models.length ? tool.models : useOpencodeFallback ? config.models!.opencode! : [];
  return raw.map((value) => ({
    value,
    label: tool?.model_labels?.[value] ?? value,
    ...(grouped && { group: provider(value, id) }),
  }));
}

export function effortsOf(config: ConfigAnswer, id: string): string[] | null {
  const tool = findTool(config, id);
  return tool ? tool.efforts ?? null : !config.models?.tools?.length && config.efforts.length ? config.efforts : null;
}

/** An empty model is the tool's own default, unless the tool uses fixed required models. */
export function modelLabel(config: ConfigAnswer, id: string, model: string, required = false): string {
  const tool = findTool(config, id);
  if (model) return tool?.model_labels?.[model] ?? model;
  if (tool?.models_fixed && required) return T("выберите модель", "choose a model");
  return T(`по умолчанию ${toolName(config, id)}`, `${toolName(config, id)} default`);
}

/** A provider/model CLI with a populated list flags unlisted models as doubtful; fixed-model CLIs require a non-empty model. */
export function isKnown(config: ConfigAnswer, id: string, model: string): boolean {
  const tool = findTool(config, id);
  if (tool?.models_fixed) return model !== "";
  if (tool?.model_format === "provider/model") {
    const list = tool.models.length ? tool.models : (tool.models_source === "opencode" ? config.models?.opencode : undefined);
    return !model || !list?.length || list.includes(model);
  }
  return true;
}

export const canTake = (tool: RoleTool | undefined) =>
  tool?.models_fixed ? false : tool?.model_format === "provider/model" ? (text: string) => PROVIDER_MODEL.test(text) : true;

/** Why the role cannot use the tool; empty when it can. */
export function refusal(tool: RoleTool, needs: { session: boolean; review: boolean }): string {
  const { name, why } = tool;
  if (tool.state !== "ok") return T(`${name}: ${why}. Подключите в настройках Takt → «Инструменты»`, `${name}: ${why}. Connect it in Takt settings → “Tools”`);
  if (needs.session && !tool.session)
    return tool.custom ? T(`${name}: нужна команда продолжения — добавьте её в «Инструменты»`, `${name}: needs a continuation command — add it in “Tools”`)
      : T(`${name}: появится с запуском сессий на других CLI`, `${name}: comes with sessions on other CLIs`);
  return needs.review && tool.reviews === false ? T(`${name} не может быть ревьюером`, `${name} cannot be the reviewer`) : "";
}

/** Session hint supplied by tool metadata (or generic hint for user-added custom CLIs). */
export function sessionHint(tool: RoleTool | undefined): string {
  if (!tool) return "";
  if (tool.session_hint) return tool.session_hint;
  if (tool.custom) {
    return T("На своём CLI Takt не ограничивает запись и не запускает хуки; правка задачи приходит со следующим ходом. Ответ — последние строки вывода; без id сессии в выводе следующий ход получает краткую историю разговора.",
      "On a CLI you added Takt sets no write limits and runs no hooks; an amendment comes with the next turn. The answer is the last lines of the output; without a session id in the output the next turn gets a short history.");
  }
  return "";
}
