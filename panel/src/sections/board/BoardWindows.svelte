<script lang="ts">
  import { isSilent } from "../../lib/api.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import { findTask } from "../../lib/tasks.ts";
  import CheckWindow from "./ci/CheckWindow.svelte";
  import AddProject from "./dialogs/AddProject.svelte";
  import AllowPaths from "./dialogs/AllowPaths.svelte";
  import Amend from "./dialogs/Amend.svelte";
  import ApprovePlan from "./dialogs/ApprovePlan.svelte";
  import AttachFiles from "./dialogs/AttachFiles.svelte";
  import CancelTask from "./dialogs/CancelTask.svelte";
  import GiveTask from "./dialogs/GiveTask.svelte";
  import Legend from "./dialogs/Legend.svelte";
  import MoreRounds from "./dialogs/MoreRounds.svelte";
  import RemoveProject from "./dialogs/RemoveProject.svelte";
  import RunResultWindow from "./dialogs/RunResultWindow.svelte";
  import ScriptOutput from "./dialogs/ScriptOutput.svelte";
  import StartAfter from "./dialogs/StartAfter.svelte";
  import { wantedPaths } from "./model/tasks.ts";
  import { boardOf } from "./state.svelte.ts";

  /** The windows of the board: one dialog at a time, and the window of the checks beside its chip. */
  const panel = getPanel();
  const { api, store, actions } = panel;
  const board = boardOf(panel);
  const dialog = $derived(board.dialog);
  const approveTask = $derived(dialog?.kind === "approve" ? findTask(store.state, dialog.project, dialog.task) : undefined);
  const onclose = () => void (board.dialog = null);

  async function approvePlan(project: string, id: string, paths: string[]): Promise<string | void> {
    if (paths.length) {
      try {
        await api.action({ action: "allow_paths", project, id, value: paths.join(", ") });
      } catch (error) {
        return isSilent(error) ? undefined : (error as Error).message;
      }
    }
    void actions.act(
      { action: "approve", project, id },
      paths.length ? T("План одобрен, пути разрешены", "Plan approved, paths allowed") : undefined,
    );
  }

  function onkeydown(event: KeyboardEvent): void {
    if (event.key === "Escape" && !event.defaultPrevented && board.escape()) event.preventDefault();
  }
</script>

<svelte:document {onkeydown} />

{#if board.ci}<CheckWindow target={board.ci.target} anchor={board.ci.anchor} />{/if}

{#if dialog?.kind === "legend"}<Legend {onclose} />
{:else if dialog?.kind === "add-project"}<AddProject {onclose} />
{:else if dialog?.kind === "forget"}<RemoveProject project={dialog.project} {onclose} />
{:else if dialog?.kind === "enqueue"}<GiveTask project={dialog.project} {onclose} />
{:else if dialog?.kind === "approve"}
  <ApprovePlan id={dialog.task} suggested={approveTask ? wantedPaths(approveTask) : []} allowed={approveTask?.allowed_paths ?? []} {onclose} onsubmit={(paths) => approvePlan(dialog.project, dialog.task, paths)} />
{:else if dialog?.kind === "paths"}<AllowPaths project={dialog.project} task={dialog.task} {onclose} />
{:else if dialog?.kind === "after"}<StartAfter project={dialog.project} task={dialog.task} {onclose} />
{:else if dialog?.kind === "amend"}<Amend project={dialog.project} task={dialog.task} {onclose} />
{:else if dialog?.kind === "cancel"}<CancelTask project={dialog.project} task={dialog.task} {onclose} />
{:else if dialog?.kind === "rounds"}<MoreRounds project={dialog.project} task={dialog.task} {onclose} />
{:else if dialog?.kind === "files"}<AttachFiles project={dialog.project} task={dialog.task} files={dialog.files} {onclose} />
{:else if dialog?.kind === "script"}<ScriptOutput project={dialog.project} task={dialog.task} index={dialog.index} {onclose} />
{:else if dialog?.kind === "result"}<RunResultWindow project={dialog.project} task={dialog.task} {onclose} />
{/if}
