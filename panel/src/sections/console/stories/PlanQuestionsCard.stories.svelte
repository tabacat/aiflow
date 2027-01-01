<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import type { ComponentProps } from "svelte";
  import PlanQuestionsCard, { type PlanPrLink } from "../chat/PlanQuestionsCard.svelte";

  type Args = ComponentProps<typeof PlanQuestionsCard>;

  const PR: PlanPrLink = { number: 61, url: "https://example.com/pull/61" };

  const SINGLE_QUESTION = [
    "**Default cleanup behavior when no destination is set**: If neither a destination folder nor an explicit path is provided, deleting the working directory would remove the only output.\n- **Option A (Recommended):** Keep files by default unless `cleanup: true` is passed explicitly.\n- **Option B:** Reject the request with `400` unless `cleanup: false` is passed.\n- **Option C:** Always clean up by default and require callers to opt out.",
  ];

  const MULTIPLE_QUESTIONS = [
    "**Queueing sync endpoint (`POST /sync`)**: Currently `POST /sync` queues another cycle while running, whereas `POST /api/v1/sync/trigger` returns `409 Conflict`.\n- **Recommended:** Move queueing to `POST /api/v1/sync/queue` and drop `POST /sync`.\n- **Alternative:** Keep only `POST /api/v1/sync/trigger`.",
    "**Cache retention window**: How long should stale search index entries stay on disk before automatic eviction? Recommended: 7 days.",
    "**PR scope (~1,800 diff lines)**: Should we split this into two sequential PRs (API contract first, UI and tests second) or keep everything in PR #61? Recommended: split into two PRs.",
  ];

  const nothing = () => undefined;

  const { Story } = defineMeta({
    title: "Console/Plan questions",
    component: PlanQuestionsCard,
    parameters: { layout: "fullscreen" },
    args: {
      questions: SINGLE_QUESTION,
      pr: PR,
      sending: false,
      updating: false,
      error: "",
      readOnly: false,
      initialAnswers: [],
      onsend: nothing,
      onlink: nothing,
    },
  });
</script>

{#snippet stage(props: Args, width = 760, emptyNote = "")}
  <div class="column" style:width="{width}px">
    <div class="role"><span class="avatar" aria-hidden="true">P</span><span class="who">Planner</span></div>
    <div class="said">I wrote the draft plan in PR #61 and left the open decisions below.</div>
    <PlanQuestionsCard {...props} />
    {#if emptyNote}<div class="empty-note">{emptyNote}</div>{/if}
  </div>
{/snippet}

<Story name="Single question">{#snippet template(args)}{@render stage(args as Args)}{/snippet}</Story>
<Story name="Multiple questions" args={{ questions: MULTIPLE_QUESTIONS }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>
<Story name="Multiple questions, narrow" args={{ questions: MULTIPLE_QUESTIONS }}>
  {#snippet template(args)}{@render stage(args as Args, 340)}{/snippet}
</Story>
<Story name="Sending" args={{ questions: MULTIPLE_QUESTIONS, sending: true, initialAnswers: ["Option 1 (move to /api/v1/sync/queue)", "Decide yourself", "Split into two PRs"] }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>
<Story name="Updating plan" args={{ questions: MULTIPLE_QUESTIONS, updating: true }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>
<Story name="Error" args={{ questions: SINGLE_QUESTION, error: "Failed to send the answer: the service did not respond. Try again.", initialAnswers: ["Option A — keep files by default"] }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>
<Story name="Read only" args={{ questions: MULTIPLE_QUESTIONS, readOnly: true }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>
<Story name="Empty" args={{ questions: [] }}>
  {#snippet template(args)}{@render stage(args as Args, 760, "No open questions: the card renders nothing.")}{/snippet}
</Story>

<style>
  .column {
    display: flex;
    flex-direction: column;
    gap: 10px;
    padding: 16px 18px;
    background: var(--surface);
    box-shadow: 0 0 0 1px var(--line);
    font-size: 13.5px;
    line-height: 1.55;
    max-width: 100%;
  }
  .role {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 12.5px;
  }
  .avatar {
    flex: none;
    width: 22px;
    height: 22px;
    border-radius: 50%;
    font-size: 11.5px;
    font-weight: 650;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    background: var(--goal);
    color: var(--on-goal);
  }
  .who {
    font-weight: 600;
  }
  .said {
    padding: 0 0 4px 30px;
  }
  .empty-note {
    margin-left: 30px;
    font-size: 12.5px;
    color: var(--muted);
  }
</style>
