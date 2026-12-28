// What the board offers in each mode. The server only passes actions to a node: it has no terminals, files or folders. It has the chats of
// the projects whose computer gives them.
import type { Mode, Project } from "../../../lib/types.ts";

export interface Access {
  /** The sessions of the tasks in the panel, and the chat of the project. */
  sessions: boolean;
  /** A session in a terminal outside the panel. */
  terminals: boolean;
  /** Putting the project into a group: on the server its computer has to know this action. */
  groups: boolean;
  /** Adding a project to the panel and removing it. */
  projects: boolean;
  /** Opening a folder in the file manager. */
  folders: boolean;
  /** Attaching files to a task. */
  files: boolean;
  /** Allowing protected paths. */
  paths: boolean;
  /** `fix_base` and `accept_red` for a red build of the base branch. */
  redBase: boolean;
  /** Running CI jobs and the scripts of a step again, and the output of the scripts. */
  runs: boolean;
  /** The result of a run of a plugin's agent: it never leaves the computer. */
  results: boolean;
}

/** Without a project: what does not depend on it. */
export function accessOf(mode: Mode, project?: Project): Access {
  const local = mode === "local";
  return { sessions: local || !!project?.chats, terminals: local, groups: local || !!project?.node?.groups, projects: local, folders: local, files: local, paths: local, redBase: local, runs: local, results: local };
}
