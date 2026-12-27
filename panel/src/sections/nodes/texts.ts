// What the page says about a node, in the table and in the card of a phone.
import { fullTime } from "../../lib/format.ts";
import { T } from "../../lib/lang.svelte.ts";
import type { ServerNode } from "./types.ts";

export function statusText({ status }: ServerNode): string {
  switch (status) {
    case "approved": return T("подключена", "connected");
    case "outdated": return T("подключите заново", "connect again");
    default: return status;
  }
}

export const seenText = ({ online, last_seen }: ServerNode): string =>
  (online ? T("в сети", "online") : last_seen ? T("был в сети ", "last seen ") + fullTime(last_seen) : "—");

export const approvedText = ({ approved_at, approved_by }: ServerNode): string =>
  approved_at ? T("подключена ", "connected ") + fullTime(approved_at) + (approved_by ? T(", ", " by ") + approved_by : "") : "";
