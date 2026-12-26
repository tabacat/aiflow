/** GET /api/nodes: the computers that report to this server. */
export interface NodesAnswer {
  nodes: ServerNode[];
}

export interface ServerNode {
  id: string;
  /** Of the key of the computer: the panel of that computer shows the same. */
  fingerprint: string;
  name: string | null;
  /** `outdated`: joined before the servers had codes, it has to connect again. */
  status: "approved" | "outdated" | "revoked" | (string & {});
  created_at: string;
  approved_at?: string | null;
  approved_by?: string | null;
  last_seen?: string | null;
  online: boolean;
  plugin_version?: string | null;
}

/** POST /api/nodes/pairings: the only answer that has the code. */
export interface NewPairing {
  id: string;
  code: string;
  origin: string;
  expires_at: string;
}

/** GET /api/nodes/pairings/{id}. */
export interface PairingState {
  status: "waiting" | "used" | "expired";
  /** The computer that used the code. */
  node?: ServerNode;
}
