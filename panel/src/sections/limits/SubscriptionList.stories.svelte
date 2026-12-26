<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { fixture } from "../../fixtures/index.ts";
  import { providers, type ShownProvider } from "./limits.ts";
  import SubscriptionList from "./SubscriptionList.svelte";
  import type { Subscription } from "./subscriptions.ts";

  const [claude, opencode] = providers(fixture("board").limits ?? null) as [ShownProvider, ShownProvider];
  const other: ShownProvider = { ...claude, windows: claude.windows.map((window) => ({ ...window, state: "ok", used_percent: 12 })) };
  const one = (key: string, provider: ShownProvider, computers: string[] = [], from: string | null = null): Subscription => ({ key, provider, warnAt: 90, computers, from });
  const yesterday = new Date(Date.now() - 20 * 36e5).toISOString();

  const { Story } = defineMeta({ title: "Sections/Limits/Subscriptions on the server", component: SubscriptionList, args: { subscriptions: [], ondetails: () => undefined } });
</script>

{#snippet template(args: { subscriptions: Subscription[]; ondetails: () => void })}
  <div style:width="312px"><SubscriptionList {...args} /></div>
{/snippet}

<Story name="One computer" args={{ subscriptions: [one("a", claude), one("b", opencode)] }} {template} />
<Story name="A shared subscription" args={{ subscriptions: [one("a", claude, ["office", "laptop"]), one("b", opencode, ["office"])] }} {template} />
<Story name="Different subscriptions" args={{ subscriptions: [one("a", claude, ["office"]), one("b", other, ["laptop"]), one("c", opencode, ["office", "laptop"])] }} {template} />
<Story name="An offline computer" args={{ subscriptions: [one("a", claude, ["office"]), one("b", opencode, ["laptop"], yesterday)] }} {template} />
<Story name="No data" args={{ subscriptions: providers(null).map((provider) => one(provider.id, provider)) }} {template} />
