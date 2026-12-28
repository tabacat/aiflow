<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { getPanel } from "../../../lib/panel.svelte.ts";
  import { findTask } from "../../../lib/tasks.ts";
  import type { RunAnswer } from "../model/result.ts";
  import RunResult from "./RunResult.svelte";

  /** Reads the result of a run, again and again until the run is over. */
  let { project, task: id, onclose }: { project: string; task: string; onclose: () => void } = $props();
  const { store, api } = getPanel();
  const POLL_MS = 3000;
  const title = untrack(() => findTask(store.state, project, id)?.title || id);

  let run = $state.raw<RunAnswer | null>(null);
  let failure = $state("");

  onMount(() => {
    let closed = false;
    let timer: ReturnType<typeof setTimeout>;
    const read = async () => {
      let answer = run;
      let problem = "";
      try {
        answer = await api.get<RunAnswer>(`/api/agent_result?${new URLSearchParams({ project, id })}`);
      } catch (error) {
        problem = (error as Error).message;
      }
      if (closed) return;
      run = answer;
      failure = problem;
      // A stopped run can go on: the user can retry it.
      if (problem || !["done", "cancelled"].includes(answer!.state)) timer = setTimeout(read, POLL_MS);
    };
    void read();
    return () => {
      closed = true;
      clearTimeout(timer);
    };
  });
</script>

<RunResult {title} {run} {failure} {onclose} />
