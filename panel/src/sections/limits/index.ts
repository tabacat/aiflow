/** Bottom of the left column: the subscriptions that wait for the user stand above the card. */
export { default as LimitHolds } from "./LimitHolds.svelte";
export { default as LimitsCard } from "./LimitsCard.svelte";
/** The same windows in detail, on the usage page. */
export { default as ProviderCards } from "./ProviderCards.svelte";
export { allowLimit, holdTip } from "./allow.ts";
export { holdsOf, type ShownHold, subscriptionsOf } from "./subscriptions.ts";
