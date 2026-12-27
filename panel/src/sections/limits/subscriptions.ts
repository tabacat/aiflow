// Which subscriptions the page shows: those of this computer, or on the server those of all computers, each one time.
import { severalComputers } from "../../lib/tasks.ts";
import type { LimitHold, LimitWindow, Limits, NodeLimits, PanelState } from "../../lib/types.ts";
import { hasData, providers, type ShownProvider, WARN } from "./limits.ts";

/** One subscription: its windows, and on the server the computers that use it. */
export interface Subscription {
  key: string;
  provider: ShownProvider;
  /** From this percent the number has the colour of a warning. */
  warnAt: number;
  /** Empty: the page does not name them (the local panel, or only one computer). */
  computers: string[];
  /** The data is only from computers that are offline: its time. */
  from?: string | null;
}

/** A hold with what the button needs to know on the server. */
export interface ShownHold extends LimitHold {
  key: string;
  /** Empty: the page does not name it. */
  computer?: string;
  /** On the server: the id of the computer. */
  node?: string;
  /** Any project of the computer: it names the computer in the command. */
  project?: string;
  /** Why the button does not work. */
  blocked?: "offline" | "no_project";
}

/** Null: the service could not get the limits. */
export const ownSubscriptions = (limits: Limits | null): Subscription[] =>
  providers(limits).map((provider) => ({ key: provider.id, provider, warnAt: limits?.warn_percent || WARN, computers: [] }));

/** Null: there is nothing to show, the service or the computers send no limits. */
export function subscriptionsOf(state: PanelState | null): Subscription[] | null {
  if (state?.node_limits) return state.node_limits.length ? sharedSubscriptions(state.node_limits, severalComputers(state)) : null;
  return state?.limits === undefined ? null : ownSubscriptions(state.limits);
}

interface Share {
  told: NodeLimits;
  provider: ShownProvider;
}

const nameOf = ({ node }: NodeLimits): string => node.name || node.id;
const timeOf = ({ provider }: Share): number => Date.parse(provider.fetched_at ?? "") || 0;

/** Computers with the same account share a subscription; one that has no fingerprint is of its computer alone. */
function sharedSubscriptions(all: NodeLimits[], named: boolean): Subscription[] {
  const byProvider = new Map<string, Map<string, Share[]>>();
  for (const told of all)
    for (const provider of providers(told.limits)) {
      const accounts = byProvider.get(provider.id) ?? new Map<string, Share[]>();
      byProvider.set(provider.id, accounts);
      const key = provider.account ? `${provider.id} ${provider.account}` : `${provider.id} @${told.node.id}`;
      accounts.set(key, [...(accounts.get(key) ?? []), { told, provider }]);
    }
  return [...byProvider].flatMap(([id, accounts]): Subscription[] => {
    const known = [...accounts].filter(([, shares]) => shares.some(({ provider }) => hasData(provider)));
    const [first] = [...accounts.values()][0]!;
    if (!known.length) return [{ key: id, provider: first!.provider, warnAt: WARN, computers: [] }];
    return known.map(([key, shares]) => {
      const withData = shares.filter(({ provider }) => hasData(provider));
      const { told, provider } = withData.reduce((best, one) => (timeOf(one) > timeOf(best) ? one : best));
      return {
        key, provider: { ...provider, windows: provider.windows.map(afterReset) }, warnAt: told.limits.warn_percent || WARN,
        computers: named ? shares.map((share) => nameOf(share.told)) : [],
        from: withData.some((share) => share.told.node.online) ? null : provider.fetched_at ?? told.received_at,
      };
    });
  });
}

/** The snapshot can be older than the reset of a window: then the window has not started again. */
function afterReset(window: LimitWindow): LimitWindow {
  if (!window.resets_at || Date.parse(window.resets_at) > Date.now()) return window;
  return { ...window, state: "idle", used_percent: null, resets_at: null, started_at: null, elapsed: null, target_percent: null, runs_out_at: null };
}

/** What waits for the permission of the user. Each computer has its own thresholds, also for a shared subscription. */
export function holdsOf(state: PanelState | null): ShownHold[] {
  if (!state?.node_limits) return (state?.limits?.holds ?? []).map((hold) => ({ ...hold, key: hold.provider }));
  const named = severalComputers(state);
  return state.node_limits.flatMap((told) => (told.limits.holds ?? []).map((hold): ShownHold => ({
    ...hold, key: `${told.node.id} ${hold.provider}`, node: told.node.id,
    ...(named && { computer: nameOf(told) }),
    ...(told.project && { project: told.project }),
    ...(!told.node.online ? { blocked: "offline" as const } : !told.project && { blocked: "no_project" as const }),
  })));
}
