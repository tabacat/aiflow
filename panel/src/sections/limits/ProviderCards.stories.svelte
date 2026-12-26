<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { answer, fixture } from "../../fixtures/index.ts";
  import type { Limits } from "../../lib/types.ts";
  import { ProviderCards, subscriptionsOf } from "./index.ts";
  import { ownSubscriptions } from "./subscriptions.ts";

  const board = ownSubscriptions(fixture("board").limits ?? null);

  const { Story } = defineMeta({ title: "Sections/Limits/Providers", component: ProviderCards });
</script>

<Story name="Both windows" args={{ subscriptions: board }} />
<Story name="Not started and used up" args={{ subscriptions: ownSubscriptions(answer("limitsEdge") as Limits) }} />
<Story name="One under another" asChild><div style:width="600px"><ProviderCards subscriptions={board} /></div></Story>
<Story name="Of several computers" args={{ subscriptions: subscriptionsOf(fixture("board", "server")) ?? [] }} />
<Story name="No data" args={{ subscriptions: ownSubscriptions(null) }} />
