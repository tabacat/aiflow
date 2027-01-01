<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import ApprovePlan from "../dialogs/ApprovePlan.svelte";

  const noop = () => undefined;
  const never = () => new Promise<void>(() => undefined);

  const { Story } = defineMeta({
    title: "Board/Approve plan",
    component: ApprovePlan,
    parameters: { layout: "fullscreen" },
    args: {
      id: "ci-matrix",
      suggested: [".github/workflows/ci.yml", "infra/**"],
      onclose: noop,
    },
  });
</script>

<Story name="Requested paths" />
<Story name="With already allowed paths" args={{ suggested: [".github/workflows/ci.yml"], allowed: ["deploy/**", "db/migrations/**"] }} />
<Story name="Empty" args={{ suggested: [] }} />
<Story name="Submitting" args={{ onsubmit: never }} />
<Story name="Error" args={{ onsubmit: () => T("некорректный путь: ** (разрешать все пути разом нельзя)", "bad path: ** (all paths at once cannot be allowed)") }} />
