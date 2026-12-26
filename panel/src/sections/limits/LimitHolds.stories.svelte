<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import LimitHolds from "./LimitHolds.svelte";
  import type { ShownHold } from "./subscriptions.ts";

  const inHours = (hours: number) => new Date(Date.now() + hours * 36e5).toISOString();
  const claude: ShownHold = {
    key: "claude", provider: "claude", name: "Claude", at: inHours(-0.2), waiting: 3,
    windows: [{ id: "five_hour", used_percent: 82, threshold_percent: 80, resets_at: inHours(1.6) }],
  };
  const opencode: ShownHold = {
    key: "opencode", provider: "opencode", name: "opencode", at: inHours(-1), waiting: 1,
    windows: [{ id: "month", used_percent: 71, threshold_percent: 70, resets_at: inHours(200) }],
  };
  const both = { ...claude, windows: [...claude.windows, { id: "week", used_percent: 61, threshold_percent: 60, resets_at: inHours(70) }] };
  const passed = { ...claude, windows: [{ ...claude.windows[0]!, resets_at: inHours(-2) }] };

  const { Story } = defineMeta({
    title: "Sections/Limits/Waits for permission",
    component: LimitHolds,
    args: { holds: [claude], allow: async () => null },
  });
</script>

{#snippet template(args: { holds: ShownHold[]; allow: (hold: ShownHold) => Promise<string | null> })}
  <div style:width="300px"><LimitHolds {...args} /></div>
{/snippet}

<Story name="One window" {template} />
<Story name="Two windows" args={{ holds: [both] }} {template} />
<Story name="Two subscriptions" args={{ holds: [claude, opencode] }} {template} />
<Story name="Two computers, one offline" args={{ holds: [{ ...claude, key: "n1", computer: "office" }, { ...claude, key: "n2", computer: "laptop", blocked: "offline" }] }} {template} />
<Story name="The window has reset" args={{ holds: [passed] }} {template} />
<Story name="No task waits yet" args={{ holds: [{ ...claude, waiting: 0 }] }} {template} />
<!-- Press the button. -->
<Story name="Allowing" args={{ allow: () => new Promise<never>(() => undefined) }} {template} />
<Story name="Refused" args={{ allow: async () => "the settings are busy, retry" }} {template} />
<!-- Nothing is drawn. -->
<Story name="Nothing waits" args={{ holds: [] }} {template} />
