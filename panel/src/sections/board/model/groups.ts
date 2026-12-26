// The order of the left column: groups that the user made, nodes (the server), and what a drop does.
import { T } from "../../../lib/lang.svelte.ts";
import type { ActionRequest, Project, ProjectGroup, ProjectNode } from "../../../lib/types.ts";

export type ListRow =
  | { kind: "project"; project: Project; place: "" | "inside" | "last" }
  | { kind: "group"; group: ProjectGroup; projects: Project[] };

/** A group stands where its first project is in the chosen order; its projects keep that order. */
export function listRows(sorted: Project[], groups: ProjectGroup[]): ListRow[] {
  const placed = new Set<ProjectGroup>();
  return sorted.flatMap((project): ListRow[] => {
    const group = groups.find((one) => one.keys.includes(project.key));
    if (!group) return [{ kind: "project", project, place: "" }];
    if (placed.has(group)) return [];
    placed.add(group);
    const projects = sorted.filter((one) => group.keys.includes(one.key));
    const inside = group.collapsed ? [] : projects;
    return [
      { kind: "group", group, projects },
      ...inside.map((one, index): ListRow => ({ kind: "project", project: one, place: index === inside.length - 1 ? "last" : "inside" })),
    ];
  });
}

/** A project that names no node is still shown, under a node without a name. */
const NO_NODE: ProjectNode = { id: "", name: "" };
const nodeOf = (project: Project): ProjectNode => project.node ?? NO_NODE;

/** The nodes in the order of the state, each with its projects in the chosen order. */
export function nodeGroups(all: Project[], sorted: Project[]): { node: ProjectNode; projects: Project[] }[] {
  const nodes = new Map(all.map((project) => [nodeOf(project).id, nodeOf(project)]));
  return [...nodes.values()]
    .map((node) => ({ node, projects: sorted.filter((project) => nodeOf(project).id === node.id) }))
    .filter(({ projects }) => projects.length);
}

export type DropTarget = { kind: "project"; key: string } | { kind: "group"; id: string } | { kind: "leave" };

export interface Drop {
  request: Pick<ActionRequest, "op" | "key" | "target">;
  /** In place of the summary of the target. */
  text: string;
  tip: string;
}

/** Null: the drop changes nothing, the target is gone, or it is of another computer. */
export function dropOf(groups: ProjectGroup[], projects: Project[], key: string, target: DropTarget): Drop | null {
  const find = (key: string) => projects.find((project) => project.key === key);
  const project = find(key);
  if (!project) return null;
  const { name } = project;
  const isNear = (other: Project | undefined) => !!other && other.node?.id === project.node?.id;
  const own = groups.find((group) => group.keys.includes(key));
  if (target.kind === "leave")
    return own ? { request: { op: "leave", key }, text: "", tip: T(`Отпустите, чтобы убрать ${name} из группы`, `Release to take ${name} out of the group`) } : null;
  const onto = target.kind === "project" ? find(target.key) : undefined;
  if (target.kind === "project" && (onto === project || !isNear(onto))) return null;
  const group = target.kind === "group" ? groups.find((one) => one.id === target.id) : groups.find((one) => one.keys.includes(target.key));
  if (group ? group === own : target.kind === "group") return null;
  if (group && !isNear(projects.find((one) => group.keys.includes(one.key)))) return null;
  const request = { op: "join" as const, key, target: target.kind === "group" ? target.id : target.key };
  if (onto && !group)
    return {
      request,
      text: T(`+ ${name} — новая группа`, `+ ${name} — a new group`),
      tip: T(`Отпустите — ${onto.name} и ${name} станут группой`, `Release — ${onto.name} and ${name} become a group`),
    };
  return {
    request,
    text: T(`+ ${name} в группу`, `+ ${name} to the group`) + (target.kind === "project" ? T(` «${group!.name}»`, ` “${group!.name}”`) : ""),
    tip: T(`Отпустите — ${name} войдёт в группу «${group!.name}»`, `Release — ${name} joins the group “${group!.name}”`),
  };
}
