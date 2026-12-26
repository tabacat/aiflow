<script lang="ts">
  import { getPanel } from "../../lib/panel.svelte.ts";
  import SubscriptionList from "./SubscriptionList.svelte";
  import { subscriptionsOf } from "./subscriptions.ts";

  /** The subscriptions of this computer, or on the server of all computers. An older service has no limits: then there is no card. */
  const { store, ui } = getPanel();
  const subscriptions = $derived(subscriptionsOf(store.state));
</script>

{#if subscriptions}<SubscriptionList {subscriptions} ondetails={() => ui.showTab("usage")} />{/if}
