// The workflows of the base branch in the window of the checks: the last run of each, and the ones that the user can start by hand.
import type { ManualWorkflow, Project } from "../../../lib/types.ts";
import { type CiRow, colour, isBaseState, started, web } from "./ci.ts";

export interface WorkflowRow extends Omit<CiRow, "code" | "script" | "bucket"> {
  /** Null: no run is known. */
  bucket: CiRow["bucket"] | null;
  manual?: ManualWorkflow;
}

type Run = { state: string; url: string | null; at: string | null };

const rowOf = (name: string, run: Run | null, manual?: ManualWorkflow): WorkflowRow => ({
  bucket: run && (isBaseState(run.state) ? run.state : "queue"),
  name,
  url: web(run?.url),
  note: started(run?.at),
  status: run && isBaseState(run.state) ? colour(run.state) : "",
  ...(manual && { manual }),
});

/** First the workflows that give the branch its state, then the ones that only start by hand. */
export function workflowRows(project: Project): WorkflowRow[] {
  const rest = new Set(project.manual_workflows);
  const known = (project.base_ci?.workflows ?? []).map((one) => {
    const manual = [...rest].find((other) => (one.id === undefined ? other.name === one.name : other.id === one.id));
    if (manual) rest.delete(manual);
    // The run that the user has just started is only in `last` while the branch has another one.
    return rowOf(one.name, manual?.last ?? one, manual);
  });
  return [...known, ...[...rest].map((one) => rowOf(one.name, one.last, one))];
}
