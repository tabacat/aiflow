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

/** `agents`: why the CLI cannot run an agent of this level; null: it can. */
export type AgentTool = Tool & { agents?: Record<AgentLevel, string | null> };

const find = (tools: AgentTool[], cli: string): AgentTool | undefined => tools.find(({ id }) => id === cli);

/** Why the CLI cannot run the agent now; empty when it can. */
export function refusal(tools: AgentTool[], cli: string, level: AgentLevel): string {
  const tool = find(tools, cli);
  if (!tool) return T(`${cli}: такого CLI нет`, `${cli}: no such CLI`);
  return tool.agents?.[level] ?? (tool.state === "ok" ? "" : `${tool.name}: ${tool.why}`);
}

/** The first entry of the plugin that can work: the rule of the start of a run. */
export const decided = (tools: AgentTool[], runsOn: CliChoice[], level: AgentLevel): CliChoice | undefined => runsOn.find(({ cli }) => !refusal(tools, cli, level));

const upper = (text: string): string => text.charAt(0).toUpperCase() + text.slice(1);
const modelLabel = (cli: string, model: string): string => (cli === "claude" ? upper(modelName(model)) : model);

/** Claude Code · Sonnet · medium. */
export const cliText = (tools: AgentTool[], { cli, model, effort }: CliChoice): string =>
  [find(tools, cli)?.name ?? cli, model && modelLabel(cli, model), effort].filter(Boolean).join(" · ");

/** Every CLI; one that cannot run the agent is off and says why. The empty value is the decision of the plugin. */
export function cliOptions(tools: AgentTool[], level: AgentLevel, chosen: string): Choice<string>[] {
  const list: Choice<string>[] = tools.map(({ id, name, state, why }) => {
    const reason = refusal(tools, id, level);
    return { value: id, label: state === "ok" ? name : `${name} · ${why}`, title: reason || name, off: reason !== "", warn: reason !== "" };
  });
  if (chosen && !find(tools, chosen)) list.push({ value: chosen, label: `${chosen} · ${T("нет такого CLI", "no such CLI")}`, off: true, warn: true });
  return [{ value: "", label: T("как решил плагин", "as the plugin decided") }, ...list];
}

/** What a new CLI starts with: the values that the plugin has for it, else the defaults of the CLI. */
export const startOf = (runsOn: CliChoice[], cli: string): CliChoice => runsOn.find((entry) => entry.cli === cli) ?? { cli, model: "", effort: "" };

const provider = (model: string): string => (model.includes("/") ? model.split("/")[0]! : "opencode");

export function modelOptions(tool: AgentTool, model: string): ListOption[] {
  const models = tool.models.map((value) => ({ value, label: modelLabel(tool.id, value), ...(tool.id === "opencode" && { group: provider(value) }) }));
  return [
    { value: "", label: T(`по умолчанию ${tool.name}`, `${tool.name} default`) },
    ...models,
    // The plugin or the user can name a model that is not in the list.
    ...(model && !tool.models.includes(model) ? [{ value: model, label: modelLabel(tool.id, model) }] : []),
  ];
}
