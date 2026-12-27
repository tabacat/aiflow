<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import WorkflowRows from "../ci/WorkflowRows.svelte";
  import type { ManualWorkflow, WorkflowInput, WorkflowRow } from "../model/workflows.ts";

  const { Story } = defineMeta({ title: "Board/Manual run" });

  const input = (name: string, fields: Partial<WorkflowInput> = {}): WorkflowInput => ({ name, type: "string", description: "", required: false, default: "", options: [], ...fields });
  const file = (name: string, ...inputs: WorkflowInput[]): ManualWorkflow => ({ path: `.github/workflows/${name}.yml`, name, inputs });

  const release = file("release", input("stable", { type: "boolean", description: "Publish the stable release", default: "false" }));
  const deploy = file("deploy",
    input("target", { type: "choice", description: "Where to deploy", required: true, default: "staging", options: ["staging", "production"] }),
    input("version", { description: "Version to deploy", required: true }),
    input("replicas", { type: "number", default: "2" }),
    input("dry_run", { type: "boolean", description: "Only show what would change", default: "true" }));
  const cleanup = file("cleanup");
  const url = "https://github.com/acme/webshop/actions/runs/1";
</script>

<script lang="ts">
  let open = $state<string | null>(null);

  const rows = (running = false): WorkflowRow[] => [
    { bucket: "ok", name: "build", url, note: T("запущен 12 мин назад", "started 12 min ago"), status: T("зелёный", "green") },
    { bucket: "ok", name: "release", url, note: T("запущен 12 мин назад", "started 12 min ago"), status: T("зелёный", "green"), manual: release },
    running
      ? { bucket: "run", name: "deploy", url, note: T("запущен 1 мин назад", "started 1 min ago"), status: T("идёт", "running"), manual: deploy }
      : { bucket: "fail", name: "deploy", url, note: T("запущен 2 ч назад", "started 2 h ago"), status: T("красный", "red"), manual: deploy },
    { bucket: null, name: "cleanup", note: "", status: "", manual: cleanup },
  ];
</script>

<!-- The frame of the window of the checks (CheckWindow), without its place at the chip. -->
{#snippet frame(list: WorkflowRow[], shown: string | null, onopen: (path: string | null) => void, busy = false, error = "")}
  <div class="window">
    <div class="head"><b>CI/CD · main</b><code>abc1234</code><span>{T("проверено 14:05", "checked 14:05")}</span></div>
    <WorkflowRows rows={list} branch="main" open={shown} {busy} {error} {onopen} onrun={() => onopen(null)} />
    <div class="foot"><a href={url} target="_blank" rel="noopener">{T("Открыть на GitHub", "Open on GitHub")}</a></div>
  </div>
{/snippet}

<Story name="Workflows with buttons" asChild>{@render frame(rows(), open, (path) => (open = path))}</Story>
<Story name="Form with one switch" asChild>{@render frame(rows(), release.path, () => undefined)}</Story>
<Story name="Form with every kind of input" asChild>{@render frame(rows(), deploy.path, () => undefined)}</Story>
<Story name="Form without inputs" asChild>{@render frame(rows(), cleanup.path, () => undefined)}</Story>
<Story name="Starting" asChild>{@render frame(rows(), release.path, () => undefined, true)}</Story>
<Story name="Started, the run goes" asChild>{@render frame(rows(true), null, () => undefined)}</Story>
<Story name="GitHub refused" asChild>{@render frame(rows(), release.path, () => undefined, false, "HTTP 403: Resource not accessible by personal access token")}</Story>
<Story name="Only a manual workflow, no runs" asChild>{@render frame([{ bucket: null, name: "cleanup", note: "", status: "", manual: cleanup }], null, () => undefined)}</Story>

<style>
  .window { width: 400px; max-width: calc(100vw - 16px); display: flex; flex-direction: column; border-radius: 10px; background: var(--surface); color: var(--ink); box-shadow: var(--sh-ci); font-size: 12.5px; }
  .head { display: flex; align-items: baseline; gap: 8px; padding: 12px 14px 10px; border-bottom: 1px solid var(--line); }
  .head b { font-size: 13.5px; font-weight: 600; }
  .head code, .head span { font-size: 11.5px; color: var(--muted); }
  .head span { margin-left: auto; }
  .foot { padding: 10px 14px; border-top: 1px solid var(--line); }
  .foot a { color: var(--run); }
</style>
