// What an agent of a plugin runs on: what the plugin decided and what the user can choose.
import type { Choice } from "../../../kit/Choices.svelte";
import type { ListOption } from "../../../kit/ListBox.svelte";
import { modelName } from "../../../lib/format.ts";
import { T } from "../../../lib/lang.svelte.ts";
import type { Tool } from "../types.ts";

/** An empty model or effort is the default of the CLI. */
export interface CliChoice {
  cli: string;
  model: string;
  effort: string;
}

export type AgentLevel = "read" | "write";

const find = (tools: Tool[], cli: string): Tool | undefined => tools.find(({ id }) => id === cli);

/** Why the CLI cannot run the agent now; empty when it can. */
export function refusal(tools: Tool[], cli: string, level: AgentLevel): string {
  const tool = find(tools, cli);
  if (!tool) return T(`${cli}: такого CLI нет`, `${cli}: no such CLI`);
  return tool.agents?.[level] ?? (tool.state === "ok" ? "" : `${tool.name}: ${tool.why}`);
}

/** The first entry of the plugin that can work: the rule of the start of a run. */
export const decided = (tools: Tool[], runsOn: CliChoice[], level: AgentLevel): CliChoice | undefined => runsOn.find(({ cli }) => !refusal(tools, cli, level));

const upper = (text: string): string => text.charAt(0).toUpperCase() + text.slice(1);
const modelLabel = (tool: Tool | undefined, model: string): string =>
  tool?.model_labels?.[model] ?? (tool?.model_format === "alias" ? upper(modelName(model)) : model);

/** Tool · Model · effort. */
export const cliText = (tools: Tool[], { cli, model, effort }: CliChoice): string => {
  const tool = find(tools, cli);
  return [tool?.name ?? cli, model && modelLabel(tool, model), effort].filter(Boolean).join(" · ");
};

/** Every CLI; one that cannot run the agent is off and says why. The empty value is the decision of the plugin. */
export function cliOptions(tools: Tool[], level: AgentLevel, chosen: string): Choice<string>[] {
  const list: Choice<string>[] = tools.map(({ id, name, state, why }) => {
    const reason = refusal(tools, id, level);
    return { value: id, label: state === "ok" ? name : `${name} · ${why}`, title: reason || name, off: reason !== "", warn: reason !== "" };
  });
  if (chosen && !find(tools, chosen)) list.push({ value: chosen, label: `${chosen} · ${T("нет такого CLI", "no such CLI")}`, off: true, warn: true });
  return [{ value: "", label: T("как решил плагин", "as the plugin decided") }, ...list];
}

/** What a new CLI starts with: the values that the plugin has for it, else the defaults of the CLI. */
export const startOf = (runsOn: CliChoice[], cli: string): CliChoice => runsOn.find((entry) => entry.cli === cli) ?? { cli, model: "", effort: "" };

const provider = (model: string, fallback: string): string => (model.includes("/") ? model.split("/")[0]! : fallback);

export function modelOptions(tool: Tool, model: string): ListOption[] {
  const grouped = tool.model_format === "provider/model";
  const models = tool.models.map((value) => ({ value, label: modelLabel(tool, value), ...(grouped && { group: provider(value, tool.id) }) }));
  return [
    { value: "", label: T(`по умолчанию ${tool.name}`, `${tool.name} default`) },
    ...models,
    // The plugin or the user can name a model that is not in the list.
    ...(model && !tool.models.includes(model) ? [{ value: model, label: modelLabel(tool, model) }] : []),
  ];
}
