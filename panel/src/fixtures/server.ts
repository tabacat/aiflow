// Examples of what only the server answers. The demo panel has no server to capture them from.
import type { AuditAnswer, AuditRow } from "../sections/audit/types.ts";
import type { NodesAnswer } from "../sections/nodes/types.ts";
import type { Routes } from "./index.ts";

const ago = (minutes: number): string => new Date(Date.now() - minutes * 60_000).toISOString();
const DAY = 24 * 60;

export const nodes = (): NodesAnswer => ({
  nodes: [
    {
      id: "n1", name: "office", fingerprint: "3f9a 41c7 08be 6d52", status: "approved", created_at: ago(40 * DAY), approved_at: ago(40 * DAY - 12), approved_by: "alex",
      last_seen: ago(0), online: true, plugin_version: "0.9.4",
    },
    {
      id: "n2", name: "laptop", fingerprint: "b17d 90ea 5c33 fe08", status: "approved", created_at: ago(9 * DAY), approved_at: ago(9 * DAY - 3), approved_by: "alex",
      last_seen: ago(190), online: false, plugin_version: "0.9.2",
    },
    {
      id: "n3", name: null, fingerprint: "77c2 1b4e a690 23dd", status: "outdated", created_at: ago(60 * DAY), approved_at: ago(60 * DAY - 4), approved_by: "alex",
      last_seen: ago(2 * DAY), online: false, plugin_version: "0.9.1",
    },
    { id: "n4", name: "old-desktop", fingerprint: "e05b 6612 9f8a 4c71", status: "revoked", created_at: ago(90 * DAY), approved_at: ago(90 * DAY - 5), approved_by: "alex", last_seen: ago(31 * DAY), online: false, plugin_version: "0.8.0" },
  ],
});

/** A one-time code that no computer uses. */
export const pairings = (): Routes => ({
  "POST /api/nodes/pairings": () => ({ id: "p1", code: "7KQ2-M9XD-4TRB-W3HE", origin: "https://aiflow.example.com", expires_at: ago(-10) }),
  "GET /api/nodes/pairings/*": () => ({ status: "waiting" }),
});

const ACTIONS: Omit<AuditRow, "at" | "actor" | "ip">[] = [
  { action: "approve", details: { project: "n1/webshop", task: "add-search" } },
  { action: "login" },
  { action: "node.pair", details: { node_id: "n2", name: "laptop" } },
  { action: "retry", details: { project: "n2/analytics", task: "report-export" } },
  { action: "set_project_config", details: "review_rounds" },
];

/** Two pages of the audit log. */
export function audit(before: string | null = null): AuditAnswer {
  const first = Number(before ?? 0);
  return {
    rows: Array.from({ length: first ? 3 : 8 }, (_, index) => ({ at: ago((first + index) * 47), actor: index % 3 ? "alex" : "sam", ip: "192.0.2.14", ...ACTIONS[(first + index) % ACTIONS.length]! })),
    next: first ? null : 8,
  };
}
