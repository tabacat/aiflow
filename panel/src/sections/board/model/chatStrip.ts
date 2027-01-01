// What the chat of a task shows between its feed and the message field, when the task needs the user.
import { isClosed, isEnded } from "../../../lib/tasks.ts";
import type { Task } from "../../../lib/types.ts";
import type { ShownHold } from "../../limits/index.ts";
import type { Access } from "./access.ts";
import { goalNeedsYou, isGoal, type GoalTask } from "./goals.ts";
import { questionsOf, waitActions, type WaitAction } from "./tasks.ts";

export interface ChatStrip {
  /** A goal that waits: it has its own buttons in place of `actions`. */
  goal: GoalTask | null;
  actions: WaitAction[];
  questions: string[];
  /** The link to the PR: the plan is there, and a PR is approved on GitHub. */
  pr: boolean;
  resume: boolean;
  /** The limit that the task waits at. */
  limit: ShownHold | null;
}

/**
 * Null: there is nothing to do here, so no strip. `current`: the chat shows the current session of the task, so no button that leads
 * to it. `node`: on the server the computer of the project, because each computer has its own thresholds.
 */
export function chatStrip(task: Task, access: Access, { current, holds, node }: { current: boolean; holds: ShownHold[]; node?: string | undefined }): ChatStrip | null {
  if (isClosed(task) || isEnded(task)) return null;
  const goal = isGoal(task) && goalNeedsYou(task) ? task : null;
  const waits = !!task.needs || task.state === "needs_human";
  const questions = questionsOf(task);
  const actions = waits && !goal ? waitActions(task, access).filter((one) => !current || (one !== "open" && one !== "answer")) : [];
  const strip: ChatStrip = {
    goal,
    actions,
    questions,
    pr: !!task.pr_url && (actions.includes("approve") || (!current && questions.length > 0) || (!!task.needs && (task.state === "ready" || task.state === "in_review"))),
    resume: !!task.hold,
    limit: (task.limit_hold && holds.find((hold) => hold.provider === task.limit_hold!.provider && hold.node === node)) || null,
  };
  return strip.goal || strip.actions.length || strip.pr || strip.resume || strip.limit ? strip : null;
}
