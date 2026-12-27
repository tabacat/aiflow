<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { json, type Routes } from "../../../fixtures/index.ts";
  import type { BaseCi, ManualWorkflow, Project, WorkflowInput } from "../../../lib/types.ts";
  import CheckChip from "../ci/CheckChip.svelte";
  import { baseChip } from "../model/ci.ts";
  import type { BoardState } from "../state.svelte.ts";
  import { makeProject } from "../testing.ts";
  import BoardStage from "./BoardStage.svelte";
  import { press } from "./press.ts";

  const { Story } = defineMeta({ title: "Board/Manual run" });

  const url = "https://github.com/acme/webshop/actions/runs/1";
  const ago = (minutes: number): string => new Date(Date.now() - minutes * 60_000).toISOString();
  const run = (state: "ok" | "fail" | "run", minutes: number) => ({ state, url, at: ago(minutes) });

  const input = (name: string, fields: Partial<WorkflowInput> = {}): WorkflowInput => ({ name, type: "string", description: "", required: false, default: "", options: [], ...fields });
  const file = (id: number, name: string, last: ManualWorkflow["last"], ...inputs: WorkflowInput[]): ManualWorkflow => ({ id, path: `.github/workflows/${name}.yml`, name, inputs, last });

  const release = file(2, "release", run("ok", 12), input("stable", { type: "boolean", description: "Publish the stable release", default: "false" }));
  const deploy = (last: ManualWorkflow["last"]) => file(3, "deploy", last,
    input("target", { type: "choice", description: "Where to deploy", required: true, default: "staging", options: ["staging", "production"] }),
    input("version", { description: "Version to deploy", required: true }),
    input("replicas", { type: "number", default: "2" }),
    input("dry_run", { type: "boolean", description: "Only show what would change", default: "true" }));
  const cleanup = file(4, "cleanup", null);

  const base_ci = (): BaseCi => ({
    state: "ok", branch: "main", sha: "abc1234", checked_at: ago(1), url,
    workflows: [{ id: 1, name: "build", ...run("ok", 12) }, { id: 2, name: "release", ...run("ok", 12) }],
  });
  const project = (fields: Partial<Project>) => (): Project[] => [makeProject({ key: "webshop", ...fields })];
  const all = project({ base_ci: base_ci(), manual_workflows: [release, deploy(run("fail", 125)), cleanup] });
  const goes = project({ base_ci: base_ci(), manual_workflows: [release, deploy(run("run", 1)), cleanup] });
  const alone = project({ manual_workflows: [cleanup] });

  /** Opens the window at the chip, then the form of a workflow; `start` also presses its second button. */
  const show = (workflow?: ManualWorkflow, start = false) => async (board: BoardState) => {
    await press("button.ci");
    if (workflow) board.openRun("webshop", workflow.path);
    if (start) await press("form button[type=submit]");
  };
  const waits: Routes = { "POST /api/action": () => new Promise<object>(() => undefined) };
  const refuses: Routes = { "POST /api/action": () => json({ error: "HTTP 403: Resource not accessible by personal access token" }, 502) };
</script>

{#snippet chip(projects: Project[])}
  {#each projects as one (one.key)}
    {const view = $derived(baseChip(one))}
    {#if view}<div><CheckChip {view} target={{ kind: "base", project: one.key }} /></div>{/if}
  {/each}
{/snippet}

<Story name="Workflows with buttons" asChild><BoardStage data={all} children={chip} prepare={show()} /></Story>
<Story name="Form with one switch" asChild><BoardStage data={all} children={chip} prepare={show(release)} /></Story>
<Story name="Form with every kind of input" asChild><BoardStage data={all} children={chip} prepare={show(deploy(null))} /></Story>
<Story name="Form without inputs" asChild><BoardStage data={all} children={chip} prepare={show(cleanup)} /></Story>
<Story name="Starting" asChild><BoardStage data={all} children={chip} routes={waits} prepare={show(release, true)} /></Story>
<Story name="Started, the run goes" asChild><BoardStage data={goes} children={chip} prepare={show()} /></Story>
<Story name="GitHub refused" asChild><BoardStage data={all} children={chip} routes={refuses} prepare={show(release, true)} /></Story>
<Story name="Only a manual workflow, no runs" asChild><BoardStage data={alone} children={chip} prepare={show()} /></Story>
