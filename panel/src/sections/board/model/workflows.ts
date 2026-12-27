// The workflows of the base branch in the window of the checks: the last run of each, and the ones that the user can start by hand.
import type { CiRow } from "./ci.ts";

export interface WorkflowInput {
  name: string;
  /** `environment` is a text: the name of an environment of the repository. */
  type: "string" | "boolean" | "choice" | "number" | "environment";
  description: string;
  required: boolean;
  /** As text, "" without one. */
  default: string;
  /** Only of a `choice`. */
  options: string[];
}

/** A workflow with the trigger `workflow_dispatch`. */
export interface ManualWorkflow {
  /** The file from the root of the repository: the key of the workflow. */
  path: string;
  name: string;
  inputs: WorkflowInput[];
}

export interface WorkflowRow extends Omit<CiRow, "code" | "script" | "bucket"> {
  /** Null: no run is known. */
  bucket: CiRow["bucket"] | null;
  manual?: ManualWorkflow;
}
