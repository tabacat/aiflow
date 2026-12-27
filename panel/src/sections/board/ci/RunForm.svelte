<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import Field from "../../../kit/Field.svelte";
  import ListBox from "../../../kit/ListBox.svelte";
  import Switch from "../../../kit/Switch.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import type { ManualWorkflow, WorkflowInput } from "../../../lib/types.ts";

  /** The inputs of a workflow and the button that starts it. It is there also without inputs: one press must not start a deployment. */
  interface Props {
    workflow: ManualWorkflow;
    branch: string;
    busy?: boolean;
    /** Why the last start failed. */
    error?: string;
    onrun: (inputs: Record<string, string>) => void;
    oncancel: () => void;
  }
  let { workflow, branch, busy = false, error = "", onrun, oncancel }: Props = $props();
  const id = $props.id();

  const start = (input: WorkflowInput): string => input.default || (input.type === "boolean" ? "false" : input.type === "choice" && input.required ? (input.options[0] ?? "") : "");
  /** What the user has changed. The list of the inputs can change with a new state while the form is open. */
  const typed = $state<Record<string, string>>({});
  const valueOf = (input: WorkflowInput): string => typed[input.name] ?? start(input);
  const missing = $derived(workflow.inputs.some((input) => input.required && !valueOf(input).trim()));

  function submit(event: SubmitEvent): void {
    event.preventDefault();
    if (!busy && !missing) onrun(Object.fromEntries(workflow.inputs.map((input) => [input.name, valueOf(input)])));
  }
</script>

<form onsubmit={submit} aria-label={T(`Запуск ${workflow.name}`, `Run ${workflow.name}`)}>
  <div class="branch">{T("Запустится на ветке", "Runs on branch")} <code>{branch}</code></div>
  {#each workflow.inputs as input, index (input.name)}
    {const field = $derived(`${id}-${index}`)}
    {const label = $derived(input.description || input.name)}
    <div class={["input", input.type]}>
      <label for={input.type === "boolean" || input.type === "choice" ? undefined : field}>
        {label}{#if input.required}<span class="required" title={T("обязательный", "required")}>*</span>{/if}
        {#if input.description}<code>{input.name}</code>{/if}
      </label>
      {#if input.type === "boolean"}
        <Switch {label} checked={valueOf(input) === "true"} disabled={busy} onchange={(on) => (typed[input.name] = String(on))} />
      {:else if input.type === "choice"}
        <div class="list">
          <ListBox fill {label} value={valueOf(input)} placeholder={T("Не выбрано", "Not selected")} options={input.options.map((value) => ({ value, label: value }))}
            onchange={(value) => (typed[input.name] = value)} />
        </div>
      {:else}
        <Field id={field} type="text" inputmode={input.type === "number" ? "decimal" : undefined} required={input.required} disabled={busy} autocomplete="off" spellcheck="false"
          bind:value={() => valueOf(input), (value) => (typed[input.name] = value)} />
      {/if}
    </div>
  {/each}
  {#if error}<div class="error" role="alert">{error}</div>{/if}
  <div class="buttons">
    <Button size="s" variant="quiet" disabled={busy} onclick={oncancel}>{T("Отмена", "Cancel")}</Button>
    <Button size="s" variant="primary" type="submit" disabled={busy || missing}>{busy ? T("Запускается…", "Starting…") : T("Запустить", "Run")}</Button>
  </div>
</form>

<style>
  form { display: flex; flex-direction: column; gap: 10px; margin: 4px 14px 8px 38px; padding: 10px 12px; border-radius: 8px; background: var(--surface-2); }
  .branch { color: var(--ink-2); font-size: 12px; }
  .input { display: flex; flex-direction: column; gap: 5px; }
  .boolean { flex-direction: row; align-items: center; justify-content: space-between; gap: 12px; }
  label { min-width: 0; font-size: 12.5px; line-height: 1.35; overflow-wrap: anywhere; }
  code { font-size: 11.5px; color: var(--muted); }
  .branch code { color: var(--ink); }
  .required { color: var(--fail-text); margin: 0 2px; }
  .list { display: flex; }
  .error { font-size: 12px; line-height: 1.4; color: var(--fail-text); overflow-wrap: anywhere; }
  .buttons { display: flex; justify-content: flex-end; gap: 6px; }
  :global([data-phone]) form { margin-left: 14px; }
</style>
